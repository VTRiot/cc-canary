using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// Design 「凍結の相手」: 主 → 元のエージェント → 子孫. The processes alive under the culprit (and under its AI agent) when the freeze is made are frozen with it.
// The processes are light ones this test starts itself (cmd.exe waiting on ping). Their parent links are written in the process record by the test (the real parent of all of them is the test host);
// the registry matches only a marker in the command line. Nothing is started that the test does not end.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderDescendantsTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "descendants-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());
    private static FreezeExclusionPolicy RealRootPolicy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\Windows", Array.Empty<string>());

    /// <summary>One more light process, started strictly after the one given (a child cannot be older than its parent; the clock of a start time is coarse, so wait until it is later).</summary>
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

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, FreezeExclusionPolicy? policy = null, Action<StopResponder>? setup = null, Action<StopResponder>? after = null)
    {
        using var responder = new StopResponder(book, policy ?? Policy(), TestRegistry, killOnClose: true);
        setup?.Invoke(responder);
        var o = responder.Respond(Decoy, at, null, TimeSpan.Zero);
        after?.Invoke(responder);
        return o;
    }

    private static StoppedParty Party(StopOutcome o, ProcessIdentity id) => Assert.Single(o.Parties, p => p.Pid == id.Pid);
    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    // table: culprit alive/ended x origin none/alive x what is under it -> frozen?
    //   culprit alive, no origin: culprit, its child, its grandchild frozen; a process with no link to it is not
    [Fact]
    public void A_running_culprit_is_frozen_with_its_live_children_and_grandchildren_and_nobody_else()
    {
        using var kids = new SleepyChildren();
        var (m, im) = Born(kids); var (c, ic) = Born(kids, im); var (g, ig) = Born(kids, ic); var (u, iu) = Born(kids, im);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1); Record(book, c, ic, im.Pid); Record(book, g, ig, ic.Pid); Record(book, u, iu, 1);
        Delete(book, im, now);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        var main = Party(o, im); Assert.Equal("主", main.Role); Assert.True(main.Frozen, main.Note);
        var child = Party(o, ic); Assert.Equal(StopResponder.DescendantRole, child.Role); Assert.True(child.Frozen, child.Note);
        var grand = Party(o, ig); Assert.Equal(StopResponder.DescendantRole, grand.Role); Assert.True(grand.Frozen, grand.Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
        Assert.Equal(3, o.Parties.Count);
        Assert.Equal(0, o.DescendantsNotReached);
    }

    //   culprit alive, origin agent alive: the origin, the children of the culprit and the children of the origin are frozen
    [Fact]
    public void The_origin_agent_and_the_live_children_of_both_the_culprit_and_the_agent_are_frozen()
    {
        using var kids = new SleepyChildren();
        var (o1, io) = Born(kids); var (m, im) = Born(kids, io); var (mc, imc) = Born(kids, im); var (oc, ioc) = Born(kids, io); var (u, iu) = Born(kids, io);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, o1, io, 1, agent: true); Record(book, m, im, io.Pid); Record(book, mc, imc, im.Pid); Record(book, oc, ioc, io.Pid);
        Record(book, u, iu, 1);   // not under anything we know
        Delete(book, im, now);

        var o = Ring(book, now);

        Assert.Equal("元のエージェント", Party(o, io).Role);
        foreach (var id in new[] { io, im, imc, ioc }) Assert.True(Party(o, id).Frozen, Party(o, id).Note);
        Assert.Equal(StopResponder.DescendantRole, Party(o, imc).Role);
        Assert.Equal(StopResponder.DescendantRole, Party(o, ioc).Role);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
    }

    //   culprit ended, origin alive: the origin and the live children of the ended culprit and of the origin are frozen; the culprit is listed, not frozen
    [Fact]
    public void An_ended_culprit_leaves_its_live_children_and_the_origin_agents_live_children_to_be_frozen_with_the_origin()
    {
        using var kids = new SleepyChildren();
        var (o1, io) = Born(kids); var (m, im) = Born(kids, io); var (mc, imc) = Born(kids, im); var (oc, ioc) = Born(kids, io); var (u, iu) = Born(kids, io);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, o1, io, 1, agent: true); Record(book, m, im, io.Pid); Record(book, mc, imc, im.Pid); Record(book, oc, ioc, io.Pid); Record(book, u, iu, 1);
        Delete(book, im, now);
        KillAndWait(m);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.False(Party(o, im).Frozen);
        foreach (var id in new[] { io, imc, ioc }) Assert.True(Party(o, id).Frozen, Party(o, id).Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
    }

    //   culprit ended, no origin known: the live children of the culprit are frozen (the culprit is decided, so they are not a guess); nobody outside the registry is
    [Fact]
    public void An_ended_culprit_with_no_origin_still_has_its_live_children_frozen()
    {
        using var kids = new SleepyChildren();
        var (m, im) = Born(kids); var (mc, imc) = Born(kids, im); var (u, iu) = Born(kids, im);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1); Record(book, mc, imc, im.Pid); Record(book, u, iu, 1);
        Delete(book, im, now);
        KillAndWait(m);

        var o = Ring(book, now);

        Assert.False(Party(o, im).Frozen);
        var child = Party(o, imc); Assert.Equal(StopResponder.DescendantRole, child.Role); Assert.True(child.Frozen, child.Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
    }

    //   a process the record calls a child but that is not one: its PID now belongs to another process (the start time in the record is not the OS's), or it began before the "parent" did
    [Fact]
    public void A_reused_PID_and_a_process_older_than_its_recorded_parent_are_not_descendants()
    {
        using var kids = new SleepyChildren();
        var (old, iold) = Born(kids);                    // began BEFORE the culprit, but the record says its parent is the culprit
        var (m, im) = Born(kids, iold); var (reused, ir) = Born(kids, im); var (ok, iok) = Born(kids, im);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1); Record(book, old, iold, im.Pid);
        Record(book, reused, new ProcessIdentity(ir.Pid, ir.StartFileTime + 36_000_000_000), im.Pid);   // the record's child began an hour after the process now under this PID: the PID was reused
        Record(book, ok, iok, im.Pid);
        Delete(book, im, now);

        var o = Ring(book, now);

        Assert.True(Party(o, iok).Frozen, Party(o, iok).Note);
        Assert.DoesNotContain(o.Parties, p => p.Pid == iold.Pid);
        Assert.DoesNotContain(o.Parties, p => p.Pid == ir.Pid);
        Assert.Equal(2, o.Parties.Count);
    }

    //   a descendant the policy forbids is listed, never put in a job, and nothing below it is looked at; its sibling is still frozen
    [Fact]
    public void A_protected_descendant_is_not_frozen_and_what_is_below_it_is_left_alone()
    {
        using var kids = new SleepyChildren();
        var (m, im) = Born(kids); var (prot, ip) = Born(kids, im); var (below, ib) = Born(kids, ip); var (sib, isb) = Born(kids, im);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1);
        Record(book, prot, ip, im.Pid, image: @"C:\Windows\System32\csrss.exe");   // named and placed as a system part
        Record(book, below, ib, ip.Pid); Record(book, sib, isb, im.Pid);
        Delete(book, im, now);
        StopOutcome? o = null; StopResponder.PartyResult? notInJob = null;

        using (var responder = new StopResponder(book, RealRootPolicy(), TestRegistry, killOnClose: true))
        {
            o = responder.Respond(Decoy, now, null, TimeSpan.Zero);
            notInJob = responder.Unfreeze(new[] { ip }).Single();
        }

        var p1 = Party(o, ip); Assert.False(p1.Frozen); Assert.Contains("ProtectedSystem", p1.Note);
        Assert.False(notInJob.Done); Assert.Equal("not in a job", notInJob.Note);   // it was never put in a job of ours
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        Assert.True(Party(o, isb).Frozen, Party(o, isb).Note);
        Assert.True(Party(o, im).Frozen);
    }

    //   the explorer as the culprit: it has its own flow, and its children are not taken
    [Fact]
    public void The_explorer_as_the_culprit_has_no_descendants_taken()
    {
        using var kids = new SleepyChildren();
        var (m, im) = Born(kids); var (c, ic) = Born(kids, im);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1, image: @"C:\Windows\explorer.exe"); Record(book, c, ic, im.Pid);
        Delete(book, im, now);

        var o = Ring(book, now, RealRootPolicy());

        var main = Assert.Single(o.Parties);
        Assert.Equal(im.Pid, main.Pid);
        Assert.False(main.Frozen);
        Assert.Contains("ExplorerCulpritOwnFlow", main.Note);
    }

    //   several candidates: the old way (the candidates and their origin agent; no descendants, neither of the candidates nor of the agent)
    [Fact]
    public void Several_candidates_do_not_bring_their_descendants()
    {
        using var kids = new SleepyChildren();
        var (o1, io) = Born(kids); var (m1, i1) = Born(kids, io); var (m2, i2) = Born(kids, i1); var (c1, ic1) = Born(kids, i1); var (c2, ic2) = Born(kids, i2); var (oc, ioc) = Born(kids, io);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, o1, io, 1, agent: true); Record(book, m1, i1, io.Pid); Record(book, m2, i2, io.Pid);
        Record(book, c1, ic1, i1.Pid); Record(book, c2, ic2, i2.Pid); Record(book, oc, ioc, io.Pid);
        Delete(book, i1, now); Delete(book, i2, now);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Multiple, o.Kind);
        Assert.Equal(new[] { io.Pid, i1.Pid, i2.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
    }

    //   culprit not decided: the registered agents only (not what is under them)
    [Fact]
    public void An_undecided_culprit_freezes_the_registered_agents_but_not_what_is_under_them()
    {
        using var kids = new SleepyChildren();
        var (a, ia) = Born(kids); var (ac, iac) = Born(kids, ia);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, a, ia, 1, agent: true); Record(book, ac, iac, ia.Pid);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unknown, o.Kind);
        var agent = Assert.Single(o.Parties);
        Assert.Equal(ia.Pid, agent.Pid);
        Assert.Equal(StopResponder.RegisteredAgentRole, agent.Role);
        Assert.True(agent.Frozen, agent.Note);
    }

    //   more live descendants than the limit: the limit are frozen, the rest are counted
    [Fact]
    public void Over_the_limit_the_rest_are_not_frozen_and_their_number_is_in_the_outcome()
    {
        using var kids = new SleepyChildren();
        var (m, im) = Born(kids);
        var ch = new List<(Process P, ProcessIdentity Id)>(); for (int i = 0; i < 4; i++) ch.Add(Born(kids, im));
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, m, im, 1); foreach (var (p, id) in ch) Record(book, p, id, im.Pid);
        Delete(book, im, now);

        var o = Ring(book, now, setup: r => r.MaxDescendants = 2);

        Assert.Equal(2, o.Parties.Count(p => p.Role == StopResponder.DescendantRole && p.Frozen));
        Assert.Equal(2, o.DescendantsNotReached);
        Assert.Equal(3, o.Parties.Count);   // the culprit and the two
    }

    [Fact]
    public void The_default_limit_is_the_named_constant()
    {
        using var kids = new SleepyChildren();
        var book = new AttributionBook();
        using var r = new StopResponder(book, Policy(), TestRegistry);
        Assert.Equal(StopResponder.DefaultMaxDescendants, r.MaxDescendants);
    }
}

// The rules the process record uses to say "this is alive under that parent" (no process is started: only records).
public class ProcessTableLiveChildrenTests
{
    private const long Sec = TimeSpan.TicksPerSecond;
    private static readonly long T0 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();
    private static ProcessIdentity Id(int pid, long sec) => new(pid, T0 + sec * Sec);
    private static void Born(ProcessTable t, ProcessIdentity id, int parentPid) => t.Add(new ProcessBirth(id, parentPid, "x.exe", null, null));
    private static IReadOnlyList<int> KidsOf(ProcessTable t, ProcessIdentity parent) => t.LiveChildren().TryGetValue(parent, out var l) ? l.Select(r => r.Pid).ToList() : new List<int>();

    [Fact]
    public void A_live_child_born_after_a_parent_that_was_alive_then_is_listed_and_a_child_with_an_end_is_not()
    {
        var t = new ProcessTable();
        var m = Id(10, 0); var c1 = Id(11, 5); var c2 = Id(12, 6);
        Born(t, m, 1); Born(t, c1, 10); Born(t, c2, 10);
        t.End(new ProcessDeath(12, c2.StartFileTime, DateTimeOffset.FromFileTime(T0 + 8 * Sec)));
        Assert.Equal(new[] { 11 }, KidsOf(t, m));
    }

    [Fact]
    public void A_child_not_later_than_its_parent_is_not_listed()
    {
        var t = new ProcessTable();
        var m = Id(10, 5); var sameTime = Id(11, 5); var older = Id(12, 1);
        Born(t, m, 1); Born(t, sameTime, 10); Born(t, older, 10);
        Assert.Empty(KidsOf(t, m));
    }

    [Fact]
    public void A_parent_that_had_ended_before_the_child_began_is_not_the_parent_and_a_reused_PID_has_its_own_children()
    {
        var t = new ProcessTable();
        var m1 = Id(10, 0); var m2 = Id(10, 30);                        // the PID 10 used twice
        var orphan = Id(11, 20); var ofSecond = Id(12, 40);
        Born(t, m1, 1); Born(t, m2, 1);
        t.End(new ProcessDeath(10, m1.StartFileTime, DateTimeOffset.FromFileTime(T0 + 10 * Sec)));   // the first user of PID 10 ended at 10 s
        Born(t, orphan, 10);       // born at 20 s with the parent PID 10: the one that was PID 10 then had ended: a stale parent PID
        Born(t, ofSecond, 10);     // born at 40 s: the second user
        Assert.Empty(KidsOf(t, m1));
        Assert.Equal(new[] { 12 }, KidsOf(t, m2));
    }
}
