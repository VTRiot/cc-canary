using System.Diagnostics;
using System.Text.Json;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B63-2 stage A: the two things a clean-up judges a listed party by ("gone" and "held"), the row's "identity not confirmed", and how a job is searched and let go.
// The processes are this test's own cmd.exe waiting on ping.
[Collection("RealFreeze")]
public class B632aStandardsTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const long Ms = TimeSpan.TicksPerMillisecond;

    private static StoppedParty Row(int pid, long start, bool unconfirmed = false) =>
        new("x.exe", pid, DateTimeOffset.FromFileTime(start), "主", false) { IdentityUnconfirmed = unconfirmed };

    private static StoppedParty Row(ProcessIdentity id, long shiftMs = 0, bool unconfirmed = false) => Row(id.Pid, id.StartFileTime + shiftMs * Ms, unconfirmed);

    private static ProcessIdentity Shift(ProcessIdentity id, long ms) => new(id.Pid, id.StartFileTime + ms * Ms);

    private static void Record(AttributionBook book, ProcessIdentity id, bool unconfirmed = false) =>
        book.Add(new ProcessBirth(id, 1, "cmd.exe", @"C:\x\cmd.exe", "cmd /c ping", Unconfirmed: unconfirmed));

    private sealed class Rig : IDisposable
    {
        public readonly SleepyChildren Kids = new();
        public readonly AttributionBook Book = new();
        public readonly List<FreezeJob> Jobs = new();
        public readonly StopResponder Responder;
        public Rig()
        {
            var policy = new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\Windows", Array.Empty<string>());
            Responder = new StopResponder(Book, policy, new AgentRegistry(Array.Empty<AgentPattern>()), killOnClose: true) { JobSetup = Jobs.Add };
        }
        public (Process P, ProcessIdentity Id) Born(bool record = true)
        {
            var p = Kids.Start();
            var id = Kids.IdentityOf(p);
            if (record) Record(Book, id);
            return (p, id);
        }
        public StopOutcome Ring(params ProcessIdentity[] touched)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var id in touched) Book.Add(new FileOpen(id.Pid, id.StartFileTime, Decoy, now, FileOpKind.Delete));
            return Responder.Respond(Decoy, now, null, TimeSpan.Zero);
        }
        public bool Held(StoppedParty row) => Responder.ReadJobs().Held(row);
        public void Dispose() { Responder.Dispose(); Kids.Dispose(); }
    }

    // ---- gone ----

    public enum Os { Missing, Unreadable, Same }

    [Theory]
    [InlineData(Os.Missing, 0, false, true)]
    [InlineData(Os.Missing, 0, true, true)]
    [InlineData(Os.Unreadable, 0, false, false)]
    [InlineData(Os.Unreadable, 0, true, false)]
    [InlineData(Os.Same, 0, false, false)]
    [InlineData(Os.Same, 0, true, false)]
    [InlineData(Os.Same, 1 * Ms, false, false)]
    [InlineData(Os.Same, -1 * Ms, false, false)]
    [InlineData(Os.Same, 50 * Ms, false, false)]
    [InlineData(Os.Same, -50 * Ms, false, false)]
    [InlineData(Os.Same, 50 * Ms, true, false)]
    [InlineData(Os.Same, 50 * Ms + 1, false, true)]
    [InlineData(Os.Same, -50 * Ms - 1, false, true)]
    [InlineData(Os.Same, 50 * Ms + 1, true, false)]
    [InlineData(Os.Same, 60 * Ms, false, true)]
    public void Gone_is_no_process_or_a_start_time_far_from_a_confirmed_one(Os os, long osMinusRow, bool unconfirmed, bool gone)
    {
        long start = DateTime.UtcNow.ToFileTimeUtc();
        (IdentityCheck, ProcessIdentity) Read(int pid) => os switch
        {
            Os.Missing => (IdentityCheck.Gone, default),
            Os.Unreadable => (IdentityCheck.Unknown, default),
            _ => (IdentityCheck.Same, new ProcessIdentity(pid, start + osMinusRow)),
        };
        Assert.Equal(gone, StopResponder.IsGone(Row(1234, start, unconfirmed), Read));
    }

    // ---- the row's "identity not confirmed" ----

    [Fact]
    public void The_row_says_whether_the_record_confirmed_the_identity()
    {
        using var r = new Rig();
        var (_, confirmed) = r.Born();
        var (_, unconfirmed) = r.Born(record: false);
        Record(r.Book, unconfirmed, unconfirmed: true);
        var o = r.Ring(confirmed, unconfirmed);
        Assert.False(Assert.Single(o.Parties, p => p.Pid == confirmed.Pid).IdentityUnconfirmed);
        Assert.True(Assert.Single(o.Parties, p => p.Pid == unconfirmed.Pid).IdentityUnconfirmed);
    }

    [Fact]
    public void A_row_left_over_by_an_error_still_says_the_identity_was_not_confirmed()
    {
        using var r = new Rig();
        var (_, first) = r.Born();
        var (_, second) = r.Born(record: false);
        Record(r.Book, second, unconfirmed: true);
        r.Responder.JobSetup = _ => throw new InvalidOperationException("test");
        var o = r.Ring(first, second);
        Assert.NotNull(o.Error);
        Assert.False(Assert.Single(o.Parties, p => p.Pid == first.Pid).IdentityUnconfirmed);
        Assert.True(Assert.Single(o.Parties, p => p.Pid == second.Pid).IdentityUnconfirmed);
    }

    // No record at all (only a source that names the start time gets here): the row is unconfirmed, and the very pair that was put in the job can still be ended.
    [Fact]
    public void A_party_with_no_record_is_unconfirmed_and_its_exact_identity_still_reaches_its_job()
    {
        using var r = new Rig();
        var (p, id) = r.Born(record: false);
        var row = Assert.Single(r.Ring(id).Parties);
        Assert.True(row.Frozen, row.Note);
        Assert.True(row.IdentityUnconfirmed);
        Assert.True(r.Held(row));
        Assert.Equal(id, row.PutInJob);
        Assert.True(Assert.Single(r.Responder.Terminate(new[] { row })).Done);
        Assert.True(p.WaitForExit(8000));
    }

    // No record, and the start time the source named is a little off the OS's: the job holds the OS identity, the row carries the named one. The row this responder froze must still reach its job.
    [Theory]
    [InlineData(true, false, -1)]
    [InlineData(false, false, -1)]
    [InlineData(true, true, -1)]
    [InlineData(false, true, -1)]
    [InlineData(false, false, 0)]
    public void A_frozen_row_with_no_record_and_a_start_time_a_little_off_still_reaches_its_job(bool terminate, bool heldAlready, long shiftMs)
    {
        using var r = new Rig();
        var (p, id) = r.Born(record: false);
        var named = Shift(id, shiftMs);
        if (heldAlready) Assert.True(Assert.Single(r.Ring(id).Parties).Frozen);   // the second ring finds it already held and uses that job
        var row = Assert.Single(r.Ring(named).Parties, x => x.StartedAt.ToFileTime() == named.StartFileTime);
        Assert.True(row.Frozen, row.Note);
        Assert.True(row.IdentityUnconfirmed);
        Assert.True(r.Held(row));
        Assert.Equal(id, row.PutInJob);   // the OS identity, not the one the row carries
        var rows = new[] { row };
        Assert.True(Assert.Single(terminate ? r.Responder.Terminate(rows) : r.Responder.Unfreeze(rows)).Done);
        if (terminate) Assert.True(p.WaitForExit(8000));
        else Assert.False(r.Jobs[0].IsFrozenPerOs());
    }

    [Fact]
    public void A_job_left_empty_after_its_end_was_confirmed_does_not_hold_or_block_a_later_one()
    {
        using var r = new Rig();
        var (first, a) = r.Born();
        r.Ring(a);
        Assert.True(Assert.Single(r.Responder.Terminate(new[] { a })).Done);
        Assert.True(first.WaitForExit(8000));
        var (_, b) = r.Born();
        Assert.True(Assert.Single(r.Ring(b).Parties, x => x.Pid == b.Pid).Frozen);
        Assert.True(Assert.Single(r.Responder.Unfreeze(new[] { b })).Done);
        Assert.False(r.Held(Row(b, 60)));
    }

    [Fact]
    public void The_unconfirmed_mark_is_neither_in_the_records_nor_on_the_pipe()
    {
        var row = Row(1, DateTime.UtcNow.ToFileTimeUtc(), unconfirmed: true) with { PutInJob = new ProcessIdentity(1, 2) };
        var status = new StatusResponse(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, Array.Empty<PlaceStatus>(), "t", DateTimeOffset.UtcNow, new[] { row });
        foreach (var json in new[] { JsonSerializer.Serialize(row), JsonSerializer.Serialize(status, IpcProtocol.Json) })
        {
            Assert.Contains("x.exe", json);
            Assert.DoesNotContain("Unconfirmed", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PutInJob", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- how a job is searched ----

    [Theory]
    [InlineData(true, 1, false, true)]
    [InlineData(true, -50, false, true)]
    [InlineData(true, 60, false, false)]
    [InlineData(true, 1, true, false)]
    [InlineData(false, 1, false, true)]
    [InlineData(false, 60, false, false)]
    [InlineData(false, 1, true, false)]
    [InlineData(true, 0, false, true)]
    [InlineData(true, 0, true, false)]    // an unconfirmed start time that happens to match exactly, on a row nobody was put in a job for: not that job's
    [InlineData(false, 0, true, false)]
    public void The_operation_finds_a_member_within_the_tolerance_and_never_from_an_unconfirmed_start(bool terminate, long shiftMs, bool unconfirmed, bool found)
    {
        using var r = new Rig();
        var (p, id) = r.Born();
        Assert.True(Assert.Single(r.Ring(id).Parties).Frozen);
        var asked = Shift(id, shiftMs);
        var rows = new[] { Row(id, shiftMs, unconfirmed) };
        var result = Assert.Single(terminate ? r.Responder.Terminate(rows) : r.Responder.Unfreeze(rows));
        Assert.Equal(asked, result.Id);
        Assert.Equal(found, result.Done);
        if (!found) { Assert.Equal("not in a job", result.Note); Assert.False(p.HasExited); Assert.True(r.Jobs[0].IsFrozenPerOs()); }
        else if (terminate) Assert.True(p.WaitForExit(8000));
        else Assert.False(r.Jobs[0].IsFrozenPerOs());
    }

    // ---- held ----

    [Fact]
    public void A_member_is_held_within_the_tolerance_even_when_its_job_runs_again()
    {
        using var r = new Rig();
        var (_, id) = r.Born();
        r.Ring(id);
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        Assert.True(r.Held(Row(id)));
        Assert.True(r.Held(Row(id, 50)));
        Assert.False(r.Held(Row(id, 60)));
        Assert.False(r.Held(Row(id, unconfirmed: true)));   // (the job runs) the start time matches, but nothing says it was this row's process that was put there
        Assert.False(r.Held(Row(id, 1, unconfirmed: true)));
        Assert.True(r.Held(Row(id, 60, unconfirmed: true) with { PutInJob = id }));   // the row says so itself
        Assert.False(r.Held(Row(id, 60, unconfirmed: true) with { PutInJob = Shift(id, 1) }));
        Assert.False(r.Held(Row(id) with { PutInJob = Shift(id, 1) }));
    }

    // Whoever has the PID now is frozen by us: held, whatever is known of the row's start time. But an operation does not reach that job from an unconfirmed row.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_row_whose_PID_a_frozen_job_lists_is_held_until_the_job_runs_again(bool unconfirmed)
    {
        using var r = new Rig();
        var (_, id) = r.Born();
        r.Ring(id);
        var row = Row(id, 60, unconfirmed);
        Assert.True(r.Held(row));
        Assert.Equal("not in a job", Assert.Single(r.Responder.Unfreeze(new[] { row })).Note);
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        Assert.False(r.Held(row));
    }

    // The row's own process was put in a job and that member is gone: a neighbour under the PID is not taken for it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_row_whose_own_member_is_gone_does_not_reach_a_neighbour(bool terminate)
    {
        using var r = new Rig();
        var (p, id) = r.Born();
        r.Ring(id);
        var row = Row(id, 1) with { PutInJob = Shift(id, 1) };   // put in as another pair, which is no member (any more)
        Assert.Equal("not in a job", Assert.Single(terminate ? r.Responder.Terminate(new[] { row }) : r.Responder.Unfreeze(new[] { row })).Note);
        Assert.False(p.HasExited);
        Assert.True(r.Jobs[0].IsFrozenPerOs());
    }

    // One that is in the job without having been put there by the responder (as a child born inside it is).
    [Fact]
    public void One_that_a_frozen_job_only_lists_is_held_until_the_job_runs_again()
    {
        using var r = new Rig();
        var (_, id) = r.Born();
        var (_, child) = r.Born();
        r.Ring(id);
        Assert.False(r.Held(Row(child)));
        Assert.Equal(AttachResult.Attached, r.Jobs[0].Attach(child));
        Assert.True(r.Held(Row(child)));
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        Assert.False(r.Held(Row(child)));
    }

    public enum List { Unreadable, Has, HasNot }

    [Theory]
    [InlineData(List.Has, true, true)]
    [InlineData(List.Has, null, true)]
    [InlineData(List.Has, false, false)]
    [InlineData(List.HasNot, true, false)]
    [InlineData(List.HasNot, null, false)]
    [InlineData(List.HasNot, false, false)]
    [InlineData(List.Unreadable, true, true)]
    [InlineData(List.Unreadable, null, true)]
    [InlineData(List.Unreadable, false, false)]
    public void A_job_that_is_not_known_to_run_holds_what_it_lists_and_everything_when_it_cannot_be_listed(List list, bool? frozen, bool held)
    {
        using var r = new Rig();
        var (_, id) = r.Born();
        var (_, other) = r.Born();
        r.Ring(id);
        r.Responder.ReadJob = _ => (list == List.Unreadable ? null : list == List.Has ? new[] { other.Pid } : Array.Empty<int>(), frozen);
        Assert.Equal(held, r.Held(Row(other)));
    }

    // ---- the same process in two jobs ----

    /// <summary>A job holds the process, is let go, the process rings again (a second job, inside the first), and the first is frozen again.</summary>
    private static (Rig R, ProcessIdentity Id) TwoJobs()
    {
        var r = new Rig();
        var (_, id) = r.Born();
        r.Ring(id);
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        Assert.True(Assert.Single(r.Ring(id).Parties).Frozen);
        Assert.Equal(2, r.Jobs.Count);
        Assert.Contains(id.Pid, r.Jobs[0].ProcessIds()!);
        Assert.Contains(id.Pid, r.Jobs[1].ProcessIds()!);
        r.Jobs[0].RequestFreeze();
        Assert.True(r.Jobs[0].IsFrozenPerOs());
        return (r, id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Unfreezing_one_of_two_jobs_is_not_done_while_the_other_still_holds(long shiftMs)
    {
        var (r, id) = TwoJobs();
        using var _ = r;
        var ids = new[] { Shift(id, shiftMs) };
        var result = Assert.Single(r.Responder.Unfreeze(ids));
        Assert.False(result.Done);
        Assert.Equal("another job that holds it is still frozen or cannot be read", result.Note);
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        r.Jobs[1].RequestFreeze();   // the OS refuses to let go a job that already runs (see the test below), so the second is frozen again
        var after = Assert.Single(r.Responder.Unfreeze(ids));
        Assert.True(after.Done, after.Note);
    }

    // Both jobs are let go by one operation (a row in each): the first is still frozen when the second is asked, and what counts is how they are after all of it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unfreezing_both_jobs_in_one_operation_is_done_for_both(bool newestFirst)
    {
        using var r = new Rig();
        var (_, a) = r.Born(); var (_, b) = r.Born();
        r.Ring(a, b);
        Assert.Equal(UnfreezeOutcome.Unfrozen, Assert.Single(r.Jobs).Unfreeze());
        const string otherDecoy = @"C:\guard\1000c001\a.dat";   // b did not touch this one
        var now = DateTimeOffset.UtcNow;
        r.Book.Add(new FileOpen(a.Pid, a.StartFileTime, otherDecoy, now, FileOpKind.Delete));
        var again = Assert.Single(r.Responder.Respond(otherDecoy, now, null, TimeSpan.Zero).Parties);   // a moves to a second job; b stays a member of the first, which lists a too
        Assert.True(again.Frozen, again.Note);
        Assert.Equal(2, r.Jobs.Count);
        r.Jobs[0].RequestFreeze();
        Assert.True(r.Jobs[0].IsFrozenPerOs());
        var results = r.Responder.Unfreeze(newestFirst ? new[] { a, b } : new[] { b, a });
        Assert.All(results, x => Assert.True(x.Done, x.Note));
        Assert.All(r.Jobs, j => Assert.False(j.IsFrozenPerOs()));
    }

    // A handle that may not be waited on: the question "has it ended" fails, which is no answer (not "gone").
    [Fact]
    public void A_wait_that_fails_is_not_read_as_ended()
    {
        const uint queryLimitedOnly = 0x1000;
        IntPtr h = FreezeNative.OpenProcess(queryLimitedOnly, false, Environment.ProcessId);
        Assert.NotEqual(IntPtr.Zero, h);
        try { Assert.Equal(IdentityCheck.Unknown, ProcessProbe.ReadFromHandle(h, Environment.ProcessId).Item1); }
        finally { FreezeNative.CloseHandle(h); }
    }

    // Present behaviour of the OS and of FreezeJob (not changed here), kept as a fact other stages lean on.
    [Fact]
    public void Letting_go_a_job_that_already_runs_is_reported_as_failed()
    {
        using var r = new Rig();
        var (_, id) = r.Born();
        r.Ring(id);
        Assert.Equal(UnfreezeOutcome.Unfrozen, r.Jobs[0].Unfreeze());
        Assert.Equal(UnfreezeOutcome.Failed, r.Jobs[0].Unfreeze());
    }

    [Theory]
    [InlineData(List.Unreadable, null, false)]
    [InlineData(List.Unreadable, true, false)]
    [InlineData(List.HasNot, true, true)]
    [InlineData(List.Has, false, true)]
    public void The_other_job_that_cannot_be_read_keeps_the_unfreeze_from_being_done(List list, bool? frozen, bool done)
    {
        var (r, id) = TwoJobs();
        using var _ = r;
        r.Responder.ReadJob = j => ReferenceEquals(j, r.Jobs[0]) ? (list == List.Unreadable ? null : list == List.Has ? new[] { id.Pid } : Array.Empty<int>(), frozen) : (new[] { id.Pid }, (bool?)false);
        Assert.Equal(done, Assert.Single(r.Responder.Unfreeze(new[] { id })).Done);
    }
}
