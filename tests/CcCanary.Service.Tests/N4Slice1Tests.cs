using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>
/// N4, the first slice (design D2, I5): a detection whose owner is not known ("承知が要る検知") is not closed by settling its opponents alone. While it has no valid acknowledgement ("残る危険を承知で進める"),
/// the clean-up (the putting back of the decoys and the release of the places) does not go on, and the answer says why. The acknowledgement is bound to the class and the opponents it was given for.
/// Memory only; the order of the settling of the opponents is as before. Children are the ones the tests start themselves (ChildSet); no process of the machine is touched.
/// </summary>
public class N4Slice1Tests
{
    private static AdminRequest Terminate() => new(AdminProtocol.TerminateKind, AdminHarness.Pw);
    private static AdminRequest Unfreeze() => new(AdminProtocol.UnfreezeKind, AdminHarness.Pw);
    private static AdminRequest Ack(DetectionAckInfo d) => new(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: d.Id, Mark: d.Mark);

    private static StoppedParty Ghost(int n) => new("ghost.exe", 0x7FFFFFE0 + n, new DateTimeOffset(2026, 12, 15, 1, 2, 3, TimeSpan.Zero), "主", false);   // a PID no process has: settled as gone by the OS check
    private static ProcessIdentity Pid(int n, long start = 1000) => new(n, start);

    private static StopOutcome NeedsAck(AckReason why, params StoppedParty[] parties) => new(AttributionKind.Unknown, "r", parties, AckReasons: why);

    // ---- the whole way: a detection that needs an acknowledgement, over the real admin pipe ----

    [Fact]
    public async Task N4s1_a_settled_opponent_is_not_the_end_of_a_detection_that_needs_an_acknowledgement_and_the_acknowledgement_lets_the_cleanup_go_on()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        var row = h.Status().Stopped!.Single();
        h.Engine.Absorb(NeedsAck(AckReason.MainUnknown, row));   // the same opponent, now answered as "the owner is not known"
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        var call = await h.Send(Terminate());
        Assert.True(call.IsOk, call.Detail);
        var r = call.Response!;
        Assert.Equal(AdminResult.Incomplete, r.Result);
        Assert.Contains("承知が要る", r.Message);
        Assert.Equal(1, r.Resolved);      // the opponent is settled as before
        Assert.Equal(0, r.Remaining);
        Assert.True(sleeper.WaitForExit(10000), "the opponent is still running");
        Assert.True(h.Status().Stopped!.Single().IsSettled);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);   // not put back, not released
        Assert.False(File.Exists(decoy), "the decoy was put back without the acknowledgement");
        var det = Assert.Single(r.Detections!);   // it came through the pipe
        Assert.Equal(1, det.PartyCount);
        Assert.Contains("主が分からない", det.Reasons);
        Assert.False(string.IsNullOrEmpty(det.Mark));

        // asked again without the acknowledgement: the same
        var again = (await h.Send(Unfreeze())).Response!;
        Assert.Equal(AdminResult.Incomplete, again.Result);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        var ack = (await h.Send(Ack(det))).Response!;
        Assert.Equal(AdminResult.Done, ack.Result);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);   // the acknowledgement alone puts nothing back

        var done = (await h.Send(Terminate())).Response!;
        Assert.Equal(AdminResult.Done, done.Result);
        Assert.Null(done.Detections);
        Assert.True(File.Exists(decoy), "the decoy was not put back");
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
    }

    [Fact]
    public async Task N4s1_a_detection_with_no_opponent_at_all_still_needs_the_acknowledgement_from_the_real_answer()
    {
        using var h = new AdminHarness();
        string decoy = h.FirstHeadFile();
        h.Kids.Delete(decoy);   // the history knows nobody: the answer is "not decided", and no agent is there to freeze
        Assert.True(Wait.Until(() => h.Engine.DetectionsAwaitingAck().Count == 1, 40000), "the detection that needs an acknowledgement was not made: notes=" + string.Join(" | ", h.Engine.Notes));
        Assert.True(Wait.Until(() => !File.Exists(decoy)), "the decoy is still there");
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning, 40000), "the answers did not finish");
        Assert.True(h.Status().Stopped is null or { Count: 0 }, "an opponent was listed");
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        var blocked = (await h.Send(Terminate())).Response!;
        Assert.Equal(AdminResult.Incomplete, blocked.Result);
        Assert.Contains("承知が要る", blocked.Message);
        var det = Assert.Single(blocked.Detections!);
        Assert.Equal(0, det.PartyCount);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        Assert.Equal(AdminResult.Done, (await h.Send(Ack(det))).Response!.Result);
        Assert.Equal(AdminResult.Done, (await h.Send(Terminate())).Response!.Result);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);

        // a new detection of the same class and no opponent is a new one: the old acknowledgement is not carried over
        h.Engine.Absorb(NeedsAck(AckReason.MainUnknown));
        var next = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.NotEqual(det.Id, next.Id);
    }

    [Fact]
    public async Task N4s1_a_detection_that_does_not_need_an_acknowledgement_is_settled_by_its_opponent_as_before()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());

        var r = (await h.Send(Terminate())).Response!;
        Assert.Equal(AdminResult.Done, r.Result);
        Assert.Null(r.Detections);
        Assert.True(File.Exists(decoy));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
    }

    // ---- the entrance of the acknowledgement ----

    [Fact]
    public void N4s1_the_entrance_refuses_a_wrong_password_a_missing_number_an_unknown_number_a_wrong_mark_and_a_second_acknowledgement()
    {
        using var h = new AdminHarness();
        h.Engine.Absorb(NeedsAck(AckReason.UnseenTouches));
        var det = Assert.Single(h.Engine.DetectionsAwaitingAck());
        AdminResponse Send(AdminRequest r) => h.Commands.Handle(r);

        Assert.Equal(AdminResult.WrongPassword, Send(new AdminRequest(AdminProtocol.AcknowledgeKind, "not-the-password", DetectionId: det.Id, Mark: det.Mark)).Result);
        Assert.Equal(AdminResult.BadRequest, Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: null, Mark: det.Mark)).Result);
        Assert.Equal(AdminResult.BadRequest, Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: det.Id, Mark: null)).Result);
        var none = Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: det.Id + 50, Mark: det.Mark));
        Assert.Equal(AdminResult.Refused, none.Result);
        Assert.Contains("ありません", none.Message);
        var wrongMark = Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: det.Id, Mark: det.Mark + "x"));
        Assert.Equal(AdminResult.Refused, wrongMark.Result);
        Assert.Equal(det.Mark, Assert.Single(wrongMark.Detections!).Mark);   // what is there now is told, so the person can look again
        Assert.Single(h.Engine.DetectionsAwaitingAck());   // none of the above wrote anything

        Assert.Equal(AdminResult.Done, Send(Ack(det)).Result);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        var second = Send(Ack(det));
        Assert.Equal(AdminResult.Refused, second.Result);
        Assert.Contains("もう承知が済んでいます", second.Message);
    }

    // ---- the acknowledgement is bound to the class and the opponents ----

    [Fact]
    public void N4s1_an_opponent_added_or_a_reason_added_after_the_acknowledgement_takes_it_back_and_the_cleanup_does_not_go_on()
    {
        using var h = new AdminHarness();
        h.Engine.Absorb(NeedsAck(AckReason.MainUnknown, Ghost(1)));
        var first = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(AdminResult.Done, h.Commands.Handle(Ack(first)).Result);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());

        // the same class and the same opponent again: the acknowledgement stands
        h.Engine.Absorb(NeedsAck(AckReason.MainUnknown, Ghost(1)));
        Assert.Empty(h.Engine.DetectionsAwaitingAck());

        // another opponent is added: not the list that was acknowledged
        h.Engine.Absorb(NeedsAck(AckReason.MainUnknown, Ghost(2)));
        var second = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Mark, second.Mark);
        Assert.Equal(2, second.PartyCount);
        var stale = h.Commands.Handle(Ack(first));   // the mark that was looked at is not the mark now
        Assert.Equal(AdminResult.Refused, stale.Result);
        var blocked = h.Commands.Handle(Terminate());
        Assert.Equal(AdminResult.Incomplete, blocked.Result);
        Assert.Contains("承知が要る", blocked.Message);
        Assert.Equal(2, blocked.Resolved);    // the two ghosts were settled as gone, as before

        Assert.Equal(AdminResult.Done, h.Commands.Handle(Ack(second)).Result);
        // the class gets a reason: not the class that was acknowledged
        h.Engine.Absorb(NeedsAck(AckReason.UnseenTouches, Ghost(2)));
        var third = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.NotEqual(second.Mark, third.Mark);
        Assert.Contains("見えていない通知がある", third.Reasons);
        Assert.Equal(AdminResult.Done, h.Commands.Handle(Ack(third)).Result);
        Assert.Equal(AdminResult.Done, h.Commands.Handle(Terminate()).Result);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
    }

    // ---- the acknowledgement at the moment the places are let go (a detection that comes in after the settlement check) ----

    [Fact]
    public void N4s1_a_detection_that_comes_in_after_the_settlement_check_keeps_the_places_from_being_cleaned()
    {
        using var t = new TempDir();
        WatchEngine? eng = null;
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), BeforeFirstSeal: () => eng!.Absorb(NeedsAck(AckReason.UnseenTouches)));   // a class that the acknowledgement below was not given for
        string place = t.Sub("place");
        eng = new WatchEngine(o);
        using var e = eng;
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        var ledger = LedgerStore.Load(o.LedgerFileFor(place));
        string rel = ledger.Ledger!.Entries.First(x => x.Kind == DecoyKind.HeadFile).Rel;
        var places = (System.Collections.IEnumerable)typeof(WatchEngine).GetField("_places", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(e)!;
        DecoyWatch w = null!;
        foreach (PlaceRuntime p in places) w = p.Watch!;
        long ts = Stopwatch.GetTimestamp();
        w.Note(RingSource.Change, rel, ts, null, new DecoyChange(rel, null, ChangeKind.Changed, ts), null);
        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Places.Single().State == PlaceState.P6RangCleaning), "the place did not become P6");
        Assert.True(Wait.Until(() => e.QuietForTest(rearm: true)), "the engine did not become quiet");
        // N4 fix 1: this engine has no source (ETW is not running), so the ring itself is a detection that needs an acknowledgement (owner not known). It is acknowledged first: the check below passes, and the detection of ANOTHER class comes in at the mark.
        var own = Assert.Single(e.DetectionsAwaitingAck());
        Assert.Equal(AcknowledgeKind.Acked, e.Acknowledge(own.Id, own.Mark));

        var rep = e.Resolve(ResolveAction.Unfreeze);   // nothing to settle: the check passes, then the detection comes in at the mark
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.True(rep.Busy);
        Assert.Single(rep.AwaitingAck!);
        Assert.Equal(PlaceState.P6RangCleaning, e.BuildStatus("t", DateTimeOffset.Now).Places.Single().State);

        Assert.Equal(AcknowledgeKind.Acked, e.Acknowledge(rep.AwaitingAck![0].Id, rep.AwaitingAck![0].Mark));
        var rep2 = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep2.PlacesReplaced);
        Assert.False(rep2.Busy);
        Assert.Null(rep2.AwaitingAck);
    }

    // ---- the ledger itself: what takes an acknowledgement back ----

    private static (AckLedger L, int Id, string Mark) Acked(AckReason why, params ProcessIdentity[] parties)
    {
        var l = new AckLedger();
        int id = l.Observe(why, parties);
        string mark = l.Awaiting().Single().Mark;
        Assert.Equal(AcknowledgeKind.Acked, l.Acknowledge(id, mark));
        Assert.False(l.AnyAwaiting);
        return (l, id, mark);
    }

    [Fact]
    public void N4s1_ledger_the_same_class_and_opponents_in_any_order_keep_the_acknowledgement()
    {
        var (l, id, _) = Acked(AckReason.MainUnknown, Pid(1), Pid(2));
        Assert.True(l.Restate(id, AckReason.MainUnknown, new[] { Pid(2), Pid(1) }));
        Assert.False(l.AnyAwaiting);
        l.Observe(AckReason.MainUnknown, new[] { Pid(1) });   // nothing new
        Assert.False(l.AnyAwaiting);
    }

    [Theory]
    [InlineData("class")]       // the class is not the same
    [InlineData("added")]       // an opponent is added
    [InlineData("removed")]     // an opponent is taken out
    [InlineData("replaced")]    // the same number of opponents, one of them is another
    [InlineData("restarted")]   // the same PID, another start time (another process)
    [InlineData("emptied")]     // no opponent any more
    public void N4s1_ledger_a_changed_class_or_opponent_list_takes_the_acknowledgement_back(string change)
    {
        var (l, id, mark) = Acked(AckReason.MainUnknown, Pid(1), Pid(2));
        switch (change)
        {
            case "class": Assert.True(l.Restate(id, AckReason.MainUnknown | AckReason.UnseenTouches, new[] { Pid(1), Pid(2) })); break;
            case "added": Assert.True(l.Restate(id, AckReason.MainUnknown, new[] { Pid(1), Pid(2), Pid(3) })); break;
            case "removed": Assert.True(l.Restate(id, AckReason.MainUnknown, new[] { Pid(1) })); break;
            case "replaced": Assert.True(l.Restate(id, AckReason.MainUnknown, new[] { Pid(1), Pid(3) })); break;
            case "restarted": Assert.True(l.Restate(id, AckReason.MainUnknown, new[] { Pid(1), Pid(2, 2000) })); break;
            case "emptied": Assert.True(l.Restate(id, AckReason.MainUnknown, Array.Empty<ProcessIdentity>())); break;
        }
        Assert.True(l.AnyAwaiting, change);
        Assert.NotEqual(mark, l.Awaiting().Single().Mark);
        Assert.Equal(AcknowledgeKind.MarkDiffers, l.Acknowledge(id, mark));   // the old mark is not taken
    }

    [Fact]
    public void N4s1_ledger_clear_forgets_only_when_every_detection_has_a_valid_acknowledgement()
    {
        var l = new AckLedger();
        Assert.False(l.ClearIfAllAcked());   // nothing there
        int id = l.Observe(AckReason.MainEndedNoOrigin, new[] { Pid(1) });
        Assert.False(l.ClearIfAllAcked());   // not acknowledged
        Assert.Equal(1, l.Count);
        Assert.Equal(AcknowledgeKind.Acked, l.Acknowledge(id, l.Awaiting().Single().Mark));
        Assert.True(l.ClearIfAllAcked());
        Assert.Equal(0, l.Count);
        Assert.Equal(AcknowledgeKind.NoSuchDetection, l.Acknowledge(id, "x"));
        Assert.NotEqual(id, l.Observe(AckReason.MainEndedNoOrigin, new[] { Pid(1) }));   // a new detection, not the old one
    }
}
