using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B44: who is frozen, written from the design table (docs/design/261122_アーキテクチャ設計案.md rows 166-172 and D5, line 87), not from the code.
//  - culprit decided and ended: the origin agent (if the record names one) and its live descendants; every live registered agent only when the record names no origin (168)
//  - several candidates in a stretch the history lost events in (D5, 87): all the candidates AND the live registered agents; the detection needs the acknowledgement (MainUnknown)
//  - touches that were not looked at (172): the live registered agents are added to every row
// The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line. No process of the machine is ever a target.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class B44FreezeTargetsTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b44-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, bool unseen = false)
    {
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, unseen);
    }

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    // ---- T1 (A2, row U9): culprit and origin ended, a live child of the origin, an unrelated registered agent ----
    [Fact]
    public void T1_culprit_and_origin_ended_freezes_the_origins_live_child_and_not_the_unrelated_registered_agent()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var child = kids.Start(); var bystander = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ik = kids.IdentityOf(child); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, child, ik, false, io.Pid); Record(book, bystander, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit); KillAndWait(origin);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        var kid = Assert.Single(o.Parties, p => p.Pid == ik.Pid);
        Assert.Equal(StopResponder.DescendantRole, kid.Role);
        Assert.True(kid.Frozen, kid.Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        Assert.False(Assert.Single(o.Parties, p => p.Pid == ic.Pid).Frozen);
        Assert.False(Assert.Single(o.Parties, p => p.Pid == io.Pid).Frozen);
        Assert.Equal(3, o.Parties.Count);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T2 (A2, row U9): the live child is itself a registered agent, with a child of its own ----
    [Fact]
    public void T2_the_live_child_that_is_a_registered_agent_is_a_descendant_and_its_own_child_is_frozen_too()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var child = kids.Start(); var grand = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ik = kids.IdentityOf(child); var ig = kids.IdentityOf(grand); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, child, ik, true, io.Pid); Record(book, grand, ig, false, ik.Pid); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit); KillAndWait(origin);

        var o = Ring(book, now);

        var kid = Assert.Single(o.Parties, p => p.Pid == ik.Pid);
        Assert.Equal(StopResponder.DescendantRole, kid.Role);
        Assert.True(kid.Frozen, kid.Note);
        var g = Assert.Single(o.Parties, p => p.Pid == ig.Pid);
        Assert.Equal(StopResponder.DescendantRole, g.Role);
        Assert.True(g.Frozen, g.Note);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T3 (A2, row U7): the ended culprit is itself a registered agent with nothing above it; a live child; an unrelated registered agent ----
    [Fact]
    public void T3_ended_culprit_that_is_itself_a_registered_agent_freezes_its_live_child_and_not_the_unrelated_registered_agent()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start(); var child = kids.Start(); var bystander = kids.Start();   // the parent starts first (a child counts only under a parent that was already running)
        var ik = kids.IdentityOf(child); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, true); Record(book, child, ik, false, ic.Pid); Record(book, bystander, ib, true);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, now);

        var kid = Assert.Single(o.Parties, p => p.Pid == ik.Pid);
        Assert.Equal(StopResponder.DescendantRole, kid.Role);
        Assert.True(kid.Frozen, kid.Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T4 (A2/A5, row U9 with no live descendant): nobody is left to freeze; no acknowledgement; the list is the two ended ones ----
    [Fact]
    public void T4_culprit_and_origin_ended_with_no_live_descendant_lists_those_two_only_and_needs_no_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var bystander = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, bystander, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit); KillAndWait(origin);

        var o = Ring(book, now);

        Assert.Equal(new[] { ic.Pid, io.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(o.Parties, p => Assert.False(p.Frozen));
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T5 (A2, row U8 kept): the culprit ended, its origin runs: the origin and its live descendants, not the unrelated registered agent ----
    [Fact]
    public void T5_ended_culprit_with_a_running_origin_freezes_the_origin_and_not_the_unrelated_registered_agent()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var bystander = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, bystander, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, now);

        Assert.True(Assert.Single(o.Parties, p => p.Pid == io.Pid).Frozen);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T6 (A3, row U6): no origin in the record (a registered agent sits under a non-agent ancestor, which is not an origin): every live registered agent, with the acknowledgement ----
    [Fact]
    public void T6_ended_culprit_with_no_origin_in_the_record_freezes_every_live_registered_agent_with_the_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var ancestor = kids.Start(); var a1 = kids.Start(); var a2 = kids.Start(); var culprit = kids.Start();
        var ia = kids.IdentityOf(ancestor); var i1 = kids.IdentityOf(a1); var i2 = kids.IdentityOf(a2); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, ancestor, ia, false); Record(book, a1, i1, true); Record(book, a2, i2, true, ia.Pid); Record(book, culprit, ic, false, ia.Pid);   // the ancestor is not a registered agent
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, now);

        var agents = o.Parties.Where(p => p.Role == StopResponder.RegisteredAgentRole).ToList();
        Assert.Equal(new[] { i1.Pid, i2.Pid }.OrderBy(x => x), agents.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(agents, p => Assert.True(p.Frozen, p.Note));
        Assert.Equal(AckReason.MainEndedNoOrigin, o.AckReasons);
    }

    // ---- T7 (A4, rows E6/M3) and T8 (the other side of the boundary): several candidates x a hole in the history ----
    private static AttributionBook TwoCandidates(SleepyChildren kids, DateTimeOffset now, out ProcessIdentity c1, out ProcessIdentity c2, out ProcessIdentity bystanderId)
    {
        var book = new AttributionBook();
        var p1 = kids.Start(); var p2 = kids.Start(); var pb = kids.Start();
        c1 = kids.IdentityOf(p1); c2 = kids.IdentityOf(p2); bystanderId = kids.IdentityOf(pb);
        Record(book, pb, bystanderId, true);
        Record(book, p1, c1, false); Record(book, p2, c2, false);
        book.Add(new FileOpen(c1.Pid, c1.StartFileTime, Decoy, now, FileOpKind.Delete));
        book.Add(new FileOpen(c2.Pid, c2.StartFileTime, Decoy, now, FileOpKind.Delete));
        return book;
    }

    [Theory]
    [InlineData(false)]   // no unseen touches
    [InlineData(true)]    // unseen touches as well
    public void T7_several_candidates_in_a_hole_of_the_history_freeze_the_candidates_and_every_live_registered_agent_with_the_acknowledgement(bool unseen)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = TwoCandidates(kids, now, out var c1, out var c2, out var ib);
        book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));

        var o = Ring(book, now, unseen);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.True(Assert.Single(o.Parties, p => p.Pid == c1.Pid).Frozen);
        Assert.True(Assert.Single(o.Parties, p => p.Pid == c2.Pid).Frozen);
        var agent = Assert.Single(o.Parties, p => p.Pid == ib.Pid);
        Assert.Equal(StopResponder.RegisteredAgentRole, agent.Role);
        Assert.True(agent.Frozen, agent.Note);
        Assert.Equal(AckReason.MainUnknown | (unseen ? AckReason.UnseenTouches : AckReason.None), o.AckReasons);
    }

    [Theory]
    [InlineData("noloss")]
    [InlineData("farloss")]   // a hole long before the window
    public void T8_several_candidates_with_no_hole_in_the_window_freeze_the_candidates_only(string how)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = TwoCandidates(kids, now, out var c1, out var c2, out var ib);
        if (how == "farloss") book.AddLoss(new LostInterval(now.AddSeconds(-60), now.AddSeconds(-30)));

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.Equal(new[] { c1.Pid, c2.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // ---- T9 (A4 overlap): a candidate that is itself a registered agent, a candidate under a registered agent: nobody is listed twice, and the roles stay the first ones ----
    [Fact]
    public void T9_several_candidates_in_a_hole_where_candidates_and_origins_are_registered_agents_list_each_process_once_with_its_first_role()
    {
        using var kids = new SleepyChildren();
        var cand1 = kids.Start(); var origin = kids.Start(); var cand2 = kids.Start(); var bystander = kids.Start();
        var i1 = kids.IdentityOf(cand1); var io = kids.IdentityOf(origin); var i2 = kids.IdentityOf(cand2); var ib = kids.IdentityOf(bystander);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cand1, i1, true); Record(book, origin, io, true); Record(book, cand2, i2, false, io.Pid); Record(book, bystander, ib, true);
        book.Add(new FileOpen(i1.Pid, i1.StartFileTime, Decoy, now, FileOpKind.Delete));
        book.Add(new FileOpen(i2.Pid, i2.StartFileTime, Decoy, now, FileOpKind.Delete));
        book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.Equal(4, o.Parties.Count);
        Assert.Equal(4, o.Parties.Select(p => p.Pid).Distinct().Count());
        Assert.Equal("候補", Assert.Single(o.Parties, p => p.Pid == i1.Pid).Role);   // a candidate that is a registered agent keeps the candidate's role
        Assert.Equal("候補", Assert.Single(o.Parties, p => p.Pid == i2.Pid).Role);
        Assert.Equal("元のエージェント", Assert.Single(o.Parties, p => p.Pid == io.Pid).Role);   // an origin that is a registered agent keeps the origin's role
        Assert.Equal(StopResponder.RegisteredAgentRole, Assert.Single(o.Parties, p => p.Pid == ib.Pid).Role);
    }

    // ---- T10 (A6): the table of rows x touches not looked at. Written from the design: a registered agent is added to the row when (unseen touches) or (U6: decided culprit ended with no origin; M3: several in a hole). ----
    // row -> (is the unrelated registered agent in the list when nothing is unseen, the acknowledgement when nothing is unseen)
    private static readonly Dictionary<string, (bool Bystander, AckReason Ack)> Table = new()
    {
        ["U1"] = (false, AckReason.None),                    // culprit running, no origin
        ["U4"] = (false, AckReason.None),                    // culprit running, origin ended
        ["U6"] = (true, AckReason.MainEndedNoOrigin),        // culprit ended, no origin in the record
        ["U7"] = (false, AckReason.None),                    // culprit ended, itself a registered agent
        ["U9"] = (false, AckReason.None),                    // culprit ended, origin ended
        ["M1"] = (false, AckReason.None),                    // several, no hole
        ["M3"] = (true, AckReason.MainUnknown),              // several, a hole
    };

    public static IEnumerable<object[]> RowsAndUnseen() { foreach (var row in Table.Keys) foreach (bool unseen in new[] { false, true }) yield return new object[] { row, unseen }; }

    [Theory]
    [MemberData(nameof(RowsAndUnseen))]
    public void T10_the_registered_agents_are_added_by_unseen_touches_in_every_row_and_by_the_rows_of_the_design_only(string row, bool unseen)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var bystander = kids.Start(); var ib = kids.IdentityOf(bystander);
        Record(book, bystander, ib, true);
        var toKill = new List<Process>();
        if (row.StartsWith("M"))
        {
            for (int i = 0; i < 2; i++)
            {
                var c = kids.Start(); var ic = kids.IdentityOf(c);
                Record(book, c, ic, false);
                book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
            }
            if (row == "M3") book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));
        }
        else
        {
            var origin = kids.Start(); var culprit = kids.Start();
            var io = kids.IdentityOf(origin); var ic = kids.IdentityOf(culprit);
            bool culpritIsAgent = row == "U7";
            bool hasOrigin = row is "U4" or "U9";
            if (hasOrigin) Record(book, origin, io, true);
            Record(book, culprit, ic, culpritIsAgent, hasOrigin ? io.Pid : 1);
            book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
            if (row is "U6" or "U7" or "U9") KillAndWait(culprit);
            if (row is "U4" or "U9") KillAndWait(origin);
        }

        var o = Ring(book, now, unseen);

        var (inList, ack) = Table[row];
        Assert.True((inList || unseen) == o.Parties.Any(p => p.Pid == ib.Pid), "B36 diagnosis: kind " + o.Kind + " reason " + o.Reason + " ack " + o.AckReasons + " parties " + string.Join(";", o.Parties.Select(p => p.Pid + ":" + p.Name + ":" + p.Role + ":" + p.Frozen + ":" + p.Note)));   // B36 (2026-12-16): the name too (the registry matches the record's name)
        Assert.Equal(ack | (unseen ? AckReason.UnseenTouches : AckReason.None), o.AckReasons);
    }

    // ---- T11: the order in the list: the candidates first, then the origin, then the registered agents (a candidate is frozen before the rest) ----
    [Fact]
    public void T11_the_candidates_come_first_then_the_origin_then_the_registered_agents()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var cand1 = kids.Start(); var cand2 = kids.Start(); var bystander = kids.Start();
        var io = kids.IdentityOf(origin); var i1 = kids.IdentityOf(cand1); var i2 = kids.IdentityOf(cand2); var ib = kids.IdentityOf(bystander);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, bystander, ib, true); Record(book, origin, io, true); Record(book, cand1, i1, false, io.Pid); Record(book, cand2, i2, false);
        book.Add(new FileOpen(i1.Pid, i1.StartFileTime, Decoy, now, FileOpKind.Delete));
        book.Add(new FileOpen(i2.Pid, i2.StartFileTime, Decoy, now, FileOpKind.Delete));
        book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));

        var o = Ring(book, now);

        var pids = o.Parties.Select(p => p.Pid).ToList();
        Assert.Equal(4, pids.Count);
        Assert.True(pids.IndexOf(i1.Pid) < pids.IndexOf(io.Pid) && pids.IndexOf(i2.Pid) < pids.IndexOf(io.Pid));
        Assert.Equal(pids.Count - 1, pids.IndexOf(ib.Pid));
        Assert.Equal(pids.IndexOf(io.Pid) + 1, pids.IndexOf(ib.Pid));
    }
}
