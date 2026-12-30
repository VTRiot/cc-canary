using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CcCanary.Core.Freeze;

public enum AttachResult
{
    /// <summary>The process is in the job now (and so is everything it starts from here on).</summary>
    Attached,
    /// <summary>The PID is alive but its start time is not the recorded one (PID reused). Nothing was done.</summary>
    IdentityMismatch,
    /// <summary>The process is not running. Nothing was done.</summary>
    NotRunning,
    /// <summary>The identity could not be checked (e.g. access denied). Nothing was done: an unchecked process is not touched.</summary>
    Unverifiable,
    /// <summary>The identity matched but the OS refused to put the process in the job (already in a job that forbids it, no right).</summary>
    AssignFailed,
}

/// <summary>
/// Freeze call and the check that it worked. Confirmed is true only when every live thread of every process in the job was seen stopped (FreezeJob.IsStopped; a thread that has ended does not count).
/// The state is what decides, not the answer of the call: Called=false (the OS refused, e.g. the job is already frozen) with everything seen stopped is Confirmed=true, and Note says why the call was refused.
/// StoppedPids = the processes whose own threads were all seen stopped at the last look (so one process can be told apart from another when the job as a whole was not confirmed).
/// LastSeen = how each process of the job looked at the last look, by PID (null when no look could be made). A PID that is not in it was not in the job at the last look (it ended, or left the job): the party's own answer comes from this,
/// never from the job as a whole (a job is Confirmed even when one of its members ended before the freeze took hold; that member was not frozen).
/// ConfirmElapsedMs = how long the check took (ms, from the first look to the end; for the record and to tell "slow" from "never stopped"). NotStoppedThreads / NotStoppedStates = at the last look, how many live threads were not stopped and in what state (e.g. "Running:1,Ready:2"); 0 / null when all were stopped.
/// </summary>
public readonly record struct FreezeOutcome(bool Called, bool Confirmed, TimeSpan? ConfirmedAtSinceBoot, int ProcessesInJob, string? Note = null, IReadOnlySet<int>? StoppedPids = null,
    long ConfirmElapsedMs = 0, int NotStoppedThreads = 0, string? NotStoppedStates = null, IReadOnlyDictionary<int, ProcessSeen>? LastSeen = null);

/// <summary>How one process of a job looked at the last look. Stopped = all its live threads were seen stopped. Running = a live thread was not stopped. Ended = the OS no longer had it while looking. Unreadable = its threads could not be read (not confirmed).</summary>
public enum ProcessSeen { Stopped, Running, Ended, Unreadable }

/// <summary>The freeze call has been made (or refused) and nothing has been looked at yet. Confirm() looks.</summary>
public readonly record struct FreezeRequest(bool Called, int ProcessesInJob, string? Note);

/// <summary>One thread as the snapshot saw it. Reason is only meaningful when State is Wait. Held = the OS holds a suspend count of 1 or more on it (asked only of a waiting thread whose reason is not Suspended).</summary>
internal readonly record struct ThreadSnap(System.Diagnostics.ThreadState State, ThreadWaitReason Reason, bool Held = false);
internal enum ProcView { Threads, Gone, Unreadable }
/// <summary>One process of the job as the snapshot saw it.</summary>
internal sealed record ProcSnap(int Pid, ProcView View, IReadOnlyList<ThreadSnap> Threads);
internal enum StopCheck
{
    /// <summary>Every live thread of every process seen is stopped.</summary>
    Stopped,
    /// <summary>Something is still running (or nothing could be seen yet): looking again may change that.</summary>
    NotYet,
    /// <summary>Looking again will not help (the job is empty, or a process cannot be read at all).</summary>
    Hopeless,
}

public enum UnfreezeOutcome
{
    /// <summary>The call was accepted and the job reports it is no longer frozen.</summary>
    Unfrozen,
    /// <summary>The call failed, or the job still reports frozen.</summary>
    Failed,
    /// <summary>The call was accepted but the state could not be read back.</summary>
    Unconfirmed,
}

public enum TerminateOutcome
{
    /// <summary>The OS says no process is left in the job.</summary>
    Confirmed,
    /// <summary>The call was made but processes were still alive when the wait ended.</summary>
    StillRunning,
    /// <summary>It cannot be said (the call failed, or the count could not be read). Not an exception, and not "ended".</summary>
    Unconfirmed,
}

/// <summary>
/// One Windows Job object holding the process we were asked to stop and everything it starts after it was put in (design: 凍結の持ち方 1. Job で凍結). Freeze / unfreeze / terminate act on the whole job.
/// Only a process whose PID and start time both match is ever put in (a reused PID is not touched).
/// By default the job does NOT kill its members when closed, so a frozen job outlives a service death (design table "サービスの死: 続く"); tests pass killOnClose to guarantee clean-up.
/// </summary>
public sealed class FreezeJob : IDisposable
{
    private const uint ProcessSetQuota = 0x0100, ProcessTerminate = 0x0001, ProcessQueryLimitedInformation = 0x1000, Synchronize = 0x00100000;
    private const int ClsBasicAccounting = 1, ClsBasicProcessIdList = 3, ClsExtendedLimit = 9, ClsFreeze = 18;
    private const int AccountingSize = 48, ActiveProcessesOffset = 40, ExtendedLimitSize = 144, FreezeInfoSize = 16;
    private const int ErrorMoreData = 234;
    private const uint ThreadQueryLimitedInformation = 0x0800;
    private const int ClsThreadSuspendCount = 35;
    /// <summary>How often the job is asked again while it empties.</summary>
    public const int EmptyPollMs = 20;
    /// <summary>How often the threads are looked at again while waiting for the freeze to take effect. PROVISIONAL (仮置き): the same 10 ms step StopResponder uses to wait for a record; not measured on a loaded machine yet. Re-think when real freezes record how long they took.</summary>
    public const int ConfirmPollMs = 10;
    /// <summary>
    /// The longest the check waits for every thread to be seen stopped. PROVISIONAL (仮置き): the OS stops the threads right after the call, normally within a few tens of ms; 1000 ms leaves room for a busy CPU (a full-suite run saw a check take 516 ms)
    /// while still telling the person "not confirmed" well inside the ring's own deadline (seconds) instead of waiting for ever. Not measured; re-think when the real record (ConfirmedAtSinceBoot minus the call time) is collected.
    /// </summary>
    public const int ConfirmLimitMs = 1000;

    // Tests only: replace the OS (the freeze call, the thread snapshot) and the clock, so the check is tested without load and without waiting.
    internal Func<bool, bool>? SetFrozenHook { get; set; }
    internal Func<IReadOnlyList<ProcSnap>?>? SnapshotHook { get; set; }
    internal Func<long>? ElapsedMsHook { get; set; }
    internal Action<int>? SleepMsHook { get; set; }
    private int _lastFreezeError;

    private IntPtr _job;
    private readonly bool _killOnClose;

    /// <summary>B72: the job's name (null = unnamed). Only a named job can be opened again after the service that made it has gone.</summary>
    public string? Name { get; }

    private FreezeJob(IntPtr job, string? name = null, bool killOnClose = false) { _job = job; Name = name; _killOnClose = killOnClose; }

    private const string NamePrefix = "CcCanary.job.";
    private const uint JobAllAccess = 0x1F001F, ProcessDupHandle = 0x0040;
    private const int ErrorAlreadyExists = 183;

    /// <summary>A name nobody can have taken beforehand.</summary>
    public static string NewName() => NamePrefix + Guid.NewGuid().ToString("N");

    /// <summary>Makes an empty job. killOnClose=true: closing the job ends its members (tests). false (product default): the members stay frozen if we die.
    /// name (B72): see NewName; a name that is already in use is refused (it would be someone else's job).</summary>
    public static FreezeJob Create(bool killOnClose = false, string? name = null)
    {
        IntPtr j = FreezeNative.CreateJobObjectW(IntPtr.Zero, name);
        if (j == IntPtr.Zero) throw ProcessProbe.Err("CreateJobObject");
        if (name is not null && Marshal.GetLastWin32Error() == ErrorAlreadyExists)
        {
            FreezeNative.CloseHandle(j);
            throw new System.ComponentModel.Win32Exception(ErrorAlreadyExists, "CreateJobObject: the name is taken");
        }
        if (killOnClose)
        {
            IntPtr b = Marshal.AllocHGlobal(ExtendedLimitSize);
            try
            {
                for (int i = 0; i < ExtendedLimitSize; i++) Marshal.WriteByte(b, i, 0);
                Marshal.WriteInt32(b, 16, 0x2000);   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!FreezeNative.SetInformationJobObject(j, ClsExtendedLimit, b, ExtendedLimitSize))
                {
                    var e = ProcessProbe.Err("SetInformationJobObject(kill on close)");
                    FreezeNative.CloseHandle(j);
                    throw e;
                }
            }
            finally { Marshal.FreeHGlobal(b); }
        }
        return new FreezeJob(j, name, killOnClose);
    }

    /// <summary>B72: opens a job of an earlier run of the service by its name. Null = there is none (no handle to it was left), or it is not a name of ours. Nothing is frozen or unfrozen by opening.</summary>
    public static FreezeJob? Open(string name)
    {
        if (!name.StartsWith(NamePrefix, StringComparison.Ordinal)) return null;
        IntPtr j = FreezeNative.OpenJobObjectW(JobAllAccess, false, name);
        return j == IntPtr.Zero ? null : new FreezeJob(j, name);
    }

    /// <summary>
    /// B72: leaves a handle to this job, with no access rights, in a member. An OS job loses its name when the last handle to it is closed, and then nobody can unfreeze it:
    /// this handle lasts as long as the member does, whatever happens to the service. Not done for a kill-on-close job (the handle would keep it from ending its members).
    /// False = not left (the freeze itself is not affected).
    /// </summary>
    public bool LeaveHandleIn(ProcessIdentity member)
    {
        if (_job == IntPtr.Zero || Name is null || _killOnClose) return false;
        return WithProcess(member, ProcessDupHandle, h => FreezeNative.DuplicateHandle(FreezeNative.GetCurrentProcess(), _job, h, out _, 0, false, 0));
    }

    /// <summary>B72: whether the process with this PID and start time is in this job now. Null = the OS could not say (it is not taken for "no": the job may hold it).</summary>
    public bool? Contains(ProcessIdentity member)
    {
        bool inJob = false;
        bool asked = _job != IntPtr.Zero && WithProcess(member, 0, h => FreezeNative.IsProcessInJob(h, _job, out inJob));
        return asked ? inJob : null;
    }

    private static bool WithProcess(ProcessIdentity expected, uint access, Func<IntPtr, bool> act)
    {
        IntPtr h = FreezeNative.OpenProcess(access | ProcessQueryLimitedInformation | Synchronize, false, expected.Pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            var (check, id) = ProcessProbe.ReadFromHandle(h, expected.Pid);
            return check == IdentityCheck.Same && id.StartFileTime == expected.StartFileTime && act(h);
        }
        finally { FreezeNative.CloseHandle(h); }
    }

    /// <summary>
    /// Puts the process in the job, but only if it is the process recorded in <paramref name="expected"/>. The check is made on the handle that is then used for the assignment,
    /// so the process cannot be swapped for a PID-reusing one between the check and the assignment.
    /// </summary>
    public AttachResult Attach(ProcessIdentity expected)
    {
        IntPtr h = FreezeNative.OpenProcess(ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation | Synchronize, false, expected.Pid);
        if (h == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == 87 ? AttachResult.NotRunning : AttachResult.Unverifiable;
        try
        {
            var (check, id) = ProcessProbe.ReadFromHandle(h, expected.Pid);
            if (check == IdentityCheck.Gone) return AttachResult.NotRunning;
            if (check != IdentityCheck.Same) return AttachResult.Unverifiable;
            if (id.StartFileTime != expected.StartFileTime) return AttachResult.IdentityMismatch;
            return FreezeNative.AssignProcessToJobObject(_job, h) ? AttachResult.Attached : AttachResult.AssignFailed;
        }
        finally { FreezeNative.CloseHandle(h); }
    }

    /// <summary>How many processes are alive in the job (members and what they started inside it). -1 = it could not be read; that is not "none".</summary>
    public int ActiveProcesses()
    {
        if (_job == IntPtr.Zero) return -1;
        IntPtr b = Marshal.AllocHGlobal(AccountingSize);
        try
        {
            for (int i = 0; i < AccountingSize; i++) Marshal.WriteByte(b, i, 0);
            if (!FreezeNative.QueryInformationJobObject(_job, ClsBasicAccounting, b, AccountingSize, out _)) return -1;
            return Marshal.ReadInt32(b, ActiveProcessesOffset);
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    /// <summary>The PIDs alive in the job right now, or null when the list could not be read.</summary>
    public IReadOnlyList<int>? ProcessIds()
    {
        if (_job == IntPtr.Zero) return null;
        int capacity = 64;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int size = 8 + IntPtr.Size * capacity;
            IntPtr b = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(b, i, 0);
                if (!FreezeNative.QueryInformationJobObject(_job, ClsBasicProcessIdList, b, (uint)size, out _))
                {
                    if (Marshal.GetLastWin32Error() == ErrorMoreData) { capacity = Math.Max(capacity * 4, Marshal.ReadInt32(b, 0) + 16); continue; }
                    return null;
                }
                int listed = Marshal.ReadInt32(b, 4);
                var ids = new List<int>(listed);
                for (int i = 0; i < listed; i++) ids.Add((int)Marshal.ReadIntPtr(b, 8 + i * IntPtr.Size));
                return ids;
            }
            finally { Marshal.FreeHGlobal(b); }
        }
        return null;
    }

    /// <summary>Freezes every process in the job, then checks that the job really stands still (see Confirm). Called && !Confirmed = the OS accepted the call but a thread was still seen running when the wait ended.</summary>
    public FreezeOutcome Freeze() => Confirm(RequestFreeze());

    /// <summary>The freeze call only: nothing is waited for. A caller with several things to do (put more processes in, freeze again) makes the calls first and Confirms after.</summary>
    public FreezeRequest RequestFreeze()
    {
        if (_job == IntPtr.Zero) return new FreezeRequest(false, -1, "the job is closed");
        bool called = SetFrozen(true);
        int n = ActiveProcesses();
        return new FreezeRequest(called, n, called ? null : "the OS refused the freeze call (error " + _lastFreezeError + ")");
    }

    /// <summary>
    /// Looks at the threads again and again (every ConfirmPollMs, at most ConfirmLimitMs) until all of them are seen stopped. The freeze takes a moment to reach every thread, so one look right after the call is not enough.
    /// A thread that has ended is not counted. The state decides, not the call: a refused call with everything stopped is confirmed (the refusal goes in Note).
    /// Not stopped by the limit (or a job that is empty or cannot be read) is Confirmed=false, as before.
    /// </summary>
    /// <param name="req">What the freeze call answered.</param>
    /// <param name="limitMs">B71: the wait that is left when several jobs of one answer are confirmed one after another (they share one limit). At least one look is always made.</param>
    public FreezeOutcome Confirm(FreezeRequest req, long limitMs = ConfirmLimitMs)
    {
        if (_job == IntPtr.Zero) return new FreezeOutcome(false, false, null, -1, req.Note);
        var elapsed = ElapsedMsHook ?? (() => Environment.TickCount64);
        var sleep = SleepMsHook ?? (ms => Thread.Sleep(ms));
        long start = elapsed();
        var stopped = new HashSet<int>();
        StopCheck c;
        IReadOnlyList<ProcSnap>? last;
        bool frozen;
        while (true)
        {
            stopped.Clear();
            last = TakeSnapshot();
            frozen = IsFrozenPerOs() == true;   // asked after the look: a job let go in between counts no held thread
            c = Evaluate(last, stopped, frozen);
            if (c != StopCheck.NotYet || elapsed() - start >= Math.Min(limitMs, ConfirmLimitMs)) break;
            sleep(ConfirmPollMs);
        }
        bool confirmed = c == StopCheck.Stopped;
        long took = elapsed() - start;
        var (n, states) = confirmed ? (0, null) : DescribeNotStopped(last, frozen);
        return new FreezeOutcome(req.Called, confirmed, confirmed ? BootClock.Now() : null, req.ProcessesInJob, req.Note, stopped, took, n, states, SeenBy(last, stopped));
    }

    /// <summary>The last snapshot by PID. Null when there was no snapshot (the list of the job could not be read: nothing can be said, not even "ended").</summary>
    private static IReadOnlyDictionary<int, ProcessSeen>? SeenBy(IReadOnlyList<ProcSnap>? snap, IReadOnlySet<int> stopped)
    {
        if (snap == null) return null;
        var d = new Dictionary<int, ProcessSeen>();
        foreach (var p in snap)
            d[p.Pid] = p.View switch
            {
                ProcView.Gone => ProcessSeen.Ended,
                ProcView.Unreadable => ProcessSeen.Unreadable,
                _ => stopped.Contains(p.Pid) ? ProcessSeen.Stopped : ProcessSeen.Running,
            };
        return d;
    }

    /// <summary>For the record: how many live threads of the snapshot are not stopped, and their states ("Running:1,Ready:2"; "unreadable" when a process could not be read). null states when nothing could be seen.</summary>
    internal static (int Count, string? States) DescribeNotStopped(IReadOnlyList<ProcSnap>? snap, bool jobFrozen = false)
    {
        if (snap == null) return (0, "no snapshot");
        var counts = new SortedDictionary<string, int>();
        int n = 0;
        foreach (var p in snap)
        {
            if (p.View == ProcView.Unreadable) { counts["unreadable"] = counts.GetValueOrDefault("unreadable") + 1; continue; }
            foreach (var t in p.Threads)
            {
                if (t.State == System.Diagnostics.ThreadState.Terminated) continue;
                if (IsStopped(t, jobFrozen)) continue;
                n++;
                string k = t.State == System.Diagnostics.ThreadState.Wait ? "Wait/" + t.Reason : t.State.ToString();
                counts[k] = counts.GetValueOrDefault(k) + 1;
            }
        }
        return (n, counts.Count == 0 ? null : string.Join(",", counts.Select(kv => kv.Key + ":" + kv.Value)));
    }

    /// <summary>Lets the job run again (the whole job at once). Reads the state back; an unconfirmed read is reported as such.</summary>
    public UnfreezeOutcome Unfreeze()
    {
        if (_job == IntPtr.Zero) return UnfreezeOutcome.Failed;
        if (!SetFrozen(false)) return UnfreezeOutcome.Failed;
        bool? frozen = IsFrozenPerOs();
        return frozen switch { false => UnfreezeOutcome.Unfrozen, true => UnfreezeOutcome.Failed, null => UnfreezeOutcome.Unconfirmed };
    }

    /// <summary>
    /// Ends every process in the job and waits (at most waitMs) for the OS to say the job is empty. A request to end is not an end: only Confirmed means nothing is left.
    /// A failed call or an unreadable count is Unconfirmed (returned, not thrown).
    /// </summary>
    public TerminateOutcome Terminate(int waitMs)
    {
        if (_job == IntPtr.Zero || !FreezeNative.TerminateJobObject(_job, 1)) return TerminateOutcome.Unconfirmed;
        var sw = Stopwatch.StartNew();
        int n;
        while ((n = ActiveProcesses()) > 0 && sw.ElapsedMilliseconds < waitMs) Thread.Sleep(EmptyPollMs);
        if (n < 0) return TerminateOutcome.Unconfirmed;
        return n == 0 ? TerminateOutcome.Confirmed : TerminateOutcome.StillRunning;
    }

    private bool SetFrozen(bool freeze)
    {
        IntPtr b = Marshal.AllocHGlobal(FreezeInfoSize);
        try
        {
            for (int i = 0; i < FreezeInfoSize; i++) Marshal.WriteByte(b, i, 0);
            Marshal.WriteInt32(b, 0, 1);                       // FreezeOperation
            Marshal.WriteByte(b, 4, (byte)(freeze ? 1 : 0));   // Freeze
            if (freeze && SetFrozenHook is { } hook) return hook(true);
            bool ok = FreezeNative.SetInformationJobObject(_job, ClsFreeze, b, FreezeInfoSize);
            if (freeze) _lastFreezeError = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    /// <summary>The job's own freeze flag as the OS reports it; null when it cannot be read.</summary>
    internal bool? IsFrozenPerOs()
    {
        IntPtr b = Marshal.AllocHGlobal(FreezeInfoSize);
        try
        {
            for (int i = 0; i < FreezeInfoSize; i++) Marshal.WriteByte(b, i, 0);
            if (!FreezeNative.QueryInformationJobObject(_job, ClsFreeze, b, FreezeInfoSize, out _)) return null;
            return Marshal.ReadByte(b, 4) != 0;
        }
        finally { Marshal.FreeHGlobal(b); }
    }

    /// <summary>Every live thread of every process in the job is seen stopped (IsStopped; looked at once, no waiting).</summary>
    internal bool AllThreadsStopped()
    {
        var snap = TakeSnapshot();
        return Evaluate(snap, new HashSet<int>(), IsFrozenPerOs() == true) == StopCheck.Stopped;
    }

    /// <summary>
    /// U3: one look, without waiting, at some processes of the job, for a freeze that was not confirmed within the limit of the answer (a loaded machine; a thread that stopped later).
    /// Null = nothing can be said: the job is closed, the OS does not call it frozen, or its list cannot be read. Otherwise those of <paramref name="pids"/> whose live threads were all seen stopped.
    /// Nothing is frozen, let go or ended.
    /// </summary>
    internal IReadOnlySet<int>? LookAt(IReadOnlySet<int> pids)
    {
        if (_job == IntPtr.Zero || IsFrozenPerOs() != true) return null;
        var snap = TakeSnapshot(pids);
        if (snap is null) return null;
        if (IsFrozenPerOs() != true) return null;   // let go while it was looked at: what was seen says nothing about now
        var stopped = new HashSet<int>();
        Evaluate(snap, stopped, true);
        return stopped;
    }

    /// <summary>What every process of the job (or only those in <paramref name="only"/>) looks like right now. Null = the list of processes could not be read.</summary>
    private IReadOnlyList<ProcSnap>? TakeSnapshot(IReadOnlySet<int>? only = null)
    {
        if (SnapshotHook is { } hook) return only is null ? hook() : hook()?.Where(x => only.Contains(x.Pid)).ToList();
        var ids = ProcessIds();
        if (ids == null) return null;
        // A later look (only) reads the system once for all it asks about: it runs while somebody waits for the state, possibly on a loaded machine.
        Dictionary<int, Process>? all = null;
        if (only is not null) { ids = ids.Where(only.Contains).ToList(); all = Process.GetProcesses().ToDictionary(x => x.Id); }
        var list = new List<ProcSnap>(ids.Count);
        try
        {
            foreach (int pid in ids)
            {
                Process? p = null;
                if (all is null) { try { p = Process.GetProcessById(pid); } catch (ArgumentException) { } }
                else all.Remove(pid, out p);
                if (p is null) { list.Add(new ProcSnap(pid, ProcView.Gone, Array.Empty<ThreadSnap>())); continue; }
                using (p)
                {
                    try
                    {
                        var ts = new List<ThreadSnap>();
                        foreach (ProcessThread t in p.Threads)
                        {
                            var st = t.ThreadState;
                            var why = st == System.Diagnostics.ThreadState.Wait ? t.WaitReason : default;
                            ts.Add(new ThreadSnap(st, why, st == System.Diagnostics.ThreadState.Wait && why != ThreadWaitReason.Suspended && HasSuspendCount(pid, t.Id)));
                        }
                        list.Add(new ProcSnap(pid, ProcView.Threads, ts));
                    }
                    catch (InvalidOperationException) { list.Add(new ProcSnap(pid, ProcView.Gone, Array.Empty<ThreadSnap>())); }   // exited while being read
                    catch (System.ComponentModel.Win32Exception) { list.Add(new ProcSnap(pid, ProcView.Unreadable, Array.Empty<ThreadSnap>())); }   // cannot be read: not confirmed
                }
            }
        }
        finally { if (all is not null) foreach (var p in all.Values) p.Dispose(); }
        return list;
    }

    /// <summary>Whether the OS holds a suspend count of 1 or more on this thread of this process right now (a job freeze is counted in it).
    /// False when it cannot be read or the thread id is no longer of that process: nothing is claimed then.</summary>
    internal static bool HasSuspendCount(int pid, int tid)
    {
        IntPtr h = FreezeNative.OpenThread(ThreadQueryLimitedInformation, false, tid);
        if (h == IntPtr.Zero) return false;
        try
        {
            return FreezeNative.GetProcessIdOfThread(h) == pid
                && FreezeNative.NtQueryInformationThread(h, ClsThreadSuspendCount, out int count, sizeof(int), IntPtr.Zero) == 0
                && count >= 1;
        }
        finally { FreezeNative.CloseHandle(h); }
    }

    /// <summary>
    /// The one judgement of "this thread is stopped", used by every look. A thread seen waiting with the reason "suspended" is.
    /// U3: while the OS calls the job frozen, so is a thread that waits for another reason and has a suspend count of 1 or more. It waits inside Windows (the pipe read every msys program keeps,
    /// such as Git's bash and rm; a file operation), the OS does not show it as suspended until that wait ends, and it is stopped before it goes on to the program's next step
    /// (an operation already handed to Windows may still finish). A running or ready thread, a waiting one with no suspend count, and a held one of a job that is not frozen are not counted.
    /// </summary>
    internal static bool IsStopped(ThreadSnap t, bool jobFrozen) =>
        t.State == System.Diagnostics.ThreadState.Wait && (t.Reason == ThreadWaitReason.Suspended || (jobFrozen && t.Held));

    /// <summary>
    /// The verdict on one snapshot. A process that is gone is skipped; a thread that has ended is skipped (it is stopped for good); a process that cannot be read, or an empty job, will not get better by waiting.
    /// A job where nothing could be inspected is not confirmed. stopped receives the processes whose own threads are all stopped.
    /// </summary>
    internal static StopCheck Evaluate(IReadOnlyList<ProcSnap>? snap, HashSet<int> stopped, bool jobFrozen = false)
    {
        if (snap == null) return StopCheck.NotYet;
        if (snap.Count == 0) return StopCheck.Hopeless;
        int inspected = 0;
        bool running = false, unreadable = false;
        foreach (var p in snap)
        {
            if (p.View == ProcView.Gone) continue;
            if (p.View == ProcView.Unreadable) { unreadable = true; continue; }
            inspected++;
            bool all = true;
            foreach (var t in p.Threads)
            {
                if (t.State == System.Diagnostics.ThreadState.Terminated) continue;
                if (IsStopped(t, jobFrozen)) continue;
                all = false; break;
            }
            if (all) stopped.Add(p.Pid); else running = true;
        }
        if (unreadable) return StopCheck.Hopeless;
        if (inspected == 0 || running) return StopCheck.NotYet;
        return StopCheck.Stopped;
    }

    public void Dispose()
    {
        if (_job != IntPtr.Zero) { FreezeNative.CloseHandle(_job); _job = IntPtr.Zero; }
    }
}

/// <summary>Time since the machine started, counting time asleep, immune to clock changes (QueryInterruptTime). Written to the ledger when a freeze is confirmed.</summary>
public static class BootClock
{
    public static TimeSpan Now()
    {
        if (!FreezeNative.QueryInterruptTime(out ulong t100ns)) return TimeSpan.FromMilliseconds(Environment.TickCount64);   // fallback: tick count (does not count sleep)
        return TimeSpan.FromTicks((long)t100ns);
    }
}
