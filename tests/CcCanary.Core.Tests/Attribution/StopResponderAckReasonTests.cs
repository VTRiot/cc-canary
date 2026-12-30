using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// N4 first slice (design D2): which answers are detections that need the person's acknowledgement ("承知が要る検知"), and why (StopOutcome.AckReasons).
// The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line. No process of the machine is ever a target.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderAckReasonTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "ackreason-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static readonly AgentRegistry NoAgents = new(Array.Empty<AgentPattern>());

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, AgentRegistry registry, DateTimeOffset at, bool unseen = false, bool noTouch = false)
    {
        using var responder = new StopResponder(book, Policy(), registry, killOnClose: true);
        return responder.Respond(noTouch ? Array.Empty<(string, DateTimeOffset)>() : new[] { (Decoy, at) }, null, TimeSpan.Zero, unseen);
    }

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    [Fact]
    public void An_answer_with_an_owner_that_is_not_decided_needs_an_acknowledgement_also_when_nobody_was_frozen()
    {
        var o = Ring(new AttributionBook(), TestRegistry, DateTimeOffset.UtcNow);
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Empty(o.Parties);                                   // no live agent: nobody is frozen, the detection still needs the acknowledgement
        Assert.Equal(AckReason.MainUnknown, o.AckReasons);
    }

    [Fact]
    public void An_answer_with_a_decided_running_owner_needs_no_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start(); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, TestRegistry, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    [Fact]
    public void Touches_that_could_not_be_looked_at_need_an_acknowledgement_also_when_the_owner_of_the_others_is_decided()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start(); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, NoAgents, now, unseen: true);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.UnseenTouches, o.AckReasons);       // with no registered agent to add, the reason still stands
    }

    [Fact]
    public void Nothing_to_look_at_and_not_unseen_is_no_detection_and_only_unseen_touches_are_one()
    {
        var plain = Ring(new AttributionBook(), TestRegistry, DateTimeOffset.UtcNow, noTouch: true);
        Assert.Equal(AckReason.None, plain.AckReasons);            // no ring to answer
        var unseen = Ring(new AttributionBook(), TestRegistry, DateTimeOffset.UtcNow, unseen: true, noTouch: true);
        Assert.Equal(AttributionKind.Unknown, unseen.Kind);
        Assert.Equal(AckReason.MainUnknown | AckReason.UnseenTouches, unseen.AckReasons);   // the answer is "not decided" too: both reasons stand
    }

    [Fact]
    public void Not_decided_and_unseen_give_both_reasons()
    {
        var o = Ring(new AttributionBook(), TestRegistry, DateTimeOffset.UtcNow, unseen: true);
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Equal(AckReason.MainUnknown | AckReason.UnseenTouches, o.AckReasons);
    }

    [Theory]
    [InlineData(true)]    // the registered agents are running: they are frozen
    [InlineData(false)]   // no registered agent at all: nobody is frozen, the detection still needs the acknowledgement
    public void A_decided_owner_that_has_ended_with_no_origin_needs_an_acknowledgement(bool agentsRegistered)
    {
        using var kids = new SleepyChildren();
        var a1 = kids.Start(); var culprit = kids.Start();
        var i1 = kids.IdentityOf(a1); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, a1, i1, true); Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, agentsRegistered ? TestRegistry : NoAgents, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.MainEndedNoOrigin, o.AckReasons);
        Assert.Equal(agentsRegistered, o.Parties.Any(p => p.Role == StopResponder.RegisteredAgentRole));
    }

    [Fact]
    public void A_decided_owner_that_has_ended_with_a_known_origin_needs_no_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, TestRegistry, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.None, o.AckReasons);
    }
}
