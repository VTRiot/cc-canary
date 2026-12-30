using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// N4 first slice, fix 1: which answers need the person's acknowledgement.
// The expected values are written from the design (D2, D5, 168, 1003), not from the code: an answer is "the owner is not known" (MainUnknown) when the match is unknown (no record of a request, a process that cannot be resolved)
// or when the ring lies in a stretch the history lost events in (one, no record or several: D5); a touch that was not looked at adds UnseenTouches; a decided owner that has ended with no origin known adds MainEndedNoOrigin.
// The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line. No process of the machine is ever a target.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class N4Fix1AckTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "n4fix1-test-agent";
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

    // ---- finding 2: the hole in the history x the four results of the match x touches not looked at (the table: 2 x 4 x 2 = 16 rows) ----

    public static IEnumerable<object[]> LossTable()
    {
        foreach (bool loss in new[] { false, true })
            foreach (string result in new[] { "unique", "multiple", "norecord", "unresolved" })
                foreach (bool unseen in new[] { false, true })
                    yield return new object[] { loss, result, unseen };
    }

    // From the design alone. Unique and several are decided by the match: the owner is not known only when the ring is in a hole (D5). No record of a request, and a request whose process cannot be resolved, are "not known" with or without a hole (D2).
    private static AckReason Expected(bool loss, string result, bool unseen)
    {
        bool notKnown = (result is "unique" or "multiple") ? loss : true;
        return (notKnown ? AckReason.MainUnknown : AckReason.None) | (unseen ? AckReason.UnseenTouches : AckReason.None);
    }

    [Theory]
    [MemberData(nameof(LossTable))]
    public void N4f1_a_ring_in_a_hole_of_the_history_is_an_owner_not_known_for_every_result_of_the_match(bool loss, string result, bool unseen)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var started = new List<Process>();
        var by = kids.Start(); var ibys = kids.IdentityOf(by); Record(book, by, ibys, true);   // B44: an unrelated live registered agent
        int n = result == "multiple" ? 2 : result == "unique" ? 1 : 0;
        for (int i = 0; i < n; i++)
        {
            var c = kids.Start(); started.Add(c);
            var ic = kids.IdentityOf(c);
            Record(book, c, ic, false);
            book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        }
        if (result == "unresolved") book.Add(new FileOpen(0x7FFFFF00, null, Decoy, now, FileOpKind.Delete));   // a PID with no record of a process, and no start time named
        if (loss) book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));

        var o = Ring(book, now, unseen);

        Assert.Equal(Expected(loss, result, unseen), o.AckReasons);
        // the match itself is as before: a hole turns one / no record into "not decided"; several stay several, and are the ones frozen
        AttributionKind kind = result switch { "unique" => loss ? AttributionKind.Unknown : AttributionKind.Unique, "multiple" => AttributionKind.Multiple, _ => AttributionKind.Unknown };
        Assert.Equal(kind, o.Kind);
        if (result == "multiple") Assert.All(started, c => Assert.Contains(o.Parties, p => p.Pid == c.Id));
        // B44 (design D5 87, 84, 172): the unrelated registered agent is frozen exactly when the owner is not known or touches were not looked at (one / several in a hole, no record, unresolved; any row with unseen touches)
        Assert.Equal(Expected(loss, result, unseen) != AckReason.None, o.Parties.Any(p => p.Pid == ibys.Pid));
    }

    [Fact]
    public void N4f1_a_hole_of_the_history_far_from_the_ring_does_not_change_the_class_of_several_candidates()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        for (int i = 0; i < 2; i++)
        {
            var c = kids.Start(); var ic = kids.IdentityOf(c);
            Record(book, c, ic, false);
            book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        }
        book.AddLoss(new LostInterval(now.AddSeconds(-60), now.AddSeconds(-30)));   // long before the window
        Assert.Equal(AckReason.None, Ring(book, now).AckReasons);
    }

    // ---- finding 4: "the owner has ended and no origin is known" is only when the record names no origin ----
    // table: owner (running / ended) x origin (none in the record / known and running / known and ended / the owner is itself a registered agent)

    [Fact]
    public void N4f1_an_ended_owner_whose_origin_is_in_the_record_and_has_ended_too_is_a_known_origin_and_needs_no_acknowledgement()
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

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.None, o.AckReasons);
        // B44 (design 168: the origin is known, so its live descendants only): the unrelated live registered agent is not added (StopResponderRound3Tests (d) was rewritten the same way)
        Assert.DoesNotContain(o.Parties, p => p.Role == StopResponder.RegisteredAgentRole);
    }

    [Fact]
    public void N4f1_an_ended_owner_that_is_itself_a_registered_agent_is_its_own_origin_and_needs_no_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var bystander = kids.Start(); var culprit = kids.Start();
        var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, bystander, ib, true); Record(book, culprit, ic, true);   // no registered agent above the culprit; the culprit is one itself
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(AckReason.None, o.AckReasons);
        // B44 (design 168, D3): its own origin is known, so the unrelated live registered agent is not added
        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
    }

    [Fact]
    public void N4f1_an_ended_owner_with_no_origin_in_the_record_and_not_an_agent_itself_still_needs_the_acknowledgement()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start();
        var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit);

        Assert.Equal(AckReason.MainEndedNoOrigin, Ring(book, now).AckReasons);
    }

    [Fact]
    public void N4f1_a_running_owner_needs_no_acknowledgement_whatever_its_origin()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(origin);   // the origin has ended, the owner runs

        Assert.Equal(AckReason.None, Ring(book, now).AckReasons);
    }
}
