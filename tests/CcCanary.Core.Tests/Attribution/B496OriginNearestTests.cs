using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B49-6: the origin agent of the culprit is the nearest registered AI agent (design docs/design/261122_アーキテクチャ設計案.md D3 line 85: 「主自身が登録の AI エージェントなら主自身、
// そうでなければ主の祖先のうち、いちばん近い登録の AI エージェント」「そのサブエージェントが元で、その上や横の相手は入らない」; the table of who is frozen, lines 164-176).
// Written from the design, not from the code. The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line.
[Collection("RealFreeze")]   // B36: the tests that start real processes run alone
public class B496OriginNearestTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b496-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at)
    {
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero);
    }

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    // One started process: its record is put in the book at once (the parent starts first: a child counts only under a parent that was already running).
    private sealed class Tree
    {
        private readonly SleepyChildren _kids; public readonly AttributionBook Book = new();
        public Tree(SleepyChildren kids) { _kids = kids; }
        public (Process P, ProcessIdentity Id) Add(bool agent, (Process P, ProcessIdentity Id)? parent = null)
        {
            var p = _kids.Start(); var id = _kids.IdentityOf(p);
            Record(Book, p, id, agent, parent?.Id.Pid ?? 1);
            return (p, id);
        }
    }

    private static StoppedParty Party(StopOutcome o, ProcessIdentity id) => Assert.Single(o.Parties, p => p.Pid == id.Pid);

    // ---- A2 (design 85 / 164-176): two registered agents above the culprit, outer O and inner S (S on the culprit's side), a relay (not registered) between S and the culprit ----
    // The origin is S. O, and what is under O but not under S (a plain child X, a registered agent Z), is not a party. S's other child Y is a descendant. The culprit may have ended.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A2_with_two_registered_agents_above_the_culprit_the_origin_is_the_inner_one_and_the_outer_one_and_its_other_children_are_left_alone(bool culpritEnded)
    {
        using var kids = new SleepyChildren(); var t = new Tree(kids);
        var o = t.Add(true); var s = t.Add(true, o); var x = t.Add(false, o); var z = t.Add(true, o); var y = t.Add(false, s); var relay = t.Add(false, s); var culprit = t.Add(false, relay);
        var now = DateTimeOffset.UtcNow;
        t.Book.Add(new FileOpen(culprit.Id.Pid, culprit.Id.StartFileTime, Decoy, now, FileOpKind.Delete));
        if (culpritEnded) KillAndWait(culprit.P);

        var res = Ring(t.Book, now);

        Assert.Equal(AttributionKind.Unique, res.Kind);
        var origin = Party(res, s.Id);
        Assert.Equal("元のエージェント", origin.Role);
        Assert.True(origin.Frozen, origin.Note);
        var kid = Party(res, y.Id);
        Assert.Equal(StopResponder.DescendantRole, kid.Role);
        Assert.True(kid.Frozen, kid.Note);
        Assert.DoesNotContain(res.Parties, p => p.Pid == o.Id.Pid);   // the outer agent: above the origin
        Assert.DoesNotContain(res.Parties, p => p.Pid == x.Id.Pid);   // beside the origin
        Assert.DoesNotContain(res.Parties, p => p.Pid == z.Id.Pid);   // beside the origin (a registered agent)
        Assert.Equal(AckReason.None, res.AckReasons);
    }

    // ---- A3: the culprit is itself a registered agent S with a registered agent O above it: the origin is S itself. O (and O's other child) is not a party; S's descendants are. ----
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A3_a_culprit_that_is_itself_a_registered_agent_is_its_own_origin_and_the_agent_above_it_is_not_added(bool culpritEnded)
    {
        using var kids = new SleepyChildren(); var t = new Tree(kids);
        var o = t.Add(true); var x = t.Add(false, o); var s = t.Add(true, o); var c = t.Add(false, s);
        var now = DateTimeOffset.UtcNow;
        t.Book.Add(new FileOpen(s.Id.Pid, s.Id.StartFileTime, Decoy, now, FileOpKind.Delete));
        if (culpritEnded) KillAndWait(s.P);

        var res = Ring(t.Book, now);

        Assert.Equal(AttributionKind.Unique, res.Kind);
        var main = Party(res, s.Id);
        Assert.Equal("主", main.Role);
        Assert.Equal(!culpritEnded, main.Frozen);
        var kid = Party(res, c.Id);
        Assert.Equal(StopResponder.DescendantRole, kid.Role);
        Assert.True(kid.Frozen, kid.Note);
        Assert.DoesNotContain(res.Parties, p => p.Pid == o.Id.Pid);
        Assert.DoesNotContain(res.Parties, p => p.Pid == x.Id.Pid);
        Assert.Equal(2, res.Parties.Count);
        Assert.Equal(AckReason.None, res.AckReasons);   // OriginKnown: the culprit that has ended and is a registered agent is its own origin (no acknowledgement, nothing widened to the registry)
    }

    // ---- A4: one registered agent above: as before (the origin is that agent; its other live child is a descendant) ----
    [Fact]
    public void A4_with_one_registered_agent_above_the_origin_is_that_agent_as_before()
    {
        using var kids = new SleepyChildren(); var t = new Tree(kids);
        var o = t.Add(true); var x = t.Add(false, o); var relay = t.Add(false, o); var culprit = t.Add(false, relay);
        var now = DateTimeOffset.UtcNow;
        t.Book.Add(new FileOpen(culprit.Id.Pid, culprit.Id.StartFileTime, Decoy, now, FileOpKind.Delete));

        var res = Ring(t.Book, now);

        var origin = Party(res, o.Id);
        Assert.Equal("元のエージェント", origin.Role);
        Assert.True(origin.Frozen, origin.Note);
        Assert.Equal(StopResponder.DescendantRole, Party(res, x.Id).Role);
        Assert.Equal("主", Party(res, culprit.Id).Role);
    }

    // ---- A5: several candidates: each candidate's origin is its own nearest registered agent ----
    [Fact]
    public void A5_several_candidates_under_the_same_inner_agent_have_that_agent_as_origin_and_the_outer_one_is_not_added()
    {
        using var kids = new SleepyChildren(); var t = new Tree(kids);
        var o = t.Add(true); var s = t.Add(true, o); var x = t.Add(false, o); var c1 = t.Add(false, s); var c2 = t.Add(false, s);
        var now = DateTimeOffset.UtcNow;
        t.Book.Add(new FileOpen(c1.Id.Pid, c1.Id.StartFileTime, Decoy, now, FileOpKind.Delete));
        t.Book.Add(new FileOpen(c2.Id.Pid, c2.Id.StartFileTime, Decoy, now, FileOpKind.Delete));

        var res = Ring(t.Book, now);

        Assert.Equal(AttributionKind.Multiple, res.Kind);
        Assert.Equal("候補", Party(res, c1.Id).Role);
        Assert.Equal("候補", Party(res, c2.Id).Role);
        Assert.Equal("元のエージェント", Party(res, s.Id).Role);
        Assert.DoesNotContain(res.Parties, p => p.Pid == o.Id.Pid);
        Assert.DoesNotContain(res.Parties, p => p.Pid == x.Id.Pid);
        Assert.Equal(3, res.Parties.Count);
    }

    [Fact]
    public void A5_several_candidates_with_different_nearest_agents_add_each_ones_origin_and_a_candidate_that_is_an_agent_is_its_own()
    {
        using var kids = new SleepyChildren(); var t = new Tree(kids);
        var o = t.Add(true); var s = t.Add(true, o); var w = t.Add(true, o); var c1 = t.Add(false, s); var c2 = t.Add(true, o);   // c2 is itself a registered agent (its own origin: O is not added for it)
        var now = DateTimeOffset.UtcNow;
        t.Book.Add(new FileOpen(c1.Id.Pid, c1.Id.StartFileTime, Decoy, now, FileOpKind.Delete));
        t.Book.Add(new FileOpen(c2.Id.Pid, c2.Id.StartFileTime, Decoy, now, FileOpKind.Delete));

        var res = Ring(t.Book, now);

        Assert.Equal(AttributionKind.Multiple, res.Kind);
        Assert.Equal("候補", Party(res, c1.Id).Role);
        Assert.Equal("候補", Party(res, c2.Id).Role);
        Assert.Equal("元のエージェント", Party(res, s.Id).Role);   // c1's nearest registered agent
        Assert.DoesNotContain(res.Parties, p => p.Pid == o.Id.Pid);   // c1: S is nearer; c2: itself
        Assert.DoesNotContain(res.Parties, p => p.Pid == w.Id.Pid);
        Assert.Equal(3, res.Parties.Count);
    }
}
