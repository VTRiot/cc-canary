using System.Security.Principal;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Watch;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace CcCanary.Service;

/// <summary>
/// The real source of the history: a kernel ETW session (Process + FileIo). Needs SYSTEM or an administrator; Start throws InvalidOperationException otherwise.
/// The session is NOT TESTED by the automatic tests (they cannot run it); only what a file event goes through after it (OnFile, VolumeMapTests) is. The first real-machine run is the check (see the report).
/// What it gives: process births (already-running ones through the rundown the session sends at its start), process ends, and file requests
/// (create / delete / rename / set-info / write) with the NT device path turned into a drive path. File requests carry only the PID: the process table says who held it.
/// The kernel file-IO provider does not tell the access of a Create (DesiredAccess null), so a plain Create is only used when the lock break gave the access.
/// </summary>
public sealed class EtwAttributionSource : IAttributionSource
{
    public const string SessionName = "CcCanaryAttr";
    /// <summary>Tests on a real machine only: another name, so that the session of the installed service is left alone.</summary>
    internal string SessionNameInUse { get; init; } = SessionName;
    // B95: Microsoft-Windows-Kernel-File, only its event 31 (SetSecurity) under the keyword it was measured with (docs/03 section 24).
    private static readonly Guid KernelFileProvider = new("edd08927-9cc4-4e65-b970-c2560fb5c289");
    private const int SetSecurityEventId = 31;
    private const ulong KernelFileKeyword = 0x20;
    private readonly DecoyFileObjects _fileObjects = new();
    private readonly PermissionWrites _permissions;
    private bool _permissionHeard;   // the provider was added to the session being made (under _sessionGate)
    /// <summary>B95 (IAttributionSource). Closed while nothing is read or the provider could not be added.</summary>
    public IPermissionCheck? PermissionCheck => _permissions;
    internal PermissionWrites Permissions => _permissions;
    /// <summary>Room (MB) the OS reserves for the session's buffers. The same as the measuring tool's EtwDefaults.BufferSizeMB: at 64 MB a delete storm lost 3.7 million events (the writer's fix and this size were never measured apart).</summary>
    public const int SessionBufferMB = 256;
    private readonly object _sessionGate = new();   // the session fields; held while a session is made or let go
    private TraceEventSession? _session;
    private Thread? _reader;
    private volatile string? _readerEndedWhy;
    private Thread? _monitor;
    private readonly ManualResetEventSlim _stopEvt = new(false);
    private readonly VolumeMap _volumes;
    /// <summary>B62 PROVISIONAL (仮置き): the least time between two readings of the volumes asked for by a volume with no place. Review when: a real run shows events lost to it.</summary>
    private static readonly TimeSpan VolumeCooldown = TimeSpan.FromSeconds(5);
    private int _begun, _stopped;
    private readonly AttributionClock _clock;
    private readonly EtwEventMapper _mapper;

    /// <param name="clock">The one clock of the history (default: the service's). A test of the wiring may give its own.</param>
    public EtwAttributionSource(AttributionClock? clock = null)
        // The period is the default of the periodic inspection (the source does not hear of the inspections themselves).
        : this(clock, VolumeReader.Read, VolumeCooldown, TimeSpan.FromSeconds(ServiceOptions.DefaultInspectIntervalSeconds), ShareReader.Read) { }

    internal EtwAttributionSource(AttributionClock? clock, Func<VolumeReading> readVolumes, TimeSpan volumeCooldown, TimeSpan volumePeriod, Func<ShareReading>? readShares = null)
    {
        _volumes = new VolumeMap(readVolumes, volumeCooldown, volumePeriod, m => Problem?.Invoke(m), readShares);
        _clock = clock ?? AttributionClock.Process;
        _mapper = new EtwEventMapper(_clock, ProcessProbe.TryGetIdentity, m => Problem?.Invoke(m));
        _permissions = new PermissionWrites(() => Volatile.Read(ref _session)?.Flush());
    }

    /// <summary>B51: a ring's Stopwatch tick on the clock the events of this source are stamped on (the same QPC; a jump of the wall clock does not move it).</summary>
    public DateTimeOffset? AttributionTimeOf(long stopwatchTicks) => _clock.FrameOf(stopwatchTicks);

    // One place for "now" given to the supervisor: the history's clock, not the wall (a jump back would make a lost stretch run backwards and the retry interval wrong).
    private DateTimeOffset SupervisorNow() { _clock.Sample(); return _clock.FrameNow; }   // B51 fix 4: the watching tick also samples the wall clock's offset (MayHaveJumpedSince)

    public event Action<ProcessBirth>? Born;
    public event Action<ProcessDeath>? Died;
    public event Action<FileOpen>? Opened;
    public event Action<LostInterval>? Lost;
    public event Action<string>? Problem;

    /// <summary>N4 fix 2: why nothing is being read now: the reader of the session ended, or there is no session (stopped for a new one, the new one could not be made). Null while a session runs. Read without the gate (a reference read; the answer must not wait for a session being made).</summary>
    public string? EndedWhy => _readerEndedWhy ?? (Volatile.Read(ref _stopped) == 0 && Volatile.Read(ref _session) is null ? "no session is running" : null);   // the engine asks only after Start succeeded

    public static bool IsPrivileged()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public void Start()
    {
        // Once only: a second Start would stop the running session and leave two watching threads. The owner makes a new source instead.
        if (Interlocked.Exchange(ref _begun, 1) != 0) throw new InvalidOperationException("the source was started already");
        if (Volatile.Read(ref _stopped) != 0) throw new InvalidOperationException("the source is stopped");
        if (!IsPrivileged()) throw new InvalidOperationException("administrator or SYSTEM required for the kernel ETW session");
        LoadVolumes();   // the table is there before the first event is read
        try { BeginSession(); }
        catch (Exception) { _volumes.Stop(); throw; }
        // Watches the session: counts the events the OS dropped and makes a new session when the reader ends (SessionSupervisor decides; this thread only ticks it).
        // B95: after a loss a close may have gone unheard, so what the objects were is forgotten.
        var sup = new SessionSupervisor(new Host(this), l => { _fileObjects.Clear(); Lost?.Invoke(l); }, m => Problem?.Invoke(m), SupervisorNow());
        var monitor = new Thread(() =>
        {
            while (!_stopEvt.Wait(SessionSupervisor.LossPollMs))
            {
                try { sup.Tick(SupervisorNow()); }
                catch (Exception e) { try { Problem?.Invoke("watching the session failed: " + e.GetType().Name + ": " + e.Message); } catch (Exception) { } }
                if (sup.GaveUp) break;
            }
        }) { IsBackground = true, Name = "etw-attribution-watch" };
        monitor.Start();
        _monitor = monitor;   // only a started thread is given to Stop (Join of one not started throws, and the session would be left)
    }

    /// <summary>Makes the kernel session and its reader. Throws when it cannot (or when Stop has been called).</summary>
    private void BeginSession()
    {
        lock (_sessionGate)
        {
            if (_stopped != 0) throw new InvalidOperationException("the source is stopped");
            TraceEventSession.GetActiveSession(SessionNameInUse)?.Stop();   // a stale session of the same name
            _readerEndedWhy = null;
            _fileObjects.Clear();
            _permissionHeard = false;
            // BufferSizeMB first: the setter only works before a provider is enabled.
            var s = new TraceEventSession(SessionNameInUse) { BufferSizeMB = SessionBufferMB };
            try { StartOn(s); }
            catch (Exception) { try { s.Dispose(); } catch (Exception) { } throw; }
            _session = s;
            if (_permissionHeard) _permissions.Open();
        }
    }

    private void StartOn(TraceEventSession s)
    {
        s.EnableKernelProvider(KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.FileIOInit | KernelTraceEventParser.Keywords.FileIO);
        // B95: without this provider everything goes on as before (a permission write rings).
        try
        {
            s.EnableProvider(KernelFileProvider, TraceEventLevel.Informational, KernelFileKeyword, new TraceEventProviderOptions { EventIDsToEnable = new List<int> { SetSecurityEventId } });
            _permissionHeard = true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Problem?.Invoke("writes of permissions cannot be heard (" + e.GetType().Name + ": " + e.Message + "): they ring like other touches"); }
        var k = s.Source.Kernel;
        UseKernelNames(k);   // before any callback and before Process(): the names it remembers for later requests are converted when they are first read
        k.ProcessStart += e => OnBirth(e.ProcessID, e.ParentID, e.ImageFileName, e.CommandLine, e.TimeStamp, QpcOf(e), rundown: false);
        k.ProcessStartGroup += e => OnBirth(e.ProcessID, e.ParentID, e.ImageFileName, e.CommandLine, e.TimeStamp, QpcOf(e), rundown: true);
        k.ProcessStop += e => Died?.Invoke(_mapper.Death(e.ProcessID, e.TimeStamp, QpcOf(e)));
        k.FileIOCreate += e =>
        {
            _fileObjects.Opened(e.FileObject, e.FileName);
            OnFile(e.ProcessID, e.FileName, e.TimeStamp, QpcOf(e), ((uint)e.CreateOptions & 0x1000) != 0 ? FileOpKind.CreateDeleteOnClose : FileOpKind.Create);
        };
        k.FileIOClose += e => _fileObjects.Forget(e.FileObject);
        s.Source.AllEvents += e =>
        {
            if ((int)e.ID == SetSecurityEventId && e.ProviderGuid == KernelFileProvider) OnSetSecurity(e.EventData(), e.PointerSize, QpcOf(e));
        };
        k.FileIODelete += e => OnFile(e.ProcessID, e.FileName, e.TimeStamp, QpcOf(e), FileOpKind.Delete);
        k.FileIORename += e =>
        {
            _fileObjects.Forget(e.FileObject);
            OnFile(e.ProcessID, e.FileName, e.TimeStamp, QpcOf(e), FileOpKind.Rename);
        };
        k.FileIOWrite += e => OnFile(e.ProcessID, e.FileName, e.TimeStamp, QpcOf(e), FileOpKind.Write);
        k.FileIOSetInfo += e => OnFile(e.ProcessID, e.FileName, e.TimeStamp, QpcOf(e), FileOpKind.SetInfo);
        _reader = new Thread(() =>
        {
            string why;
            try { s.Source.Process(); why = "Process() returned (the session was stopped from outside?)"; }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            // Only the current session's end matters; a session we let go ourselves (or Stop) ends quietly.
            lock (_sessionGate)   // under the gate: BeginSession has set _session by then
            {
                if (_stopped != 0 || !ReferenceEquals(_session, s)) return;
                _readerEndedWhy = why;
                StopHearingPermissions();
            }
        })
        { IsBackground = true, Name = "etw-attribution" };
        _reader.Start();
    }

    // B95: nothing is read any more: waiting breaks are answered "no" (they ring), and what the objects were is forgotten.
    private void StopHearingPermissions() { _permissions.Close(); _fileObjects.Clear(); }

    /// <summary>The parts of the two events that need no session (internal for the tests).</summary>
    internal void OnOpenedObject(ulong fileObject, string? nt) => _fileObjects.Opened(fileObject, nt);

    /// <summary>Kernel-File 31: the data begins with the request (a pointer) and the file object (a pointer). 64-bit only; anything else is not read (the break rings).</summary>
    internal void OnSetSecurity(byte[] data, int pointerSize, long qpc)
    {
        if (pointerSize != 8 || data.Length < 16) return;
        if (_fileObjects.Find(BitConverter.ToUInt64(data, 8)) is not { } nt) return;
        var places = _volumes.Map(nt);
        if (places.Count > 0) _permissions.Noted(places, qpc);
    }

    /// <summary>B62: TraceEvent's own conversion (drive letters by a table made once) is replaced, so VolumeTable is the one that converts device names.</summary>
    internal static void UseKernelNames(KernelTraceEventParser parser) => parser.KernelPathToUserPathMapper = KernelNames.Plain;

    private sealed class Host(EtwAttributionSource o) : ISessionHost
    {
        public long? ReadEventsLost() { try { return o._session?.EventsLost; } catch (Exception) { return null; } }
        public string? ReaderEndedWhy() => o._readerEndedWhy;
        public void Teardown() => o.ReleaseSession();
        public void Restart() => o.BeginSession();
    }

    private void ReleaseSession()
    {
        TraceEventSession? s; Thread? r;
        lock (_sessionGate) { s = _session; r = _reader; _session = null; _reader = null; StopHearingPermissions(); }
        try { s?.Stop(); } catch (Exception) { }
        r?.Join(3000);
        try { s?.Dispose(); } catch (Exception) { }
    }

    // TraceEvent.TimeStampQPC is marked "Not Obsolete but Discouraged" (the supported properties are the session-start-paired ones, which do not follow a jump of the wall clock); it is the raw QPC the kernel stamped, the one reading that does not depend on the wall clock.
    private static long QpcOf(TraceEvent e)
    {
#pragma warning disable CS0618
        return e.TimeStampQPC;
#pragma warning restore CS0618
    }

    private void OnBirth(int pid, int parent, string? image, string? commandLine, DateTime time, long qpc, bool rundown)
    {
        // The OS's own start time is the exact one (Attach compares against it). The event's moment is only near it. The mapper puts every time on the history's clock (B51).
        if (_mapper.Birth(pid, parent, Shown(image), commandLine, time, qpc, rundown) is { } b) Born?.Invoke(b);
    }

    /// <summary>The image name is shown to the person: a full kernel name (the short name is the usual one) is given its first DOS path, as TraceEvent's own conversion did.
    /// A program on a share is shown as \\host\share\... (B60; for the eye only: no host check, no list, nothing is asked to be read).</summary>
    internal string? Shown(string? image)
    {
        if (image is null || !image.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase)) return image;
        if (SharePaths.TryParse(image, out var share)) return share?.Unc ?? image;
        return _volumes.Map(image) is { Count: > 0 } p ? p[0] : image;
    }

    /// <summary>Internal for the tests (with LoadVolumes): the part of Start and of a file event that needs no session.</summary>
    internal void OnFile(int pid, string? nt, DateTime time, long qpc, FileOpKind kind)
    {
        if (string.IsNullOrEmpty(nt)) return;
        // One event per place the volume is mounted at; which of them is under a guarded place is for the book to say.
        foreach (var dos in _volumes.Map(nt)) Opened?.Invoke(_mapper.File(pid, dos, time, qpc, kind));
    }

    internal void LoadVolumes() => _volumes.Start();   // reads once; nothing on a second call or after Stop

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _stopEvt.Set();
        _volumes.Stop();
        _monitor?.Join(3000);
        ReleaseSession();
        _permissions.Dispose();
    }

    public void Dispose() => Stop();
}
