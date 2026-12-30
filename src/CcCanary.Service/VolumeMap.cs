using System.Runtime.InteropServices;
using System.Text;
using CcCanary.Core.Attribution;

namespace CcCanary.Service;

/// <summary>One volume of the list, by its GUID name. Device / Mounts: null = that question could not be answered this time.</summary>
internal sealed record VolumeEntry(string Name, string? Device, IReadOnlyList<string>? Mounts);

/// <summary>One reading of the machine's volumes. Letters: (NT device, "X:") of the letters that answered with a device. FailedLetters: letters that could not be asked
/// (a letter in neither list does not exist, or does not lead to a device). Complete = false: the list of volumes could not be walked to its end.</summary>
internal sealed record VolumeReading(IReadOnlyList<(string Device, string Root)> Letters, IReadOnlyList<string> FailedLetters,
    IReadOnlyList<VolumeEntry> Volumes, bool Complete);

/// <summary>
/// B62: NT device name -> every place the volume is mounted at (drive letters and folders). Never changed after it is made: a new reading makes a new table.
/// What a new table takes from the one before:
/// (1) a volume whose device and mount points were both read: this reading only.
/// (2) a volume with either one failed: its value of before, not at all if the device read now is another one. A device or a mount point that another volume named in this reading is taken out of it.
/// (3) a volume not in the list: forgotten if the list was walked to its end, else as (2).
/// (4) a letter that could not be asked: its device of before, unless a volume that did not have that device (or one read in full) has it now. A letter that answered "none" has none.
/// </summary>
internal sealed class VolumeTable
{
    private const string DevicePrefix = "\\Device\\";
    private const string DiskPrefix = "\\Device\\HarddiskVolume";
    private const string GuidPrefix = "\\Device\\Volume{";
    private static readonly string[] None = Array.Empty<string>();
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    private sealed record Volume(string Device, string[] Mounts);

    private readonly Dictionary<string, Volume> _volumes;    // by volume name: what the next reading may fall back on
    private readonly Dictionary<string, string> _letters;    // "D:" -> device
    private readonly Dictionary<string, string[]> _roots;    // device -> roots, no trailing separator; letters first

    public static readonly VolumeTable Empty = new(new(Same), new(Same));

    private VolumeTable(Dictionary<string, Volume> volumes, Dictionary<string, string> letters)
    {
        _volumes = volumes; _letters = letters;
        var all = new Dictionary<string, List<string>>(Same);
        void Put(string device, string root)
        {
            if (!device.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase) || root.Length == 0) return;
            if (!all.TryGetValue(device, out var list)) all[device] = list = new List<string>();
            if (!list.Contains(root, Same)) list.Add(root);
        }
        foreach (var (letter, device) in letters.OrderBy(x => x.Key, Same)) Put(device, letter);
        foreach (var x in volumes.Values) foreach (var root in x.Mounts) Put(x.Device, root);
        _roots = all.ToDictionary(x => x.Key, x => x.Value.ToArray(), Same);
    }

    public static VolumeTable From(VolumeReading r, VolumeTable previous)
    {
        static string[] Trim(IReadOnlyList<string> mounts) => mounts.Select(m => m.TrimEnd('\\')).ToArray();

        var listed = new Dictionary<string, VolumeEntry>(Same);
        foreach (var e in r.Volumes) listed[e.Name] = e;
        var volumes = new Dictionary<string, Volume>(Same);
        foreach (var e in listed.Values)
            if (e.Device is { } device && e.Mounts is { } mounts) volumes[e.Name] = new Volume(device, Trim(mounts));
        var failedLetters = new HashSet<string>(r.FailedLetters, Same);

        // Did a volume other than `name` say in this reading that it is on this device / mounted here?
        bool DeviceTaken(string name, string device) => listed.Values.Any(o => !Same.Equals(o.Name, name) && Same.Equals(o.Device, device));
        bool RootTaken(string name, string root) => listed.Values.Any(o => !Same.Equals(o.Name, name) && o.Mounts is { } m && Trim(m).Contains(root, Same));

        foreach (var (name, old) in previous._volumes)
        {
            if (volumes.ContainsKey(name)) continue;                      // (1)
            if (!listed.TryGetValue(name, out var now) && r.Complete) continue;   // (3) gone
            if (now?.Device is { } device && !Same.Equals(device, old.Device)) continue;
            if (DeviceTaken(name, old.Device)) continue;
            // A letter is kept from before only while the letter itself cannot be asked: the ones that answered are in Letters.
            volumes[name] = old with { Mounts = old.Mounts.Where(m => (m.Length > 2 || failedLetters.Contains(m)) && !RootTaken(name, m)).ToArray() };
        }

        var letters = new Dictionary<string, string>(Same);
        foreach (var (device, letter) in r.Letters) letters[letter] = device;
        foreach (var letter in failedLetters)
        {
            if (!previous._letters.TryGetValue(letter, out var device)) continue;
            bool taken = listed.Values.Any(o =>
            {
                string? had = previous._volumes.TryGetValue(o.Name, out var old) ? old.Device : null;
                // on the device: read in full now, or a newcomer to it
                if (Same.Equals(o.Device, device) && (o.Mounts is not null || !Same.Equals(had, device))) return true;
                // holding the letter itself, on another device
                return o.Mounts is { } m && Trim(m).Contains(letter, Same) && !Same.Equals(o.Device ?? had, device);
            });
            if (!taken) letters[letter] = device;
        }
        return new VolumeTable(volumes, letters);
    }

    /// <summary>The DOS paths of a name the kernel gave; none = the name is not used. unknownVolume = it is on a disk volume this table has no place for (worth reading again).</summary>
    public IReadOnlyList<string> Map(string nt, out bool unknownVolume)
    {
        unknownVolume = false;
        // \Device\HarddiskVolume3\dir\file -> C:\dir\file
        if (!nt.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (nt.Length <= 2 || nt[1] != ':') return None;
            // Already a drive path: as it is, and the same file by the other places of that volume.
            if (nt[2] != '\\' || !_letters.TryGetValue(nt[..2], out var on) || !_roots.TryGetValue(on, out var also) || also.Length == 1) return new[] { nt };
            var all = new List<string> { nt };
            foreach (var root in also) if (!Same.Equals(root, nt[..2])) all.Add(root + nt[2..]);
            return all;
        }
        int i = nt.IndexOf('\\', DevicePrefix.Length);
        string device = i < 0 ? nt : nt[..i];
        if (IsShare(device)) return None;   // also when a letter leads to the redirector itself (the names of shares are converted by VolumeMap, before this table)
        if (!_roots.TryGetValue(device, out var roots))
        {
            unknownVolume = IsVolume(device);
            return None;
        }
        if (i < 0) return None;
        var paths = new string[roots.Length];
        for (int k = 0; k < roots.Length; k++) paths[k] = roots[k] + nt[i..];
        return paths;
    }

    private static bool IsShare(string device) => Same.Equals(device, "\\Device\\Mup") || Same.Equals(device, "\\Device\\LanmanRedirector");

    // \Device\HarddiskVolume<digits> or \Device\Volume{guid}: a disk volume. Not HarddiskVolumeShadowCopyN, and not the devices that are no disk (NamedPipe, Afd...): those come all the time.
    private static bool IsVolume(string device)
    {
        if (device.StartsWith(GuidPrefix, StringComparison.OrdinalIgnoreCase)) return device.EndsWith('}');
        if (device.Length <= DiskPrefix.Length || !device.StartsWith(DiskPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = DiskPrefix.Length; i < device.Length; i++) if (!char.IsAsciiDigit(device[i])) return false;
        return true;
    }
}

/// <summary>
/// What TraceEvent is given to turn a kernel name into a user name, in place of its own (which puts drive letters from a table it makes once, before the name reaches this service).
/// Device names stay as the kernel gave them (VolumeTable is the one conversion). Kept from TraceEvent's own: \??\, \SystemRoot\ and \Windows\, the forms that name no device.
/// Not kept: share names to \\ (B60: VolumeMap takes them apart itself, in every form, \??\UNC\ once it is UNC\ too), and the container rule (any name with \OS\Windows\ or \Files\Windows\ inside became a path of the system drive,
/// also a user's own folder of that name on another disk).
/// </summary>
internal static class KernelNames
{
    private static readonly string WindowsBySystemRoot = Environment.GetEnvironmentVariable("SystemRoot") + "\\";
    private static readonly string WindowsByWindir = Environment.GetEnvironmentVariable("windir") + "\\";

    public static string Plain(string name)
    {
        static bool Starts(string s, string prefix) => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        if (Starts(name, "\\??\\")) return name[4..];
        if (Starts(name, "\\SystemRoot\\")) return WindowsBySystemRoot + name["\\SystemRoot\\".Length..];
        if (Starts(name, "\\Windows\\")) return WindowsByWindir + name["\\Windows\\".Length..];
        return name;
    }
}

/// <summary>
/// Reads one thing of the machine again and again on a thread of its own: when asked (at most once per cooldown; an ask inside the cooldown is served at its end)
/// and when a period has passed since the last reading began. Only one reading at a time. After Stop no result is given (a reading that began in the very moment of the stop runs out unheard).
/// One note when reading starts to fail, not one per try.
/// </summary>
internal sealed class Rereader
{
    private readonly Func<Action?> _read;   // reads; gives back what publishes the result, or throws
    private readonly TimeSpan _cooldown, _period;
    private readonly string _what;
    private readonly Action<string> _problem;
    private readonly ManualResetEvent _stop = new(false), _asked = new(false), _readOnce = new(false);
    private readonly object _gate = new();   // the flags and the publishing; never held across a reading
    private Thread? _thread;
    private bool _started, _stopped, _failing;
    private int _pending;
    private long _readBegan;

    /// <param name="read">Reads the machine and returns the step that puts the result in place (run under the gate, never after Stop). It may throw.</param>
    public Rereader(string name, string what, Func<Action?> read, TimeSpan cooldown, TimeSpan period, Action<string> problem)
    {
        Name = name; _what = what; _read = read; _cooldown = cooldown; _period = period; _problem = problem;
    }

    private string Name { get; }

    public void Ask()
    {
        if (Volatile.Read(ref _pending) == 0 && Interlocked.Exchange(ref _pending, 1) == 0) _asked.Set();
    }

    /// <summary>A second call, or one after Stop, does nothing. firstHere: the first reading is on the calling thread; else it is the thread's first act and this waits for it, at most waitFirst.</summary>
    public void Start(bool firstHere, TimeSpan waitFirst = default)
    {
        lock (_gate)
        {
            if (_started || _stopped) return;
            _started = true;
        }
        if (firstHere) Reload();
        lock (_gate)
        {
            if (_stopped) return;
            _thread = new Thread(() => { if (!firstHere) Reload(); Run(); }) { IsBackground = true, Name = Name };
            _thread.Start();
        }
        if (!firstHere) WaitHandle.WaitAny(new WaitHandle[] { _readOnce, _stop }, waitFirst);
    }

    public void SignalStop()
    {
        lock (_gate) _stopped = true;
        _stop.Set();
    }

    /// <summary>Waits at most 3 s for the thread: a reading stuck inside the OS is left behind (it publishes nothing).</summary>
    public void Join()
    {
        Thread? t;
        lock (_gate) t = _thread;
        t?.Join(3000);
    }

    /// <summary>For the step that publishes: a reading that gave only a part of the answer. One note, as for a reading that threw.</summary>
    public void Failing(string? why)
    {
        if (why is null) { _failing = false; return; }
        if (_failing) return;
        _failing = true;
        try { _problem(_what + why); } catch (Exception) { }
    }

    private void Run()
    {
        var on = new WaitHandle[] { _stop, _asked };
        long? lastAsked = null;   // when the last reading that served an ask began
        bool asked = false;
        while (true)
        {
            // The period counts from the start of the last reading; an ask (or its cooldown) never moves it.
            long due = _readBegan + (long)_period.TotalMilliseconds;
            if (asked) due = Math.Min(due, lastAsked is { } last ? last + (long)_cooldown.TotalMilliseconds : 0);
            int left = (int)Math.Clamp(due - Environment.TickCount64, 0, int.MaxValue);
            int got = asked ? (_stop.WaitOne(left) ? 0 : WaitHandle.WaitTimeout) : WaitHandle.WaitAny(on, left);
            if (got == 0) return;
            if (got == 1) { asked = true; continue; }
            // This order: an ask between the two lines is skipped and covered by the read below; the other order could leave _pending at 1 with the event unset.
            _asked.Reset();
            bool serves = Interlocked.Exchange(ref _pending, 0) == 1;
            if (serves) lastAsked = Environment.TickCount64;
            asked = false;
            Reload();
        }
    }

    private void Reload()
    {
        lock (_gate) if (_stopped) return;   // a stop that came between the wait and here: no reading is begun after it
        _readBegan = Environment.TickCount64;
        Action? publish = null;
        string? why = null;
        try { publish = _read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { why = e.GetType().Name + ": " + e.Message; }
        lock (_gate)
        {
            if (!_stopped)
            {
                if (why is null)
                {
                    try { publish?.Invoke(); }
                    catch (Exception e) when (e is not OutOfMemoryException) { why = e.GetType().Name + ": " + e.Message; }
                }
                if (why is not null) Failing(why);
            }
        }
        _readOnce.Set();
    }
}

/// <summary>
/// Holds the current table of the volumes, and (B60) of the shares of this PC, so the reader of the ETW session never waits for either.
/// Each is read on a thread of its own: a reading of the shares that hangs inside the OS never holds back the volumes.
/// </summary>
internal sealed class VolumeMap
{
    /// <summary>B60 PROVISIONAL (仮置き): how long Start waits for the first list of the shares (the session begins without it after that). Review when: a real run shows the first reading longer.</summary>
    private static readonly TimeSpan FirstSharesWait = TimeSpan.FromSeconds(2);
    private volatile VolumeTable _table = VolumeTable.Empty;
    private volatile ShareTable _shares = ShareTable.Empty;
    private readonly Rereader _volumeReader;
    private readonly Rereader? _shareReader;   // null = shares are not read: every share name is dropped

    public VolumeMap(Func<VolumeReading> read, TimeSpan cooldown, TimeSpan period, Action<string> problem, Func<ShareReading>? readShares = null)
    {
        _volumeReader = new Rereader("etw-attribution-volumes", "reading the volumes failed: ", () =>
        {
            var r = read();
            return () => { _table = VolumeTable.From(r, _table); _volumeReader!.Failing(r.Complete ? null : "the list of volumes could not be read to its end"); };
        }, cooldown, period, problem);
        if (readShares is null) return;
        _shareReader = new Rereader("etw-attribution-shares", "reading the shares failed: ", () =>
        {
            var r = readShares();
            return () => { _shares = ShareTable.From(r, _shares); _shareReader!.Failing(r.Shares is null || r.Hosts is null ? r.Problem ?? "a list could not be read" : null); };
        }, cooldown, period, problem);
    }

    /// <summary>The DOS paths of a kernel name by the current tables. Never blocks: a volume with no place, or a share of this PC that is not listed, only sets the ask.</summary>
    public IReadOnlyList<string> Map(string nt)
    {
        // The share way comes first, also when a letter leads to the redirector itself.
        if (SharePaths.TryParse(nt, out var share)) return MapShare(share);
        var paths = _table.Map(nt, out bool unknown);
        if (unknown) _volumeReader.Ask();
        return paths;
    }

    // One path, as the folder of the share is written: not spread over the other places of its volume.
    private IReadOnlyList<string> MapShare(ShareName? share)
    {
        if (share is null) return Array.Empty<string>();
        var path = _shares.Map(share, out bool unknown);
        if (unknown) _shareReader?.Ask();
        return path is null ? Array.Empty<string>() : new[] { path };
    }

    /// <summary>The first reading of the volumes (on this thread), then the threads. A second call, or one after Stop, does nothing.</summary>
    public void Start()
    {
        _volumeReader.Start(firstHere: true);
        _shareReader?.Start(firstHere: false, FirstSharesWait);
    }

    public void Stop()
    {
        _volumeReader.SignalStop();
        _shareReader?.SignalStop();
        _volumeReader.Join();
        _shareReader?.Join();
    }
}

/// <summary>The real reading (read-only calls).</summary>
internal static class VolumeReader
{
    private const int ErrorFileNotFound = 2, ErrorNoMoreFiles = 18, ErrorMoreData = 234;

    public static VolumeReading Read()
    {
        // The letters are asked one by one as well: a letter whose device the list of volumes does not have (a RAM disk) still maps.
        var letters = new List<(string, string)>();
        var failedLetters = new List<string>();
        for (char c = 'A'; c <= 'Z'; c++)
        {
            string letter = c + ":";
            var (device, failed) = Ask(letter);
            if (device is not null) letters.Add((device, letter));
            else if (failed) failedLetters.Add(letter);
        }

        var volumes = new List<VolumeEntry>();
        bool complete = false;
        var name = new StringBuilder(1024);
        IntPtr find = FindFirstVolumeW(name, (uint)name.Capacity);
        if (find != new IntPtr(-1))
        {
            try
            {
                do
                {
                    // "\\?\Volume{guid}\" -> QueryDosDevice("Volume{guid}") -> "\Device\HarddiskVolumeN"
                    string volume = name.ToString();
                    if (volume.Length <= 5) continue;
                    volumes.Add(new VolumeEntry(volume, Ask(volume[4..].TrimEnd('\\')).Device, MountPoints(volume)));
                }
                while (FindNextVolumeW(find, name, (uint)name.Capacity));
                complete = Marshal.GetLastWin32Error() == ErrorNoMoreFiles;
            }
            finally { FindVolumeClose(find); }
        }
        return new VolumeReading(letters, failedLetters, volumes, complete);
    }

    private static (string? Device, bool Failed) Ask(string dosName)
    {
        var sb = new StringBuilder(1024);
        uint n = QueryDosDeviceW(dosName, sb, (uint)sb.Capacity);
        int error = n == 0 ? Marshal.GetLastWin32Error() : 0;
        return Answer(n, error, sb.ToString());
    }

    /// <summary>What one QueryDosDevice said: a device, "there is none" (no such name, or one that leads to no device), or it could not be asked.</summary>
    internal static (string? Device, bool Failed) Answer(uint length, int error, string target)
    {
        if (length == 0) return (null, error != ErrorFileNotFound);
        string dev = target.Split('\0')[0];
        return (dev.StartsWith("\\Device\\", StringComparison.OrdinalIgnoreCase) ? dev : null, false);
    }

    // A list of NUL-terminated strings (a StringBuilder would stop at the first). Null = could not be asked.
    private static string[]? MountPoints(string volume)
    {
        var buf = new char[1024];
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetVolumePathNamesForVolumeNameW(volume, buf, (uint)buf.Length, out uint need))
                return new string(buf, 0, (int)Math.Min(need, (uint)buf.Length)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (Marshal.GetLastWin32Error() != ErrorMoreData || need <= buf.Length) return null;
            buf = new char[need];
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, StringBuilder target, uint max);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW(StringBuilder name, uint max);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolumeW(IntPtr find, StringBuilder name, uint max);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindVolumeClose(IntPtr find);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, uint max, out uint need);
}
