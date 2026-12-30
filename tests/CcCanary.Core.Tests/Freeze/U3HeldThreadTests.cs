using System.Diagnostics;
using System.Runtime.InteropServices;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;
using ThreadState = System.Diagnostics.ThreadState;

namespace CcCanary.Core.Tests.Freeze;

// U3: a program built on msys (bash, rm of Git) keeps one thread that waits inside Windows on a pipe. Under a job freeze that thread is not shown as "suspended",
// although the OS holds a suspend count on it and it cannot go on to the next line of the program. Before the fix such a program was never confirmed frozen.
// Real processes are only the ones started here; the only file a deletion is aimed at is a decoy in this test's own temp folder.
[Collection("RealFreeze")]
public class U3HeldThreadTests
{
    private const string Rm = @"C:\Program Files\Git\usr\bin\rm.exe";

    private static FreezeExclusionPolicy Policy() =>
        new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>());

    private const int P1 = 1001, P2 = 1002;
    private static readonly ThreadSnap Suspended = new(ThreadState.Wait, ThreadWaitReason.Suspended);
    private static readonly ThreadSnap HeldWait = new(ThreadState.Wait, ThreadWaitReason.Executive, Held: true);
    private static readonly ThreadSnap FreeWait = new(ThreadState.Wait, ThreadWaitReason.Executive);   // suspend count 0: the freeze has no hold on it
    private static readonly ThreadSnap HeldRunning = new(ThreadState.Running, default, Held: true);
    private static ProcSnap Proc(int pid, params ThreadSnap[] ts) => new(pid, ProcView.Threads, ts);

    private static StopCheck Judge(bool jobFrozen, params ThreadSnap[] ts) => FreezeJob.Evaluate(new[] { Proc(P1, ts) }, new HashSet<int>(), jobFrozen);

    [Fact]
    public void A_held_wait_counts_only_while_the_job_is_frozen()
    {
        Assert.Equal(StopCheck.Stopped, Judge(true, Suspended, HeldWait));
        Assert.Equal(StopCheck.NotYet, Judge(false, Suspended, HeldWait));
        Assert.Equal(StopCheck.Stopped, Judge(false, Suspended, Suspended));   // "suspended" counts as before
        Assert.Equal((0, (string?)null), FreezeJob.DescribeNotStopped(new[] { Proc(P1, Suspended, HeldWait) }, jobFrozen: true));
    }

    [Fact]
    public void A_wait_with_no_suspend_count_and_a_thread_that_runs_are_not_counted()
    {
        Assert.Equal(StopCheck.NotYet, Judge(true, Suspended, FreeWait));
        Assert.Equal(StopCheck.NotYet, Judge(true, HeldWait, FreeWait));
        Assert.Equal(StopCheck.NotYet, Judge(true, Suspended, HeldRunning));
        Assert.Equal((1, (string?)"Wait/Executive:1"), FreezeJob.DescribeNotStopped(new[] { Proc(P1, HeldWait, FreeWait) }, jobFrozen: true));
    }

    // Whether the job is frozen is what the OS says, not what the freeze call answered.
    [Fact]
    public void The_check_counts_a_held_wait_by_what_the_OS_says_of_the_job()
    {
        static void Fake(FreezeJob job)
        {
            long now = 0;
            job.ElapsedMsHook = () => now;
            job.SleepMsHook = ms => now += ms;
            job.SnapshotHook = () => new[] { Proc(P1, Suspended, HeldWait) };
        }
        using var notFrozen = FreezeJob.Create();
        Fake(notFrozen);
        notFrozen.SetFrozenHook = _ => true;   // the call "succeeds", the job is not frozen
        var o = notFrozen.Freeze();
        Assert.False(o.Confirmed);
        Assert.Equal("Wait/Executive:1", o.NotStoppedStates);
        Assert.False(notFrozen.AllThreadsStopped());

        using var frozen = FreezeJob.Create(killOnClose: true);
        Fake(frozen);
        Assert.True(frozen.Freeze().Confirmed);
        Assert.True(frozen.AllThreadsStopped());
    }

    [Fact]
    public void A_later_look_answers_only_for_the_processes_asked_and_only_for_a_frozen_job()
    {
        using var job = FreezeJob.Create(killOnClose: true);
        job.SnapshotHook = () => new[] { Proc(P1, Suspended, HeldWait), Proc(P2, FreeWait) };
        Assert.Null(job.LookAt(new HashSet<int> { P1 }));   // not frozen: nothing is said
        Assert.True(job.RequestFreeze().Called);
        Assert.Equal(new[] { P1 }, job.LookAt(new HashSet<int> { P1, P2 })!.ToArray());
        Assert.Empty(job.LookAt(new HashSet<int> { P2 })!);
        Assert.Equal(UnfreezeOutcome.Unfrozen, job.Unfreeze());
        Assert.Null(job.LookAt(new HashSet<int> { P1 }));
    }

    [Fact]
    public void A_later_look_says_nothing_when_the_job_is_let_go_while_it_is_looked_at()
    {
        using var job = FreezeJob.Create(killOnClose: true);
        Assert.True(job.RequestFreeze().Called);
        bool letGo = false;
        job.SnapshotHook = () =>
        {
            if (!letGo) { letGo = true; Assert.Equal(UnfreezeOutcome.Unfrozen, job.Unfreeze()); }
            return new[] { Proc(P1, Suspended) };   // seen suspended, but not held by this job any more
        };
        Assert.Null(job.LookAt(new HashSet<int> { P1 }));
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int SuspendThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    // The real OS: the count that is read is 0 for a thread that only waits, and 1 or more once somebody holds it.
    [Fact]
    public void The_suspend_count_is_read_from_the_thread_of_that_process_only()
    {
        using var kids = new SleepyChildren();
        var c = kids.Start();
        Thread.Sleep(300);
        c.Refresh();
        int tid = c.Threads[0].Id;
        Assert.False(FreezeJob.HasSuspendCount(c.Id, tid));
        IntPtr h = OpenThread(0x0002 /* suspend and resume */, false, tid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            Assert.NotEqual(-1, SuspendThread(h));
            try
            {
                Assert.True(FreezeJob.HasSuspendCount(c.Id, tid));
                Assert.False(FreezeJob.HasSuspendCount(Environment.ProcessId, tid));   // a thread id that is not of the process asked about
            }
            finally { ResumeThread(h); }
        }
        finally { CloseHandle(h); }
    }

    // The product path: the decoy lock breaks, the responder freezes, lets the lock go, then looks whether the freeze took hold.
    [Fact]
    public void Git_rm_stopped_on_a_decoy_is_confirmed_frozen()
    {
        Assert.True(File.Exists(Rm), "Git for Windows is needed for this test: " + Rm);
        using var dir = new TempDir();
        string decoy = Path.Combine(dir.Sub("1000c000"), "1000c001.txt");
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(decoy), StringComparison.OrdinalIgnoreCase);
        File.WriteAllBytes(decoy, new byte[9000]);

        var (held, granted) = DecoyLock.TryAcquire(decoy, Timeout.InfiniteTimeSpan);
        Assert.True(held is not null, "the lock was not granted: " + granted.Win32Error);
        using var decoyLock = held!;
        using var rang = new ManualResetEventSlim();
        decoyLock.Broken += (_, _) => rang.Set();

        var psi = new ProcessStartInfo(Rm) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-f", "--", decoy.Replace('\\', '/') }) psi.ArgumentList.Add(a);
        using var rm = Process.Start(psi)!;
        try
        {
            Assert.True(rang.Wait(15000), "rm did not reach the decoy");
            var id = ProcessProbe.TryGetIdentity(rm.Id)!.Value;
            var at = DateTimeOffset.UtcNow;
            var book = new AttributionBook();
            book.Add(new ProcessBirth(id, 1, "rm.exe", Rm, null));
            book.Add(new FileOpen(id.Pid, id.StartFileTime, decoy, at, FileOpKind.Delete));
            using var responder = new StopResponder(book, Policy(), killOnClose: true);

            var outcome = responder.Respond(decoy, at, null, TimeSpan.Zero, new RingHold(_ => { }, decoyLock.Release));

            var party = Assert.Single(outcome.Parties);
            Assert.Equal(rm.Id, party.Pid);
            Assert.True(party.Frozen, "not confirmed: " + party.Note);
            Assert.Null(party.Note);
            Assert.False(rm.HasExited);
            Assert.True(File.Exists(decoy), "rm went on past the decoy");
        }
        finally
        {
            if (!rm.HasExited) rm.Kill();
            rm.WaitForExit(5000);
        }
    }
}
