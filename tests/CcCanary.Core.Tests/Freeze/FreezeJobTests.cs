using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Freeze;

/// <summary>
/// Freezes real child processes and checks that every thread is seen stopped within the product's 1000 ms limit (FreezeJob.ConfirmLimitMs). That check is
/// a race against the CPU, so these tests run alone, not beside the other classes' decoy, pipe and child-process work (DisableParallelization).
/// </summary>
[CollectionDefinition("RealFreeze", DisableParallelization = true)]
public sealed class RealFreezeCollection { }

[Collection("RealFreeze")]
public class FreezeJobTests
{
    [Fact]
    public void Freeze_stops_child_and_grandchild_unfreeze_restarts_them_terminate_leaves_none()
    {
        using var h = new CounterChildren();
        var child = h.StartChild(withGrandchild: true);
        Assert.True(CounterChildren.WaitStarted(h.ChildOut, 15000), "the child did not start counting");

        Assert.Equal(AttachResult.Attached, h.Job.Attach(h.IdentityOf(child)));
        File.WriteAllText(h.GoFile, "go");   // only now does the child start the grandchild: it is born inside the job
        Assert.True(CounterChildren.WaitStarted(h.GrandOut, 20000), "the grandchild did not start counting");
        Assert.True(h.Job.ActiveProcesses() >= 2, "the grandchild did not join the job");
        h.NoteJobMembers();

        var f = h.Job.Freeze();
        Assert.True(f.Called);
        Assert.True(f.Confirmed, "frozen was not confirmed: took " + f.ConfirmElapsedMs + " ms, " + f.NotStoppedThreads + " thread(s) not stopped (" + f.NotStoppedStates + "), processes in job " + f.ProcessesInJob);
        Assert.NotNull(f.ConfirmedAtSinceBoot);
        Assert.True(f.ConfirmedAtSinceBoot!.Value <= BootClock.Now());
        Assert.True(f.ProcessesInJob >= 2);

        long c0 = CounterChildren.Size(h.ChildOut), g0 = CounterChildren.Size(h.GrandOut);
        Thread.Sleep(400);
        Assert.Equal(c0, CounterChildren.Size(h.ChildOut));
        Assert.Equal(g0, CounterChildren.Size(h.GrandOut));

        Assert.Equal(UnfreezeOutcome.Unfrozen, h.Job.Unfreeze());
        Assert.True(CounterChildren.WaitGrows(h.ChildOut, c0, 5000), "child did not resume");
        Assert.True(CounterChildren.WaitGrows(h.GrandOut, g0, 5000), "grandchild did not resume");

        // terminate while frozen too: the end must work on a frozen job
        Assert.True(h.Job.Freeze().Confirmed);
        Assert.Equal(TerminateOutcome.Confirmed, h.Job.Terminate(8000));
        Assert.Equal(0, h.Job.ActiveProcesses());
        // nothing of ours is left running (the harness also checks every process it saw when the test ends)
        long c1 = CounterChildren.Size(h.ChildOut), g1 = CounterChildren.Size(h.GrandOut);
        Thread.Sleep(300);
        Assert.Equal(c1, CounterChildren.Size(h.ChildOut));
        Assert.Equal(g1, CounterChildren.Size(h.GrandOut));
    }

    [Fact]
    public void A_record_with_another_start_time_is_not_touched()
    {
        using var h = new CounterChildren();
        var child = h.StartChild(withGrandchild: false);
        Assert.True(CounterChildren.WaitStarted(h.ChildOut, 15000));
        var real = h.IdentityOf(child);
        var fake = real with { StartFileTime = real.StartFileTime + 10_000_000 };   // one second later: a reused PID looks like this

        Assert.Equal(IdentityCheck.Different, ProcessProbe.Verify(fake));
        Assert.Equal(AttachResult.IdentityMismatch, h.Job.Attach(fake));
        Assert.Equal(0, h.Job.ActiveProcesses());   // not put in the job

        var f = h.Job.Freeze();   // nothing in the job: nothing to freeze, and no claim that it was
        Assert.False(f.Confirmed);
        long s0 = CounterChildren.Size(h.ChildOut);
        Assert.True(CounterChildren.WaitGrows(h.ChildOut, s0, 5000), "the real process was affected by an operation made with a wrong record");
        Assert.Equal(IdentityCheck.Same, ProcessProbe.Verify(real));
    }

    [Fact]
    public void A_process_that_has_ended_is_reported_as_not_running()
    {
        using var h = new CounterChildren();
        var child = h.StartChild(withGrandchild: false);
        Assert.True(CounterChildren.WaitStarted(h.ChildOut, 15000));
        var id = h.IdentityOf(child);
        child.Kill(entireProcessTree: true);
        child.WaitForExit(5000);
        Assert.Equal(IdentityCheck.Gone, ProcessProbe.Verify(id));
        Assert.Equal(AttachResult.NotRunning, h.Job.Attach(id));
    }

    [Fact]
    public void Verify_on_this_process_is_Same_and_a_shifted_time_is_Different()
    {
        var me = ProcessProbe.TryGetIdentity(Environment.ProcessId);
        Assert.NotNull(me);
        Assert.Equal(IdentityCheck.Same, ProcessProbe.Verify(me!.Value));
        Assert.Equal(IdentityCheck.Different, ProcessProbe.Verify(me.Value with { StartFileTime = me.Value.StartFileTime - 1 }));
    }

    [Fact]
    public void Terminate_on_a_closed_job_says_unconfirmed_and_does_not_throw()
    {
        var job = FreezeJob.Create();
        Assert.Equal(0, job.ActiveProcesses());
        job.Dispose();
        Assert.Equal(-1, job.ActiveProcesses());
        Assert.Equal(TerminateOutcome.Unconfirmed, job.Terminate(100));
        Assert.False(job.Freeze().Called);
        Assert.Equal(UnfreezeOutcome.Failed, job.Unfreeze());
    }

    [Fact]
    public void Terminate_of_an_empty_job_is_confirmed_empty()
    {
        using var job = FreezeJob.Create();
        Assert.Equal(TerminateOutcome.Confirmed, job.Terminate(100));
    }

    [Fact]
    public void The_boot_clock_moves_forward()
    {
        var a = BootClock.Now();
        Thread.Sleep(30);
        var b = BootClock.Now();
        Assert.True(a > TimeSpan.Zero);
        Assert.True(b > a);
    }
}
