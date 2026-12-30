using System.Collections;
using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Password;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>
/// N4 first slice, fix 1. Findings: 1 (no source / the answer did not run: still a detection that needs an acknowledgement), 3 (no detection may be in hand anywhere when a place's watch is let go),
/// 5 (the early Busy answer lists the detections that wait), 6 (a refusal carries the list it was decided against), 7 (stopped for the acknowledgement alone is said so). Findings 2 and 4 are in the Core tests (N4Fix1AckTests).
/// The timing is made exact by the marks of EngineOptions (nothing waits on load). Test folders only; no child process is started and no process of the machine is touched.
/// </summary>
public class N4Fix1Tests
{
    // ---- the fixture: an engine with marks, the gates and tasks of the test, put right at the end ----
    private sealed class Gate
    {
        public readonly ManualResetEventSlim Reached = new(false), Go = new(false);
        public volatile bool TimedOut;
        public void Hit() { Reached.Set(); if (!Go.Wait(30000)) TimedOut = true; }
        public void Open() => Go.Set();
    }

    private sealed class Fx : IDisposable
    {
        public readonly TempDir T = new();
        public readonly string[] Places;
        public readonly EngineOptions O;
        public readonly WatchEngine E;
        public volatile Action<string, RingEpisode>? AfterRing;
        public volatile Action<RingEpisode>? Episode;
        public volatile Action<string, DecoyChange>? AfterRealDelete;
        public volatile Action<string, IReadOnlyList<string>>? AnswerAt;
        public volatile Action? BeforeSeal;
        public volatile Action? AtAckEntry;
        public volatile Action<string, bool, string>? AfterDetach;
        private readonly List<Gate> _gates = new(); private readonly List<Task> _tasks = new();
        public bool NotRecovered;

        public Fx(int places, FakeSource? src = null, Func<DateTimeOffset>? now = null, int? realPendingLimit = null, Action<RingEpisode>? episodeAlways = null)
        {
            Places = Enumerable.Range(0, places).Select(i => T.Sub("place" + (char)('A' + i))).ToArray();
            O = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1),
                Source: src, Exclusions: src is null ? null : Policy(), JobKillOnClose: src is not null, AttributionWait: src is null ? null : TimeSpan.FromMilliseconds(200), RealPendingLimit: realPendingLimit,
                OnEpisode: ep => { episodeAlways?.Invoke(ep); Episode?.Invoke(ep); },
                AfterRingMade: (pl, ep) => AfterRing?.Invoke(pl, ep),
                AfterRealDeleteReceived: (pl, c) => AfterRealDelete?.Invoke(pl, c),
                BeforeFirstSeal: () => BeforeSeal?.Invoke(),
                OnAnswerAt: (pl, rels) => AnswerAt?.Invoke(pl, rels),
                AfterDetachTried: (pl, un, r) => AfterDetach?.Invoke(pl, un, r),
                AtAcknowledgeEntry: () => AtAckEntry?.Invoke());
            E = new WatchEngine(O, now);
            E.Load();
            foreach (var p in Places) Assert.Equal(AddPlaceResult.Added, E.AddPlace(p));
            E.RunStartupInspection();
        }

        public Gate NewGate() { var g = new Gate(); lock (_gates) _gates.Add(g); return g; }
        public Task Run(Action a) { var t = Task.Run(a); lock (_gates) _tasks.Add(t); return t; }

        public void Dispose()
        {
            Gate[] gs; Task[] ts;
            lock (_gates) { gs = _gates.ToArray(); ts = _tasks.ToArray(); }
            foreach (var g in gs) g.Open();
            foreach (var t in ts) { try { t.Wait(20000); } catch (AggregateException) { } }
            bool quiet = Wait.Until(() => E.QuietForTest(rearm: true), 20000);
            if (quiet) { E.Dispose(); T.Dispose(); }   // an engine that is not quiet is not disposed under a handling that still runs (the folder is left in the temp directory)
            NotRecovered = !quiet;
            Assert.True(quiet, "the engine did not become quiet after every mark was opened");
            Assert.DoesNotContain(gs, g => g.TimedOut);
        }
    }

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());
    private static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static PlaceState StateOf(WatchEngine e, string place) => e.BuildStatus("t", DateTimeOffset.Now).Places.Single(p => Same(p.Path, place)).State;

    private static PlaceRuntime PlaceOf(WatchEngine e, string place)
    {
        var places = (IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        foreach (PlaceRuntime p in places) if (Same(p.Path, place)) return p;
        throw new InvalidOperationException("no such place");
    }

    private static string HeadRel(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return l.Ledger!.Entries.Where(x => x.Kind == DecoyKind.HeadFile).ElementAt(n).Rel;
    }

    /// <summary>A ring made by hand in the watch of the place (the same as a touch of the decoy would make). Returns when the engine's handling of it has returned (call it on a task when a mark holds it).</summary>
    private static void Ring(Fx f, string place, int n = 0)
    {
        string rel = HeadRel(f.O, place, n);
        long ts = Stopwatch.GetTimestamp();
        PlaceOf(f.E, place).Watch!.Note(RingSource.Change, rel, ts, null, new DecoyChange(rel, null, ChangeKind.Changed, ts), null);
    }

    /// <summary>A ring in the place, and the engine quiet again (the place is P6, the ring was answered).</summary>
    private static void RingAndSettle(Fx f, string place)
    {
        Ring(f, place);
        Assert.True(Wait.Until(() => StateOf(f.E, place) == PlaceState.P6RangCleaning), "the place did not become P6: notes=" + string.Join(" | ", f.E.Notes));
        Assert.True(Wait.Until(() => f.E.QuietForTest(rearm: true), 20000), "the engine did not become quiet: notes=" + string.Join(" | ", f.E.Notes));
    }

    private static void AckAll(WatchEngine e)
    {
        foreach (var d in e.DetectionsAwaitingAck()) Assert.Equal(AcknowledgeKind.Acked, e.Acknowledge(d.Id, d.Mark));
    }

    private static StopOutcome NeedsAck(AckReason why, params StoppedParty[] parties) => new(AttributionKind.Unknown, "r", parties, AckReasons: why);

    // ---- finding 1: the table = answer (no source / the source did not start / the answer threw / the handling threw) x touch (a ring / touches that were not looked at) ----

    [Theory]
    [InlineData(false)]   // no source of the history was given: ETW is not running
    [InlineData(true)]    // the source was given and could not start
    public void N4f1_1_a_ring_with_no_working_source_is_a_detection_with_no_opponent_that_needs_the_acknowledgement(bool startFails)
    {
        using var f = new Fx(1, startFails ? new FakeSource { ThrowOnStart = true } : null);
        RingAndSettle(f, f.Places[0]);

        var det = Assert.Single(f.E.DetectionsAwaitingAck());
        Assert.Equal(0, det.PartyCount);
        Assert.Contains("主が分からない", det.Reasons);
        var rep = f.E.Resolve(ResolveAction.Unfreeze);   // nobody to settle: the password alone used to be enough
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.False(rep.Busy);
        Assert.Single(rep.AwaitingAck!);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(f.E, f.Places[0]));

        Assert.Equal(AcknowledgeKind.Acked, f.E.Acknowledge(det.Id, det.Mark));
        var rep2 = f.E.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep2.PlacesReplaced);
        Assert.Null(rep2.AwaitingAck);
    }

    [Fact]
    public void N4f1_1_a_ring_whose_answer_threw_is_a_detection_that_needs_the_acknowledgement_also_when_the_source_works()
    {
        bool armed = false;
        // the clock is read inside the answer (RingTime, in the arguments of the answer): it throws there, ONCE (the record of the ring reads RingTime again after the answer: that read must work, or the outer catch would be taken too)
        Func<DateTimeOffset> now = () =>
        {
            if (armed && new StackTrace().ToString().Contains("RingTime")) { armed = false; throw new InvalidOperationException("the clock failed (test)"); }
            return DateTimeOffset.Now;
        };
        using var f = new Fx(1, new FakeSource(), now);
        armed = true;
        RingAndSettle(f, f.Places[0]);

        Assert.Contains(f.E.Notes, n => n.Contains("attributing / stopping failed"));   // the inner catch of the ring's answer, not the outer one
        Assert.DoesNotContain(f.E.Notes, n => n.Contains("handling a ring failed"));
        var det = Assert.Single(f.E.DetectionsAwaitingAck());
        Assert.Contains("主が分からない", det.Reasons);
        Assert.Equal(0, f.E.Resolve(ResolveAction.Unfreeze).PlacesReplaced);
    }

    [Fact]
    public void N4f1_1_a_ring_whose_handling_threw_before_any_answer_is_a_detection_that_needs_the_acknowledgement()
    {
        using var f = new Fx(1, new FakeSource());
        f.Episode = ep => throw new InvalidOperationException("the mark threw (test)");   // thrown at the first line of the handling: the outer catch is the only exit
        Ring(f, f.Places[0]);
        Assert.True(Wait.Until(() => f.E.QuietForTest(rearm: true), 20000));
        Assert.Contains(f.E.Notes, n => n.Contains("handling a ring failed"));
        Assert.Single(f.E.DetectionsAwaitingAck());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N4f1_1_touches_that_were_not_looked_at_add_their_reason_to_the_detection_when_no_answer_could_be_given(bool startFails)
    {
        using var f = new Fx(1, startFails ? new FakeSource { ThrowOnStart = true } : null, realPendingLimit: 0);   // every touch that comes while answering is only counted (not looked at)
        string place = f.Places[0];
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        RingAndSettle(f, place);
        AckAll(f.E);
        Assert.Empty(f.E.DetectionsAwaitingAck());   // the acknowledgement of the ring's class stands

        File.Delete(real);   // an ordinary file deleted while the place is P6: counted, not looked at
        Assert.True(Wait.Until(() => f.E.DetectionsAwaitingAck().Count == 1, 20000), "the touch that was not looked at did not put its reason in the detection: notes=" + string.Join(" | ", f.E.Notes));
        Assert.Contains("見えていない通知がある", f.E.DetectionsAwaitingAck()[0].Reasons);
        Assert.True(Wait.Until(() => f.E.QuietForTest(rearm: true), 20000));
        Assert.Equal(0, f.E.Resolve(ResolveAction.Terminate).PlacesReplaced);
    }

    // ---- finding 3: the table = where the detection being judged is (this place / another place) x its stage (K1 a ring made and not yet handled, K2 the ring being judged, K3 a deletion received and not handed over, K4 a follow-up answer running).
    // (registered = the acknowledgement is in the list: finding 7 below). The stage in THIS place is the R28 tests' (N28Stage1Tests T28-1..4); here it is in the OTHER place, begun at the mark after the first check of the clean-up. ----

    [Theory]
    [InlineData("K1")]
    [InlineData("K2")]
    [InlineData("K3")]
    [InlineData("K4")]
    public void N4f1_3_a_detection_being_judged_in_another_place_keeps_the_first_place_from_being_let_go(string stage)
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);
        string realB = Path.Combine(b, "zz_real_report.txt");
        File.WriteAllText(realB, "data");
        if (stage is "K3" or "K4") RingAndSettle(f, b);   // the deletion of an ordinary file is a touch only in a place that has rung
        AckAll(f.E);
        var wa = PlaceOf(f.E, a).Watch;
        Assert.NotNull(wa);

        var gate = f.NewGate();
        bool armed = false;
        switch (stage)
        {
            case "K1": f.AfterRing = (pl, ep) => { if (armed && Same(pl, b)) { armed = false; gate.Hit(); } }; break;
            case "K2": f.Episode = ep => { if (armed) { armed = false; gate.Hit(); } }; break;
            case "K3": f.AfterRealDelete = (pl, c) => { if (armed && Same(pl, b)) { armed = false; gate.Hit(); } }; break;
            case "K4": f.AnswerAt = (pl, rels) => { if (armed && Same(pl, b)) { armed = false; gate.Hit(); } }; break;
        }
        f.BeforeSeal = () =>
        {
            f.BeforeSeal = null;   // once
            armed = true;
            if (stage is "K1" or "K2") f.Run(() => Ring(f, b)); else File.Delete(realB);
            Assert.True(gate.Reached.Wait(15000), "the stage " + stage + " was not reached in the other place: notes=" + string.Join(" | ", f.E.Notes));
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);   // the first check passes (nothing is in hand yet); the detection then comes in, in the other place, before the watch of the first place is let go

        Assert.True(rep.Busy, "the clean-up said not busy with a detection being judged in the other place (" + stage + ")");
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(f.E, a));
        Assert.Same(wa, PlaceOf(f.E, a).Watch);   // the watch of the first place was not let go
        gate.Open();
    }

    // ---- finding 5: the early Busy answer lists the detections that wait for an acknowledgement ----

    [Fact]
    public void N4f1_5_a_clean_up_asked_while_a_ring_is_being_judged_still_lists_the_detections_that_wait_for_an_acknowledgement()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]);   // a detection that waits (no source: the owner is not known), not acknowledged
        var waiting = Assert.Single(f.E.DetectionsAwaitingAck());
        var gate = f.NewGate();
        bool armed = true;
        f.Episode = ep => { if (armed) { armed = false; gate.Hit(); } };
        f.Run(() => Ring(f, f.Places[1]));
        Assert.True(gate.Reached.Wait(15000), "the ring was not reached");

        var rep = f.E.Resolve(ResolveAction.Terminate);   // the first Busy return: a ring is being judged

        Assert.True(rep.Busy);
        Assert.Equal(waiting.Id, Assert.Single(rep.AwaitingAck!).Id);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Equal(AdminResult.Incomplete, answer.Result);
        Assert.Equal(waiting.Id, Assert.Single(answer.Detections!).Id);   // it goes through the pipe's answer
        Assert.Contains("承知が済んでいない検知が 1 件", answer.Message);
        gate.Open();
    }

    // ---- finding 6: a refusal carries the list it was decided against ----
    // table: the refusal (a mark that is not the detection's now / a number that is not there) x what changes at the entry of the engine's Acknowledge (an opponent is added / a detection comes in)

    private static AdminCommands CommandsOf(Fx f) => new(new PasswordStore(f.O.PasswordFile, () => new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero), 1000).Also(p => Assert.Equal(PasswordSetResult.Set, p.Set(AdminHarness.Pw))), f.E);

    [Fact]
    public void N4f1_6_a_refused_mark_carries_the_list_as_of_the_decision_not_the_list_before_it()
    {
        using var f = new Fx(1);
        var cmds = CommandsOf(f);
        f.E.Absorb(NeedsAck(AckReason.MainUnknown, new StoppedParty("g.exe", 0x7FFFFFE1, DateTimeOffset.UtcNow, "主", false)));
        var seen = Assert.Single(f.E.DetectionsAwaitingAck());   // what the person looked at
        f.AtAckEntry = () => { f.AtAckEntry = null; f.E.Absorb(NeedsAck(AckReason.MainUnknown, new StoppedParty("h.exe", 0x7FFFFFE2, DateTimeOffset.UtcNow, "主", false))); };   // another opponent comes in just before the decision

        var r = cmds.Handle(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: seen.Id, Mark: seen.Mark));

        Assert.Equal(AdminResult.Refused, r.Result);
        var told = Assert.Single(r.Detections!);
        Assert.NotEqual(seen.Mark, told.Mark);              // the mark it was refused against, not the one the person looked at
        Assert.Equal(2, told.PartyCount);
        Assert.Equal(f.E.DetectionsAwaitingAck()[0].Mark, told.Mark);
    }

    [Fact]
    public void N4f1_6_a_refusal_for_a_number_that_is_not_there_carries_the_list_as_of_the_decision()
    {
        using var f = new Fx(1);
        var cmds = CommandsOf(f);
        Assert.Empty(f.E.DetectionsAwaitingAck());
        f.AtAckEntry = () => { f.AtAckEntry = null; f.E.Absorb(NeedsAck(AckReason.MainUnknown)); };   // a detection comes in just before the decision

        var r = cmds.Handle(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: 99, Mark: "x"));

        Assert.Equal(AdminResult.Refused, r.Result);
        Assert.Single(r.Detections!);   // the list of the decision (one detection waits now), not "none" as before the entry
    }

    // ---- finding 7: stopped for the acknowledgement alone is said as that ----
    // table: places cleaned before the stop (none / one) x what holds the place that is not (the acknowledgement alone / an opponent or a detection in hand: the early Busy and the finding 3 rows above)

    [Fact]
    public void N4f1_7_a_clean_up_held_by_the_acknowledgement_alone_says_so()
    {
        using var f = new Fx(1);
        RingAndSettle(f, f.Places[0]);
        AckAll(f.E);
        f.BeforeSeal = () => f.E.Absorb(NeedsAck(AckReason.UnseenTouches));   // after the check: a detection of ANOTHER class (the one acknowledged is not it) comes in

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy); Assert.True(rep.BusyAckOnly);
        Assert.Equal(0, rep.PlacesReplaced);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.Equal(AdminResult.Incomplete, answer.Result);
        Assert.Contains("理由: 承知が要る", answer.Message);
        Assert.DoesNotContain("済んでいないプロセスがあるか", answer.Message);
        Assert.Single(answer.Detections!);
    }

    [Fact]
    public void N4f1_7_the_same_after_one_place_was_cleaned()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]); RingAndSettle(f, f.Places[1]);
        AckAll(f.E);
        string a = f.Places[0];
        f.AfterDetach = (pl, unstarted, result) => { if (Same(pl, a) && result == "Detached") { f.AfterDetach = null; f.E.Absorb(NeedsAck(AckReason.UnseenTouches)); } };   // the first place is let go, then the detection comes in

        var rep = f.E.Resolve(ResolveAction.Terminate);

        Assert.Equal(1, rep.PlacesReplaced);
        Assert.True(rep.Busy); Assert.True(rep.BusyAckOnly);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Contains("理由: 承知が要る", answer.Message);
        Assert.Contains("守る場所 1 か所を点検し直しました", answer.Message);
        Assert.DoesNotContain("済んでいないプロセスがあるか", answer.Message);
    }

    [Fact]
    public void N4f1_7_a_clean_up_held_by_something_other_than_the_acknowledgement_does_not_say_it_is_the_acknowledgement_alone()
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);
        AckAll(f.E);
        var gate = f.NewGate();
        bool armed = false;
        f.Episode = ep => { if (armed) { armed = false; gate.Hit(); } };
        f.BeforeSeal = () => { f.BeforeSeal = null; armed = true; f.Run(() => Ring(f, b)); Assert.True(gate.Reached.Wait(15000)); f.E.Absorb(NeedsAck(AckReason.UnseenTouches)); };   // a ring in hand AND an acknowledgement missing

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy);
        Assert.False(rep.BusyAckOnly);
        Assert.Contains("済んでいないプロセスがあるか", AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze).Message);
        gate.Open();
    }
}

internal static class AlsoExt
{
    public static T Also<T>(this T x, Action<T> act) { act(x); return x; }
}
