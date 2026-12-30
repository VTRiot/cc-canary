using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Freeze;

// Whether the freeze took effect is looked at again and again until it did (or the limit passes), on a fake OS view and a fake clock:
// "waiting 10 ms" advances the clock and nothing sleeps, no process is made to run hot (load-test-guard). The tests that start real children only let the OS keep the processes alive.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class FreezeConfirmTests
{
    private const int P1 = 1001, P2 = 1002;
    private static readonly ThreadSnap Stopped = new(System.Diagnostics.ThreadState.Wait, ThreadWaitReason.Suspended);
    private static readonly ThreadSnap Running = new(System.Diagnostics.ThreadState.Running, default);
    private static readonly ThreadSnap Ended = new(System.Diagnostics.ThreadState.Terminated, default);
    private static ProcSnap Proc(int pid, params ThreadSnap[] ts) => new(pid, ProcView.Threads, ts);

    private sealed class Fake
    {
        public long Now;
        public int Looks;
        public int SleptTotal;
        public Func<int, IReadOnlyList<ProcSnap>?> Snapshot = _ => null;   // argument: how many looks were made before this one (0 = the first)
        public void Install(FreezeJob j)
        {
            j.ElapsedMsHook = () => Now;
            j.SleepMsHook = ms => { Now += ms; SleptTotal += ms; };
            j.SnapshotHook = () => Snapshot(Looks++);
        }
    }

    // T1
    [Fact]
    public void A_freeze_that_takes_a_few_looks_to_show_is_confirmed_when_it_shows()
    {
        using var job = FreezeJob.Create();
        var f = new Fake { Snapshot = n => new[] { Proc(P1, Stopped, n < 3 ? Running : Stopped) } };
        f.Install(job);
        var o = job.Freeze();
        Assert.True(o.Called);
        Assert.True(o.Confirmed, "a thread that was still running for the first 3 looks must not decide the answer");
        Assert.NotNull(o.ConfirmedAtSinceBoot);
        Assert.Equal(4, f.Looks);
        Assert.Equal(3 * FreezeJob.ConfirmPollMs, f.SleptTotal);
        Assert.Contains(P1, o.StoppedPids!);
    }

    // T1b
    [Fact]
    public void A_thread_that_has_ended_is_not_counted_and_a_running_one_still_is()
    {
        using var job = FreezeJob.Create();
        var f = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped, Ended, Stopped) } };
        f.Install(job);
        var o = job.Freeze();
        Assert.True(o.Confirmed);
        Assert.Equal(1, f.Looks);   // seen at the first look: no waiting

        var g = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped, Ended, Running) } };
        g.Install(job);
        Assert.False(job.Freeze().Confirmed);   // the ended thread does not hide the running one
        Assert.Equal(FreezeJob.ConfirmLimitMs, g.Now);
    }

    // T2
    [Fact]
    public void A_refused_call_with_everything_stopped_is_confirmed_and_the_refusal_is_recorded()
    {
        using var job = FreezeJob.Create();
        var f = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped, Stopped) } };
        f.Install(job);
        job.SetFrozenHook = _ => false;   // the OS says no (the job is already frozen)
        var o = job.Freeze();
        Assert.False(o.Called);
        Assert.True(o.Confirmed, "the state decides, not the answer of the call");
        Assert.False(string.IsNullOrWhiteSpace(o.Note));
        Assert.Contains("refused", o.Note);

        var g = new Fake { Snapshot = _ => new[] { Proc(P1, Running) } };
        g.Install(job);
        var o2 = job.Freeze();
        Assert.False(o2.Called);
        Assert.False(o2.Confirmed);   // refused and not stopped: still no claim
    }

    // T3
    [Fact]
    public void A_freeze_that_never_shows_gives_up_at_the_limit_without_hanging()
    {
        using var job = FreezeJob.Create();
        var f = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped, Running) } };
        f.Install(job);
        var sw = Stopwatch.StartNew();
        var o = job.Freeze();
        Assert.True(o.Called);
        Assert.False(o.Confirmed);
        Assert.Null(o.ConfirmedAtSinceBoot);
        Assert.Equal(FreezeJob.ConfirmLimitMs, f.Now);   // exactly the limit on the fake clock
        Assert.Equal(FreezeJob.ConfirmLimitMs / FreezeJob.ConfirmPollMs + 1, f.Looks);
        Assert.True(sw.ElapsedMilliseconds < 400, "the fake clock is used: nothing really waited");
        Assert.DoesNotContain(P1, o.StoppedPids!);
    }

    [Fact]
    public void An_empty_job_and_an_unreadable_process_do_not_wait()
    {
        using var job = FreezeJob.Create();
        var empty = new Fake { Snapshot = _ => Array.Empty<ProcSnap>() };
        empty.Install(job);
        Assert.False(job.Freeze().Confirmed);
        Assert.Equal(0, empty.Now);

        var unreadable = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped), new ProcSnap(P2, ProcView.Unreadable, Array.Empty<ThreadSnap>()) } };
        unreadable.Install(job);
        Assert.False(job.Freeze().Confirmed);
        Assert.Equal(0, unreadable.Now);

        var gone = new Fake { Snapshot = _ => new[] { Proc(P1, Stopped), new ProcSnap(P2, ProcView.Gone, Array.Empty<ThreadSnap>()) } };
        gone.Install(job);
        Assert.True(job.Freeze().Confirmed);   // a process that left while looking is skipped
    }

    // T4: two real children in one job (a "Multiple" ring); the fake OS view says which of them is stopped.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Each_party_gets_the_answer_for_its_own_process(bool firstStopped, bool secondStopped)
    {
        using var kids = new SleepyChildren();
        var c1 = kids.Start();
        var c2 = kids.Start();
        var id1 = kids.IdentityOf(c1); var id2 = kids.IdentityOf(c2);

        var now = DateTimeOffset.UtcNow;
        const string decoy = @"C:\guard\1000c000\a.dat";
        var book = new AttributionBook();
        foreach (var (id, c) in new[] { (id1, c1), (id2, c2) })
        {
            book.Add(new ProcessBirth(id, 1, "powershell.exe", TestProcessImage.PathOf(c), null));
            book.Add(new FileOpen(id.Pid, id.StartFileTime, decoy, now, FileOpKind.Delete));
        }
        var policy = new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());
        var fake = new Fake
        {
            Snapshot = _ => new[]
            {
                Proc(id1.Pid, firstStopped ? Stopped : Running),
                Proc(id2.Pid, secondStopped ? Stopped : Running),
            },
        };
        using var responder = new StopResponder(book, policy, killOnClose: true) { JobSetup = fake.Install };

        var o = responder.Respond(decoy, now, null, TimeSpan.Zero);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.Equal(2, o.Parties.Count);
        var p1 = o.Parties.Single(p => p.Pid == id1.Pid);
        var p2 = o.Parties.Single(p => p.Pid == id2.Pid);
        Assert.Equal(firstStopped, p1.Frozen);
        Assert.Equal(secondStopped, p2.Frozen);
        if (!p1.Frozen) Assert.False(string.IsNullOrWhiteSpace(p1.Note));
        if (!p2.Frozen) Assert.False(string.IsNullOrWhiteSpace(p2.Note));
    }
}

/// <summary>Two light children for the party test (a cmd that waits on ping: nothing runs hot). Kills what it started when the test ends; touches no other process.</summary>
internal sealed class SleepyChildren : IDisposable
{
    private readonly List<Process> _all = new();

    public Process Start()
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "cmd.exe")) { CreateNoWindow = true, UseShellExecute = false };
        foreach (var a in new[] { "/c", "ping -n 60 127.0.0.1 > nul" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        _all.Add(p);
        return p;
    }

    public ProcessIdentity IdentityOf(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child already gone");

    public void Dispose()
    {
        foreach (var p in _all)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            try { p.WaitForExit(5000); } catch (InvalidOperationException) { }
            p.Dispose();
        }
    }
}
