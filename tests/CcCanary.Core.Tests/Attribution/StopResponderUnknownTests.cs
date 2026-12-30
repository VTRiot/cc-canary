using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// When the culprit is not decided (Unknown), every live registered AI agent is frozen and nobody else (design 「凍結の相手」 last row).
// The "agents" here are light children this test starts itself (cmd.exe waiting on ping), recorded with a marker in their command line;
// the registry in these tests matches only that marker. No process of the machine is ever a target: the record holds only what the test adds.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderUnknownTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "unk-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent) =>
        book.Add(new ProcessBirth(id, 1, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, AgentRegistry registry, DateTimeOffset? at = null)
    {
        using var responder = new StopResponder(book, Policy(), registry, killOnClose: true);
        return responder.Respond(Decoy, at ?? DateTimeOffset.UtcNow, null, TimeSpan.Zero);
    }

    [Fact]
    public void Unknown_freezes_the_live_registered_agents_and_no_other_process()
    {
        using var kids = new SleepyChildren();
        var a1 = kids.Start(); var a2 = kids.Start(); var other = kids.Start();
        var ids = new[] { a1, a2, other }.Select(kids.IdentityOf).ToArray();
        var book = new AttributionBook();
        Record(book, a1, ids[0], true); Record(book, a2, ids[1], true); Record(book, other, ids[2], false);

        var o = Ring(book, TestRegistry);

        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Equal(new[] { ids[0].Pid, ids[1].Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(o.Parties, p => { Assert.Equal(StopResponder.RegisteredAgentRole, p.Role); Assert.True(p.Frozen, p.Note); });
        Assert.DoesNotContain(o.Parties, p => p.Pid == ids[2].Pid);
    }

    [Theory]
    [InlineData("NoEvent")]
    [InlineData("EventsLost")]
    [InlineData("Inconsistent")]
    [InlineData("UnresolvedProcess")]
    public void Every_kind_of_not_decided_freezes_the_agents(string why)
    {
        using var kids = new SleepyChildren();
        var a = kids.Start();
        var id = kids.IdentityOf(a);
        var book = new AttributionBook();
        Record(book, a, id, true);
        var now = DateTimeOffset.UtcNow;
        switch (why)
        {
            case "EventsLost": book.AddLoss(new LostInterval(now.AddMilliseconds(-500), now.AddMilliseconds(500))); break;
            case "Inconsistent": book.Add(new FileOpen(id.Pid, id.StartFileTime + 10_000_000_000, Decoy, now.AddMilliseconds(-10), FileOpKind.Create)); break;   // a start time that disagrees with the record
            case "UnresolvedProcess": book.Add(new FileOpen(3_999_999, null, Decoy, now.AddMilliseconds(-10), FileOpKind.Create)); break;                    // a PID the record never saw
        }

        var o = Ring(book, TestRegistry, now);

        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Equal(Enum.Parse<UnknownWhy>(why), book.Attribute(new[] { (Decoy, now) }, null).Why);   // the case built is the case named
        var party = Assert.Single(o.Parties);
        Assert.Equal(id.Pid, party.Pid);
        Assert.Equal(StopResponder.RegisteredAgentRole, party.Role);
    }

    [Fact]
    public void No_registered_agent_or_no_live_one_freezes_nobody()
    {
        using var kids = new SleepyChildren();
        var a = kids.Start(); var gone = kids.Start();
        var ia = kids.IdentityOf(a); var ig = kids.IdentityOf(gone);
        var book = new AttributionBook();
        Record(book, a, ia, true); Record(book, gone, ig, true);

        Assert.Empty(Ring(book, new AgentRegistry(Array.Empty<AgentPattern>())).Parties);                 // an empty registry

        book.Processes.End(new ProcessDeath(ia.Pid, ia.StartFileTime, DateTimeOffset.UtcNow));             // the record says it ended
        gone.Kill(); gone.WaitForExit(5000);                                                               // the record does not know, the OS does
        Assert.Empty(Ring(book, TestRegistry).Parties);
        Assert.Empty(Ring(new AttributionBook(), TestRegistry).Parties);                                   // an empty record
    }

    [Fact]
    public void A_reused_pid_is_not_frozen_and_a_protected_agent_is_listed_but_never_touched()
    {
        using var kids = new SleepyChildren();
        var a = kids.Start();
        var id = kids.IdentityOf(a);
        var book = new AttributionBook();
        // the record holds an agent under this PID with another start time (an hour off): the PID now belongs to someone else
        book.Add(new ProcessBirth(new ProcessIdentity(id.Pid, id.StartFileTime + 36_000_000_000), 1, "cmd.exe", TestProcessImage.PathOf(a), "cmd /c " + Marker));
        Assert.Empty(Ring(book, TestRegistry).Parties);

        // an agent that the exclusion policy protects (CC Canary itself, here this test process) is shown as not frozen, with the reason
        string self = Environment.ProcessPath!;
        var me = ProcessProbe.TryGetIdentity(Environment.ProcessId)!.Value;
        var book2 = new AttributionBook();
        book2.Add(new ProcessBirth(me, 1, Path.GetFileName(self), self, null));
        var o = Ring(book2, new AgentRegistry(new[] { new AgentPattern("Self", Path.GetFileName(self)) }));
        var party = Assert.Single(o.Parties);
        Assert.False(party.Frozen);
        Assert.Contains("ProtectedSelf", party.Note);
    }

    [Fact]
    public void A_decided_culprit_does_not_widen_to_the_other_agents_and_an_empty_ring_freezes_nobody()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start(); var bystanderAgent = kids.Start();
        var ic = kids.IdentityOf(culprit); var ib = kids.IdentityOf(bystanderAgent);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, false); Record(book, bystanderAgent, ib, true);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, TestRegistry, now);
        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(ic.Pid, Assert.Single(o.Parties).Pid);      // the culprit only; the unrelated live agent is left alone

        using var responder = new StopResponder(new AttributionBook(), Policy(), TestRegistry, killOnClose: true);
        Assert.Empty(responder.Respond(Array.Empty<(string, DateTimeOffset)>(), null, TimeSpan.Zero).Parties);
    }
}
