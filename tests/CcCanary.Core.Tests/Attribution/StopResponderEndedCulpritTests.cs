using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// The culprit is decided (Unique) but has already ended, and no origin agent is known above it: the live registered agents are frozen
// (design 「凍結の相手」 row 「一意・既に終了」). The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderEndedCulpritTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "ended-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at)
    {
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        return responder.Respond(Decoy, at, null, TimeSpan.Zero);
    }

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    [Theory]
    [InlineData("KilledRecordSilent")]   // the OS has no such process; the record never saw it end
    [InlineData("KilledRecordEnded")]    // the record also saw it end
    [InlineData("PidReused")]            // the PID is alive but with another start time
    public void Ended_culprit_with_no_origin_freezes_the_live_registered_agents_and_nobody_else(string how)
    {
        using var kids = new SleepyChildren();
        var a1 = kids.Start(); var a2 = kids.Start(); var other = kids.Start(); var culprit = kids.Start();
        var i1 = kids.IdentityOf(a1); var i2 = kids.IdentityOf(a2); var io = kids.IdentityOf(other);
        var ic = kids.IdentityOf(culprit);
        if (how == "PidReused") ic = new ProcessIdentity(ic.Pid, ic.StartFileTime - 36_000_000_000);   // the record's start time is an hour older than the process now under this PID
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, a1, i1, true); Record(book, a2, i2, true); Record(book, other, io, false); Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        if (how != "PidReused") KillAndWait(culprit);
        if (how == "KilledRecordEnded") book.End(new ProcessDeath(ic.Pid, ic.StartFileTime, now.AddMilliseconds(20)));

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        var agents = o.Parties.Where(p => p.Role == StopResponder.RegisteredAgentRole).ToList();
        Assert.Equal(new[] { i1.Pid, i2.Pid }.OrderBy(x => x), agents.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(agents, p => Assert.True(p.Frozen, p.Note));
        Assert.DoesNotContain(o.Parties, p => p.Pid == io.Pid);
        var main = Assert.Single(o.Parties, p => p.Role == "主");
        Assert.Equal(ic.Pid, main.Pid);
        Assert.False(main.Frozen);
        Assert.Equal(3, o.Parties.Count);
    }

    [Fact]
    public void Ended_culprit_with_a_known_origin_agent_freezes_the_origin_only()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var bystanderAgent = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ib = kids.IdentityOf(bystanderAgent); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, bystanderAgent, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(new[] { ic.Pid, io.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));   // the culprit (listed, ended) and its origin; not the unrelated agent
        var originParty = Assert.Single(o.Parties, p => p.Pid == io.Pid);
        Assert.Equal("元のエージェント", originParty.Role);
        Assert.True(originParty.Frozen, originParty.Note);
    }

    [Fact]
    public void A_culprit_still_running_does_not_widen_to_the_agents()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start(); var agent = kids.Start();
        var ic = kids.IdentityOf(culprit); var ia = kids.IdentityOf(agent);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, false); Record(book, agent, ia, true);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        var party = Assert.Single(o.Parties);
        Assert.Equal(ic.Pid, party.Pid);
        Assert.True(party.Frozen, party.Note);
    }
}
