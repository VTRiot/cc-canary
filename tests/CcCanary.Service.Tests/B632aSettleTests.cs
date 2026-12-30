using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;

namespace CcCanary.Service.Tests;

// B63-2 stage A: what a clean-up settles. A live process is not settled as "gone" for a start time a little off, nor for a start time the history could not confirm; a new answer's value replaces the row's.
[Collection("RealFreeze")]
public class B632aSettleTests
{
    private static StoppedParty Row(ProcessIdentity id, long shiftMs = 0, bool unconfirmed = false) =>
        new("x.exe", id.Pid, DateTimeOffset.FromFileTime(id.StartFileTime + shiftMs * TimeSpan.TicksPerMillisecond), "主", false, "n") { IdentityUnconfirmed = unconfirmed };

    private static StopOutcome Outcome(params StoppedParty[] rows) => new(AttributionKind.Unique, "r", rows);

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(-1, false, false)]
    [InlineData(60, false, true)]
    [InlineData(-60, false, true)]
    [InlineData(1, true, false)]
    [InlineData(60, true, false)]
    public void A_live_process_is_gone_only_for_a_confirmed_start_time_far_from_the_rows(long shiftMs, bool unconfirmed, bool gone)
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        h.Engine.Absorb(Outcome(Row(AdminHarness.Id(p), shiftMs, unconfirmed)));
        var report = h.Engine.Resolve(ResolveAction.Terminate);
        Assert.Equal(gone ? 0 : 1, report.Remaining);
        Assert.Equal(gone ? StoppedParty.ResolvedGone : null, h.Status().Stopped!.Single().Resolution);
        Assert.False(p.HasExited);
    }

    [Fact]
    public void An_unconfirmed_row_of_a_process_that_does_not_exist_is_gone()
    {
        using var h = new AdminHarness();
        h.Engine.Absorb(Outcome(Row(new ProcessIdentity(0x7FFFFFE1, DateTime.UtcNow.ToFileTimeUtc()), unconfirmed: true)));
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Unfreeze).Remaining);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void The_new_answers_value_replaces_the_rows(bool first, bool then, bool gone)
    {
        using var h = new AdminHarness();
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Row(id, 60, first)));
        h.Engine.Absorb(Outcome(Row(id, 60, then)));
        Assert.Single(h.Status().Stopped!);
        Assert.Equal(gone ? 0 : 1, h.Engine.Resolve(ResolveAction.Terminate).Remaining);
    }

    // A row that was put in a job keeps that when a later answer of the same opponent did not put it in one (and could not confirm it any more): the frozen process can still be let go.
    [Fact]
    public void A_later_answer_that_put_nobody_in_a_job_does_not_take_the_rows_job_away()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        Assert.True(h.Status().Stopped!.Single().Frozen);
        var listed = h.Status().Stopped!.Single();
        h.Engine.Absorb(Outcome(new StoppedParty("x.exe", listed.Pid, listed.StartedAt, "主", false, "n") { IdentityUnconfirmed = true }));
        Assert.Single(h.Status().Stopped!);
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Unfreeze).Remaining);
        Assert.Equal(StoppedParty.ResolvedUnfrozen, h.Status().Stopped!.Single().Resolution);
        Assert.False(AdminHarness.IsFrozen(culprit));
    }

    // ... and a row that was first listed without a job gets it from the answer that put the process in one.
    [Fact]
    public void A_row_listed_without_a_job_gets_it_from_a_later_answer()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        var bare = Row(AdminHarness.Id(culprit), unconfirmed: true);
        h.Engine.Absorb(Outcome(bare));
        h.RingWith(culprit);
        h.Engine.Absorb(Outcome(bare));   // unconfirmed again: only what the row carries can lead to the job
        Assert.Single(h.Status().Stopped!);
        Assert.True(AdminHarness.IsFrozen(culprit));
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Unfreeze).Remaining);
        Assert.False(AdminHarness.IsFrozen(culprit));
    }

    // An unconfirmed row that nobody was put in a job for does not end the process of a job that has the PID.
    [Fact]
    public void Ending_does_not_reach_a_job_from_an_unconfirmed_row()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Unfreeze).Remaining);   // it runs again; its job is kept
        h.Engine.Absorb(Outcome(Row(AdminHarness.Id(culprit), 2, unconfirmed: true)));
        Assert.Equal(1, h.Engine.Resolve(ResolveAction.Terminate).Remaining);
        Assert.False(culprit.HasExited);
    }

    // The guard line: a frozen opponent is not settled by the password until the OS shows it is let go. Here one of the two jobs that hold it stays frozen.
    [Fact]
    public void A_frozen_opponent_that_another_job_still_holds_is_not_settled_by_unfreezing()
    {
        using var h = new AdminHarness();
        var responder = (StopResponder)typeof(WatchEngine).GetField("_responder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(h.Engine)!;
        var jobs = new List<FreezeJob>();
        responder.JobSetup = jobs.Add;
        var culprit = h.Kids.Sleeper();
        string decoy = h.RingWith(culprit);
        Assert.Equal(UnfreezeOutcome.Unfrozen, jobs[0].Unfreeze());
        var now = DateTimeOffset.UtcNow;
        h.Src.Emit(new FileOpen(culprit.Id, null, decoy, now, FileOpKind.Delete));
        Assert.True(Assert.Single(responder.Respond(decoy, now, null, TimeSpan.Zero).Parties, p => p.Pid == culprit.Id).Frozen);
        Assert.Equal(2, jobs.Count);
        jobs[0].RequestFreeze();
        h.Engine.Absorb(Outcome(Row(AdminHarness.Id(culprit), 1)));   // a second row, 1 ms off, for the frozen process

        var report = h.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(2, report.Remaining);
        Assert.Equal(0, report.Resolved);
        Assert.All(h.Status().Stopped!, x => Assert.Null(x.Resolution));
        Assert.True(AdminHarness.IsFrozen(culprit));

        h.Engine.Resolve(ResolveAction.Terminate);
        Assert.All(h.Status().Stopped!, x => Assert.Equal(StoppedParty.ResolvedTerminated, x.Resolution));
        Assert.True(culprit.WaitForExit(8000));
    }

    // A row a little off a frozen opponent reaches its job; an unconfirmed one at the same PID is not settled by that job's result.
    [Fact]
    public void Only_a_confirmed_row_is_settled_by_the_job_of_the_opponent_with_its_PID()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        Assert.True(h.Status().Stopped!.Single().Frozen);
        var id = AdminHarness.Id(culprit);
        h.Engine.Absorb(Outcome(Row(id, 1), Row(id, 2, unconfirmed: true)));
        h.Engine.Resolve(ResolveAction.Unfreeze);
        var rows = h.Status().Stopped!;
        Assert.Equal(new[] { StoppedParty.ResolvedUnfrozen, StoppedParty.ResolvedUnfrozen, null }, rows.Select(r => r.Resolution).ToArray());
        Assert.False(culprit.HasExited);
    }
}
