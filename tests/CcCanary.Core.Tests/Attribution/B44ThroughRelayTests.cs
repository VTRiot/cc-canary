using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B44 fix 1: the walk below the culprit and the origin goes THROUGH a child that is not a descendant itself (ended in the record, or alive in the record but gone / another process in the OS):
// it is not listed and not frozen, but the live children below it are still found (design 176: the descendants are all the live ones under the origin, relay shells and sub-agents included).
// State of a relay (record-ended / record-alive-OS-gone / PID reused) x exclusion verdict x root kind (culprit "主" / origin / ended culprit that is itself an agent) is covered below; processes are light ones the test starts.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class B44ThroughRelayTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b44f1-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());
    private static FreezeExclusionPolicy RealRootPolicy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\Windows", Array.Empty<string>());

    private static (Process P, ProcessIdentity Id) Born(SleepyChildren kids, ProcessIdentity? after = null)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(30);
            var p = kids.Start();
            var id = kids.IdentityOf(p);
            if (after is null || id.StartFileTime > after.Value.StartFileTime) return (p, id);
        }
        throw new InvalidOperationException("could not start a process later than the other (test setup)");
    }

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, int parentPid, bool agent = false, string? image = null) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", image ?? TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static void Delete(AttributionBook book, ProcessIdentity id, DateTimeOffset at) => book.Add(new FileOpen(id.Pid, id.StartFileTime, Decoy, at, FileOpKind.Delete));
    private static void EndInRecord(AttributionBook book, ProcessIdentity id) => book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow));
    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, FreezeExclusionPolicy? policy = null, Action<StopResponder>? setup = null)
    {
        using var responder = new StopResponder(book, policy ?? Policy(), TestRegistry, killOnClose: true);
        setup?.Invoke(responder);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, false);
    }

    private static StoppedParty Party(StopOutcome o, ProcessIdentity id) => Assert.Single(o.Parties, p => p.Pid == id.Pid);
    private static void AssertDescendantFrozen(StopOutcome o, ProcessIdentity id) { var p = Party(o, id); Assert.Equal(StopResponder.DescendantRole, p.Role); Assert.True(p.Frozen, p.Note); }

    // F1 (U9): culprit ended, origin ended (record), relay ended (record), live registered agent below it with a child of its own. No acknowledgement.
    [Fact]
    public void F1_ended_origin_then_ended_relay_then_live_registered_agent_and_its_child_are_frozen()
    {
        using var kids = new SleepyChildren();
        var (o1, io) = Born(kids); var (rl, ir) = Born(kids, io); var (ag, ia) = Born(kids, ir); var (ac, iac) = Born(kids, ia); var (cu, ic) = Born(kids, io); var (by, ib) = Born(kids, ic);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, o1, io, 1, agent: true); Record(book, rl, ir, io.Pid); Record(book, ag, ia, ir.Pid, agent: true); Record(book, ac, iac, ia.Pid); Record(book, cu, ic, io.Pid); Record(book, by, ib, 1, agent: true);
        Delete(book, ic, now);
        KillAndWait(cu); KillAndWait(o1); KillAndWait(rl);
        EndInRecord(book, io); EndInRecord(book, ir);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        AssertDescendantFrozen(o, ia); AssertDescendantFrozen(o, iac);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);   // the relay is neither listed nor frozen
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);   // the unrelated registered agent is still not a target
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // F2 (U7): the culprit is itself a registered agent and ended; below it an ended relay; below that a live child.
    [Fact]
    public void F2_ended_culprit_that_is_an_agent_then_ended_relay_then_live_child_is_frozen()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1, agent: true); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);
        KillAndWait(cu); KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // F3a (U8): origin running, culprit ended, a relay (ended in the record) under the origin, a live child under it.
    [Fact]
    public void F3_running_origin_then_ended_relay_then_live_child_is_frozen()
    {
        using var kids = new SleepyChildren();
        var (o1, io) = Born(kids); var (rl, ir) = Born(kids, io); var (ch, ik) = Born(kids, ir); var (cu, ic) = Born(kids, io);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, o1, io, 1, agent: true); Record(book, rl, ir, io.Pid); Record(book, ch, ik, ir.Pid); Record(book, cu, ic, io.Pid);
        Delete(book, ic, now);
        KillAndWait(cu); KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now);

        Assert.True(Party(o, io).Frozen);
        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
    }

    // F3b (U1): the culprit runs, no origin; an ended relay under it; a live child under that.
    [Fact]
    public void F3_running_culprit_then_ended_relay_then_live_child_is_frozen()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);
        KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now);

        Assert.True(Party(o, ic).Frozen);
        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
    }

    // Two relays in a row (ended, ended) and a sibling branch: everything live below is found, nothing else.
    [Fact]
    public void A_chain_of_two_ended_relays_is_walked_through_and_an_unlinked_process_is_not_taken()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (r1, i1) = Born(kids, ic); var (r2, i2) = Born(kids, i1); var (ch, ik) = Born(kids, i2); var (un, iu) = Born(kids, ic);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, r1, i1, ic.Pid); Record(book, r2, i2, i1.Pid); Record(book, ch, ik, i2.Pid); Record(book, un, iu, 1);
        Delete(book, ic, now);
        KillAndWait(r1); KillAndWait(r2); EndInRecord(book, i1); EndInRecord(book, i2);

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
        Assert.Equal(2, o.Parties.Count);
    }

    // F4: a relay that the exclusion policy forbids (here: a system part by name and place) is not walked through: what is below it is not taken. Its sibling branch still is.
    // The relay is ended in the record; "forbidden" is judged from its record (name and path). B49-7: the OS is asked whether it still runs (it does not: it was killed), so it is judged as a relay: the policy forbids it, and nothing below it is walked (its sibling rl2 is walked through).
    [Fact]
    public void F4_a_protected_ended_relay_is_not_walked_through()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (below, ib) = Born(kids, ir); var (rl2, ir2) = Born(kids, ic); var (ok, iok) = Born(kids, ir2);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        Record(book, rl, ir, ic.Pid, image: @"C:\Windows\System32\csrss.exe");
        Record(book, below, ib, ir.Pid); Record(book, rl2, ir2, ic.Pid); Record(book, ok, iok, ir2.Pid);
        Delete(book, ic, now);
        KillAndWait(rl); KillAndWait(rl2); EndInRecord(book, ir); EndInRecord(book, ir2);

        var o = Ring(book, now, RealRootPolicy());

        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        AssertDescendantFrozen(o, iok);
    }

    // F4b: the explorer (by name and place) as an ended relay: nothing below it.
    [Fact]
    public void F4_an_ended_explorer_relay_has_nothing_taken_below_it()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (below, ib) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid, image: @"C:\Windows\explorer.exe"); Record(book, below, ib, ir.Pid);
        Delete(book, ic, now);
        KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now, RealRootPolicy());

        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
    }

    // F5: a relay that the record says is alive but the OS no longer has: walked through (its grandchild is live in both).
    [Fact]
    public void F5_a_relay_alive_in_the_record_but_gone_in_the_OS_is_walked_through_and_not_listed()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);
        KillAndWait(rl);   // no end in the record

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
    }

    // F5b: a relay whose PID the OS now gives to another process (the record's start time differs): walked through, not listed (the other process is not touched).
    [Fact]
    public void F5_a_relay_whose_PID_is_now_another_process_is_walked_through_and_that_process_is_left_alone()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); Thread.Sleep(300); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        var recorded = new ProcessIdentity(ir.Pid, ic.StartFileTime + 10_000);   // alive in the record, born 1 ms after the culprit; the process the OS has under this PID began 300 ms or more later: another process
        Record(book, rl, recorded, ic.Pid);
        Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
    }

    // F5c: a relay the record says ended but the OS still has under the same PID and start time (the end event was early or wrong).
    // B49-7 (design 「凍結の相手」, the reading of ⑦): it IS a live descendant (as an origin named by the record is) and is frozen, and its child below it is found too. Before B49-7 it was walked through and not listed.
    [Fact]
    public void F5_a_relay_ended_in_the_record_but_still_running_in_the_OS_is_frozen_as_a_descendant_and_so_is_its_child()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);
        EndInRecord(book, ir);   // the OS still has it

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ir);
        AssertDescendantFrozen(o, ik);
    }

    // F6c: the number of relays walked through is bounded like the live descendants: with a limit of 1, the live child below the second relay in a row is not reached and is counted.
    [Fact]
    public void F6_the_number_of_relays_walked_through_is_bounded_by_the_limit()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (r1, i1) = Born(kids, ic); var (r2, i2) = Born(kids, i1); var (ch, ik) = Born(kids, i2);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, r1, i1, ic.Pid); Record(book, r2, i2, i1.Pid); Record(book, ch, ik, i2.Pid);
        Delete(book, ic, now);
        KillAndWait(r1); KillAndWait(r2); EndInRecord(book, i1); EndInRecord(book, i2);

        var o = Ring(book, now, setup: r => { r.MaxDescendants = 1; r.MaxLiveRelays = 1; });

        Assert.DoesNotContain(o.Parties, p => p.Pid == ik.Pid);
        // B36 diagnosis (2026-12-16): when this fails, say what the answer was and what the table holds below the culprit
        Assert.True(o.DescendantsNotReached >= 1, "kind " + o.Kind + " reason " + o.Reason + " notReached " + o.DescendantsNotReached + " parties " + string.Join(";", o.Parties.Select(p => p.Pid + ":" + p.Role + ":" + p.Note))
            + " | children of the culprit " + (book.Processes.Children().TryGetValue(ic, out var kids0) ? kids0.Count : -1) + " | child " + ik.Pid + "@" + ik.StartFileTime + " culprit " + ic.Pid + "@" + ic.StartFileTime);
    }

    // F6a: the limit counts what is found below a relay too.
    [Fact]
    public void F6_the_limit_of_descendants_holds_for_the_ones_found_below_an_ended_relay()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic);
        var ch = new List<(Process P, ProcessIdentity Id)>(); for (int i = 0; i < 3; i++) ch.Add(Born(kids, ir));
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); foreach (var (p, id) in ch) Record(book, p, id, ir.Pid);
        Delete(book, ic, now);
        KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now, setup: r => r.MaxDescendants = 1);

        Assert.Equal(1, o.Parties.Count(p => p.Role == StopResponder.DescendantRole && p.Frozen));
        Assert.Equal(2, o.DescendantsNotReached);
    }

    // F6b: the chain of relays is bounded (ProcessTable.MaxChainDepth): a live child below a longer chain is not reached and is counted as left out.
    [Fact]
    public void F6_a_chain_of_ended_relays_longer_than_the_depth_limit_is_not_followed_to_its_end_and_that_is_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        long t0 = ic.StartFileTime; int parent = ic.Pid; int pid = 900_000;
        for (int i = 1; i <= ProcessTable.MaxChainDepth + 2; i++)
        {
            var id = new ProcessIdentity(pid + i, t0 + i * 10_000L);   // 1 ms apart: all of them began before the live child below (started 30 ms or more later)
            book.Add(new ProcessBirth(id, parent, "cmd.exe", TestProcessImage.PathOf(cu), "cmd /c ping"));
            // B36 (2026-12-16): the end is put after every start of the chain (and of the live child below it). With "now" a fast run ended a relay more than 50 ms before its
            // next one began (their starts are t0 + i ms), so the table took the parent link as stale (ProcessTable.ParentOf) and the chain broke before the depth limit: a flaky failure of this test
            book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow.AddMinutes(5)));
            parent = id.Pid;
        }
        var (ch, ik) = Born(kids, new ProcessIdentity(parent, t0 + (ProcessTable.MaxChainDepth + 2) * 10_000L));
        Record(book, ch, ik, parent);
        Delete(book, ic, now);

        var o = Ring(book, now);

        Assert.DoesNotContain(o.Parties, p => p.Pid == ik.Pid);
        // B36 diagnosis (2026-12-16): when this fails, say what the answer was and what the table holds below the culprit
        Assert.True(o.DescendantsNotReached >= 1, "kind " + o.Kind + " reason " + o.Reason + " notReached " + o.DescendantsNotReached + " parties " + string.Join(";", o.Parties.Select(p => p.Pid + ":" + p.Role + ":" + p.Note))
            + " | children of the culprit " + (book.Processes.Children().TryGetValue(ic, out var kids0) ? kids0.Count : -1) + " | child " + ik.Pid + "@" + ik.StartFileTime + " culprit " + ic.Pid + "@" + ic.StartFileTime);
    }

    // ---- B44 fix 2 ----
    private static readonly long Tick = 10_000L;   // 1 ms
    private static readonly string CmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    // A record of a process that ended and has no OS counterpart (nothing is started): its start is just after the culprit's, 1 ms apart, so it comes before every process the test starts for real.
    private static ProcessIdentity EndedLeaf(AttributionBook book, ProcessIdentity parent, int n, string? image = null)
    {
        var id = new ProcessIdentity(910_000 + n, parent.StartFileTime + n * Tick);
        book.Add(new ProcessBirth(id, parent.Pid, "cmd.exe", image ?? CmdPath, "cmd /c ping"));
        book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow));
        return id;
    }

    // G1 (U7 shape): ended leaves (no child) at least as many as the limit come first; they are not relays and use none of the relay budget:
    // the ended relay after them is walked through and the live registered agent below it is a descendant, nothing is counted as left out.
    [Fact]
    public void G1_ended_leaves_do_not_use_up_the_relay_limit()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var (rl, ir) = Born(kids, ic); var (ag, ia) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1, agent: true); Record(book, rl, ir, ic.Pid); Record(book, ag, ia, ir.Pid, agent: true);
        for (int i = 1; i <= 3; i++) EndedLeaf(book, ic, i);   // 3 leaves >= the limit of 2
        Delete(book, ic, now);
        KillAndWait(rl); EndInRecord(book, ir);
        KillAndWait(cu);   // B44: the culprit (itself a registered agent) has ended: row U7, as the fix order says

        var o = Ring(book, now, setup: r => r.MaxDescendants = 2);

        AssertDescendantFrozen(o, ia);
        Assert.Equal(0, o.DescendantsNotReached);
        Assert.False(Assert.Single(o.Parties, p => p.Pid == ic.Pid).Frozen);   // the ended culprit is listed, not frozen
        Assert.Equal(AckReason.None, o.AckReasons);                           // its origin (itself) is known: no acknowledgement (design 168, the review of the plan)
    }

    // G2: past the relay limit only a relay that HAS children below it is counted as left out; an ended leaf after it adds nothing.
    [Fact]
    public void G2_only_a_relay_with_children_left_out_by_the_limit_is_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var (r1, i1) = Born(kids, ic); var (c1, k1) = Born(kids, i1);
        var (r2, i2) = Born(kids, i1); var (c2, k2) = Born(kids, i2);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, r1, i1, ic.Pid); Record(book, c1, k1, i1.Pid); Record(book, r2, i2, ic.Pid); Record(book, c2, k2, i2.Pid);
        // a leaf that began after both relays: it is looked at after the limit is reached
        var late = new ProcessIdentity(910_100, k2.StartFileTime + 5 * Tick);
        book.Add(new ProcessBirth(late, ic.Pid, "cmd.exe", CmdPath, "cmd /c ping")); book.End(new ProcessDeath(late.Pid, late.StartFileTime, DateTimeOffset.UtcNow));
        Delete(book, ic, now);
        KillAndWait(r1); KillAndWait(r2); EndInRecord(book, i1); EndInRecord(book, i2);

        var o = Ring(book, now, setup: r => { r.MaxDescendants = 1; r.MaxLiveRelays = 1; });

        AssertDescendantFrozen(o, k1);
        Assert.DoesNotContain(o.Parties, p => p.Pid == k2.Pid);
        Assert.Equal(1, o.DescendantsNotReached);   // r2 (it has a child) only; the leaf after the limit adds nothing
    }

    // G3a: alive in the record, the OS cannot be read for it (Unknown): it is not listed. B66 (2026-12-26): what is below it is taken, as below one that is gone (before, its branch was stopped without a word,
    // and what still ran there went on deleting).
    [Fact]
    public void G3_a_child_alive_in_the_record_that_the_OS_cannot_be_read_for_is_not_listed_but_walked_through()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);

        var o = Ring(book, now, setup: r => r.OsRead = pid => pid == ir.Pid ? (IdentityCheck.Unknown, default) : ProcessProbe.Read(pid));

        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
        AssertDescendantFrozen(o, ik);
        Assert.Equal(1, o.DescendantsNotReached);   // B66 T2: it is left running, so it is counted and said
        Assert.True(o.AckReasons.HasFlag(AckReason.LeftUnstopped));
        Assert.Equal(new[] { ir.Pid }, o.NotReached!.Select(x => x.Pid));
    }

    // G3b: the OS says Gone for a child the record says is alive: walked through (the live child below is taken). G3c: the OS says another start time (a reused PID): walked through too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void G3_gone_or_another_process_in_the_OS_is_walked_through(bool anotherProcess)
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (rl, ir) = Born(kids, ic); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, rl, ir, ic.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, ic, now);

        var o = Ring(book, now, setup: r => r.OsRead = pid => pid != ir.Pid ? ProcessProbe.Read(pid)
            : anotherProcess ? (IdentityCheck.Same, new ProcessIdentity(pid, ir.StartFileTime + 60 * TimeSpan.TicksPerSecond)) : (IdentityCheck.Gone, default));

        AssertDescendantFrozen(o, ik);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
    }

    // The old limit of "several candidates take no descendants" is unchanged: no walk (neither live nor through) for them.
    [Fact]
    public void Several_candidates_still_take_no_descendants_even_below_a_relay()
    {
        using var kids = new SleepyChildren();
        var (m1, i1) = Born(kids); var (m2, i2) = Born(kids, i1); var (rl, ir) = Born(kids, i1); var (ch, ik) = Born(kids, ir);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m1, i1, 1); Record(book, m2, i2, 1); Record(book, rl, ir, i1.Pid); Record(book, ch, ik, ir.Pid);
        Delete(book, i1, now); Delete(book, i2, now);
        KillAndWait(rl); EndInRecord(book, ir);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ik.Pid);
    }
}

public class ProcessTableChildrenTests
{
    private const long Sec = TimeSpan.TicksPerSecond;
    private static readonly long T0 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
    private static ProcessIdentity Id(int pid, long sec) => new(pid, T0 + sec * Sec);
    private static void Born(ProcessTable t, ProcessIdentity id, int parentPid) => t.Add(new ProcessBirth(id, parentPid, "x.exe", null, null));

    [Fact]
    public void Children_lists_ended_ones_too_and_keeps_the_rules_of_a_parent()
    {
        var t = new ProcessTable();
        var m = Id(10, 5); var c1 = Id(11, 6); var c2 = Id(12, 7); var older = Id(13, 1);
        Born(t, m, 1); Born(t, c1, 10); Born(t, c2, 10); Born(t, older, 10);
        t.End(new ProcessDeath(12, c2.StartFileTime, DateTimeOffset.FromFileTime(T0 + 8 * Sec)));
        Assert.Equal(new[] { 11, 12 }, t.Children()[m].Select(r => r.Pid));
        Assert.Equal(new[] { 11 }, t.LiveChildren()[m].Select(r => r.Pid));   // unchanged
    }
}
