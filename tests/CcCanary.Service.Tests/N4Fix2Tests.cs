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
/// N4 first slice, fix 2, the Service tests of finding 1 and finding 3 (R2a). Finding 1: an answer that was taken (in the lists) is not handed back as "not looked at" when an exception comes after it (the
/// reverse direction), and touches that were only counted and whose answer threw are still a detection that needs an acknowledgement (the forward direction). Finding 3: a ring made (K1) or a deletion received (K3) in another place,
/// after the checks of the clean-up and before the first place's watch is sealed, is not missed.
/// The timing is made exact by the marks of EngineOptions (nothing waits on load). Test folders only; the only processes are the test's own children (AdminHarness).
/// </summary>
public class N4Fix2Tests
{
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
        public volatile Action<string, DecoyChange>? AfterRealDelete;
        public volatile Action<string, IReadOnlyList<string>>? AnswerAt;
        public volatile Action? AfterSealChecks;
        public volatile Action? BeforeSeal;
        public volatile Action<string, bool, string>? AfterDetach;
        private readonly List<Gate> _gates = new(); private readonly List<Task> _tasks = new();
        public bool NotRecovered;

        public Fx(int places, FakeSource? src = null, int? realPendingLimit = null)
        {
            Places = Enumerable.Range(0, places).Select(i => T.Sub("place" + (char)('A' + i))).ToArray();
            O = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1),
                Source: src, Exclusions: src is null ? null : Policy(), JobKillOnClose: src is not null, AttributionWait: src is null ? null : TimeSpan.FromMilliseconds(200), RealPendingLimit: realPendingLimit,
                AfterRingMade: (pl, ep) => AfterRing?.Invoke(pl, ep),
                AfterRealDeleteReceived: (pl, c) => AfterRealDelete?.Invoke(pl, c),
                OnAnswerAt: (pl, rels) => AnswerAt?.Invoke(pl, rels),
                AfterDetachTried: (pl, un, r) => AfterDetach?.Invoke(pl, un, r),
                BeforeFirstSeal: () => BeforeSeal?.Invoke(),
                AfterSealChecksRead: () => AfterSealChecks?.Invoke());
            E = new WatchEngine(O);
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
            if (quiet) { E.Dispose(); T.Dispose(); }   // an engine that is not quiet is not disposed under a handling that still runs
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

    // ---- finding 1, forward: the table = the answer to touches that were only counted (no source / the source did not start / a working source) x the answer threw (the mark throws at the entry of the answer) ----
    // The reason of the lost answer ("見えていない通知がある") must be in the detection, though the acknowledgement of the ring's class was written before.

    [Theory]
    [InlineData("none")]
    [InlineData("startfails")]
    [InlineData("working")]
    public void N4f2_1_touches_that_were_only_counted_and_whose_answer_threw_are_a_detection_that_needs_the_acknowledgement(string source)
    {
        FakeSource? src = source switch { "none" => null, "startfails" => new FakeSource { ThrowOnStart = true }, _ => new FakeSource() };
        using var f = new Fx(1, src, realPendingLimit: 0);   // every touch that comes while answering is only counted (nothing in hand but a count)
        string place = f.Places[0];
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        RingAndSettle(f, place);
        AckAll(f.E);
        Assert.Empty(f.E.DetectionsAwaitingAck());

        bool thrown = false;
        f.AnswerAt = (pl, rels) => { if (!thrown) { thrown = true; throw new InvalidOperationException("the answer failed (test)"); } };   // once: the answer to the counted touch
        File.Delete(real);

        Assert.True(Wait.Until(() => f.E.DetectionsAwaitingAck().Count == 1, 20000), "the counted touch whose answer threw is not a detection that waits: notes=" + string.Join(" | ", f.E.Notes));
        Assert.True(thrown);
        Assert.Contains("見えていない通知がある", f.E.DetectionsAwaitingAck()[0].Reasons);
        Assert.True(Wait.Until(() => f.E.QuietForTest(rearm: true), 20000));
        var rep = f.E.Resolve(ResolveAction.Terminate);
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.Single(rep.AwaitingAck!);
    }

    // ---- finding 1, reverse: an answer that is in the lists is not handed back as "not looked at" when an exception comes after it ----
    // table: where the exception comes (the ring's handling after its answer is in the lists / the answer to touches after a ring, after it is in the lists)

    [Fact]
    public void N4f2_1_a_ring_whose_answer_is_in_the_lists_is_not_a_second_detection_when_the_handling_throws_afterwards()
    {
        bool thrown = false;
        using var h = new AdminHarness(tweak: o => o with { AfterAbsorbed = () => { if (!thrown) { thrown = true; throw new InvalidOperationException("the record failed (test)"); } } });
        var sleeper = h.Kids.Sleeper();   // one living opponent that is named: the answer needs no acknowledgement
        h.RingWith(sleeper);

        Assert.True(thrown, "the mark did not run");
        Assert.True(Wait.Until(() => h.Engine.QuietForTest(rearm: true), 20000));
        Assert.Contains(h.Engine.Notes, n => n.Contains("attributing / stopping failed"));   // the inner catch of the ring's answer was the exit
        Assert.Empty(h.Engine.DetectionsAwaitingAck());   // it was answered: no "owner is not known" added for it
        Assert.Single(h.Status().Stopped!);
    }

    [Fact]
    public void N4f2_1_touches_whose_answer_is_in_the_lists_are_not_handed_back_as_not_looked_at_when_the_handling_throws_afterwards()
    {
        bool armed = false, thrown = false;
        using var h = new AdminHarness(tweak: o => o with { AfterAnswerTaken = p => { if (armed && !thrown) { thrown = true; throw new InvalidOperationException("the record failed (test)"); } } });
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.True(Wait.Until(() => h.Engine.QuietForTest(rearm: true), 20000));
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        string real = Path.Combine(h.Place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        armed = true;
        h.Src.Emit(new FileOpen(sleeper.Id, null, real, DateTimeOffset.UtcNow, FileOpKind.Delete));
        Assert.True(h.Kids.Delete(real).WaitForExit(15000));

        Assert.True(Wait.Until(() => thrown, 20000), "the answer to the deletion did not reach the mark");
        Assert.True(Wait.Until(() => h.Engine.QuietForTest(rearm: true), 20000));
        Assert.Contains(h.Engine.Notes, n => n.Contains("failed after the answer was taken"));
        Assert.Empty(h.Engine.DetectionsAwaitingAck());   // not asked again with "touches not looked at": no reason the answer did not have
    }

    // ---- finding 3: the table = where the detection comes (the place being let go / another place) x what it is (K1 a ring made / K3 a deletion received) x when it comes
    // (before the checks: the early Busy, N4f1_3 / after the checks and before the seal: here / after the seal: here). K2 and K4 need _state and cannot come in between: read, not tested. ----

    [Theory]
    [InlineData("other-K1")]
    [InlineData("other-K3")]
    [InlineData("own-K1")]
    [InlineData("own-K3")]
    public void N4f2_3_a_ring_or_a_deletion_that_comes_after_the_checks_and_before_the_seal_keeps_the_place_from_being_let_go(string where)
    {
        bool other = where.StartsWith("other"), k3 = where.EndsWith("K3");
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1], target = other ? b : a;
        RingAndSettle(f, a);
        if (k3 && other) RingAndSettle(f, b);   // the deletion of an ordinary file is a touch only in a place that has rung
        string realTarget = Path.Combine(target, "zz_real_report.txt");
        File.WriteAllText(realTarget, "data");
        AckAll(f.E);
        var wa = PlaceOf(f.E, a).Watch;
        Assert.NotNull(wa);

        var gate = f.NewGate();
        bool armed = false;
        f.AfterRing = (pl, ep) => { if (armed && Same(pl, target)) { armed = false; gate.Hit(); } };
        f.AfterRealDelete = (pl, c) => { if (armed && Same(pl, target)) { armed = false; gate.Hit(); } };
        f.AfterSealChecks = () =>
        {
            f.AfterSealChecks = null;   // once: the first place's checks have all passed (nothing is in hand yet), the seal is next
            armed = true;
            if (k3) File.Delete(realTarget); else f.Run(() => Ring(f, target, other ? 0 : 1));
            Assert.True(gate.Reached.Wait(15000), where + " was not reached: notes=" + string.Join(" | ", f.E.Notes));
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy, "the clean-up let the place go with a detection in hand that came after its checks (" + where + ")");
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(ResolveBlock.InHand, rep.Why & ResolveBlock.InHand);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(f.E, a));
        Assert.Same(wa, PlaceOf(f.E, a).Watch);   // the watch of the first place was not let go
        gate.Open();
    }

    [Fact]
    public void N4f2_3_a_ring_that_comes_in_another_place_after_the_first_place_was_let_go_is_met_by_the_next_clean_up_and_does_not_undo_this_one()
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);
        AckAll(f.E);
        var gate = f.NewGate();
        bool armed = false;
        f.AfterRing = (pl, ep) => { if (armed && Same(pl, b)) { armed = false; gate.Hit(); } };
        f.AfterDetach = (pl, unstarted, result) =>
        {
            if (!Same(pl, a) || result != "Detached") return;
            f.AfterDetach = null; armed = true;
            f.Run(() => Ring(f, b));
            Assert.True(gate.Reached.Wait(15000), "the ring in the other place was not reached");
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.Equal(1, rep.PlacesReplaced);   // the seal was already set when it came: the clean-up of this place stands
        Assert.False(rep.Busy);
        Assert.NotEqual(PlaceState.P6RangCleaning, StateOf(f.E, a));
        gate.Open();
    }

    // ---- the added finding (ETW stopped after the start): the table = (asked before the answer, asked after it) x the source (none / reads / says ended / throws when asked) ----

    private static StopOutcome NeedsAck(AckReason why) => new(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: why);

    private static StopOutcome AnswerRaw(WatchEngine e, Func<StopOutcome> respond) =>
        (StopOutcome)typeof(WatchEngine).GetMethod("AnswerWithSourceState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(e, new object[] { new (string Path, DateTimeOffset Time)[0], (Func<bool, StopOutcome>)(_ => respond()) })!;

    /// <summary>N4 fix 4: the reasons as they stand where the answer is put in the lists (the reading after the answer is made there: EffectiveAckReasons).</summary>
    private static StopOutcome AnswerWith(WatchEngine e, Func<StopOutcome> respond) { var o = AnswerRaw(e, respond); return o with { AckReasons = e.EffectiveAckReasons(o) }; }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void N4f2_etw_a_source_that_stopped_reading_before_or_after_the_answer_adds_the_reason_the_owner_is_not_known(bool endedBefore, bool endedAfter, bool expectReason)
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        int asks = 0;
        src.EndedWhyFunc = () => ++asks == 1 ? (endedBefore ? "reader ended" : null) : (endedAfter ? "reader ended" : null);   // the first ask is before the answer, the second after it
        var o = AnswerWith(f.E, () => NeedsAck(AckReason.None));
        Assert.Equal(expectReason ? AckReason.MainUnknown : AckReason.None, o.AckReasons);
        Assert.Equal(endedBefore ? 1 : 2, asks);   // the one after the answer is asked unless the one before already said ended (either is enough)
    }

    [Fact]
    public void N4f2_etw_a_source_that_throws_when_asked_is_taken_as_not_reading_and_the_reasons_already_there_are_kept()
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        src.EndedWhyFunc = () => throw new InvalidOperationException("the source failed (test)");
        var o = AnswerWith(f.E, () => NeedsAck(AckReason.UnseenTouches));
        Assert.Equal(AckReason.MainUnknown | AckReason.UnseenTouches, o.AckReasons);
    }

    [Fact]
    public void N4f2_etw_with_no_source_nothing_is_added()
    {
        using var f = new Fx(1);
        Assert.Equal(AckReason.None, AnswerWith(f.E, () => NeedsAck(AckReason.None)).AckReasons);
    }

    [Fact]
    public void N4f2_etw_a_ring_whose_owner_was_named_while_the_reader_had_ended_is_a_detection_that_needs_the_acknowledgement()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();   // one living opponent that is named: without the ended reader the answer needs no acknowledgement (the reverse test above)
        h.Src.EndedWhyValue = "the reader ended after the start (test)";
        h.RingWith(sleeper);
        Assert.True(Wait.Until(() => h.Engine.QuietForTest(rearm: true), 20000));
        var det = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Contains("主が分からない", det.Reasons);
    }

    // ---- finding 6: a refusal for the shape of the request, after the password, carries the list as of the refusal ----
    // table: the shape (no number / no mark / an empty mark) x a detection waits (yes / no); and a wrong password with a wrong shape (the password is first: no list)

    private static AdminCommands CommandsOf(Fx f) => new(new PasswordStore(f.O.PasswordFile, () => new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero), 1000).Also(p => Assert.Equal(PasswordSetResult.Set, p.Set(AdminHarness.Pw))), f.E);

    [Theory]
    [InlineData("nonumber", true)]
    [InlineData("nomark", true)]
    [InlineData("emptymark", true)]
    [InlineData("nonumber", false)]
    [InlineData("nomark", false)]
    [InlineData("emptymark", false)]
    public void N4f2_6_a_refusal_for_the_shape_of_the_request_carries_the_list_of_the_detections_that_wait(string shape, bool waiting)
    {
        using var f = new Fx(1);
        var cmds = CommandsOf(f);
        if (waiting) { RingAndSettle(f, f.Places[0]); Assert.Single(f.E.DetectionsAwaitingAck()); }
        var req = shape switch
        {
            "nonumber" => new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: null, Mark: "x"),
            "nomark" => new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: 1, Mark: null),
            _ => new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: 1, Mark: ""),
        };
        var r = cmds.Handle(req);
        Assert.Equal(AdminResult.BadRequest, r.Result);
        if (waiting) Assert.Equal(f.E.DetectionsAwaitingAck()[0].Id, Assert.Single(r.Detections!).Id);
        else Assert.Null(r.Detections);
    }

    [Fact]
    public void N4f2_6_a_wrong_password_with_a_wrong_shape_is_refused_for_the_password_and_carries_no_list()
    {
        using var f = new Fx(1);
        var cmds = CommandsOf(f);
        RingAndSettle(f, f.Places[0]);
        var r = cmds.Handle(new AdminRequest(AdminProtocol.AcknowledgeKind, "not-the-password", DetectionId: null, Mark: null));
        Assert.Equal(AdminResult.WrongPassword, r.Result);
        Assert.Null(r.Detections);
    }

    // ---- finding 7: the words and the list say what the stop was (the reasons together, not "the acknowledgement alone" when something else held) ----
    // table: (the acknowledgement's reason: owner not known / notices not seen / both) x (what else held: nothing / a detection in hand / an opponent) x (places cleaned before: none / one) x (a report that carries no Why: the older words)

    private static DetectionAckInfo Ack(string reasons) => new(1, "m", reasons, 0);

    public static IEnumerable<object[]> WordsRows()
    {
        yield return new object[] { "owner only", Ack("主が分からない"), 0, 0, ResolveBlock.AckMissing, new[] { "理由: 承知が要る", "囮に触ったプロセスが分かっていないため" }, new[] { "済んでいないプロセスがあるか", "見えていない通知があるため" } };
        yield return new object[] { "unseen only", Ack("見えていない通知がある"), 0, 0, ResolveBlock.AckMissing, new[] { "理由: 承知が要る", "見えていない通知があるため" }, new[] { "囮に触ったプロセスが分かっていない", "済んでいないプロセスがあるか" } };
        yield return new object[] { "both", Ack("主が分からない・見えていない通知がある"), 0, 0, ResolveBlock.AckMissing, new[] { "理由: 承知が要る", "囮に触ったプロセスが分かっていないか、見えていない通知があるため" }, new[] { "済んでいないプロセスがあるか" } };
        yield return new object[] { "unseen + in hand", Ack("見えていない通知がある"), 0, 0, ResolveBlock.AckMissing | ResolveBlock.InHand, new[] { "済んでいないプロセスがあるか", "承知が済んでいない検知が 1 件", "見えていない通知があるため" }, new[] { "理由: 承知が要る", "囮に触ったプロセスが分かっていない" } };
        yield return new object[] { "owner + opponents", Ack("主が分からない"), 1, 0, ResolveBlock.AckMissing | ResolveBlock.Opponents, new[] { "済んでいないプロセスがあるか", "承知が済んでいない検知が 1 件", "囮に触ったプロセスが分かっていないため" }, new[] { "理由: 承知が要る" } };
        yield return new object[] { "unseen only after one place", Ack("見えていない通知がある"), 0, 1, ResolveBlock.AckMissing, new[] { "理由: 承知が要る", "守る場所 1 か所を点検し直しました", "見えていない通知があるため" }, new[] { "済んでいないプロセスがあるか" } };
        yield return new object[] { "a report with no Why", Ack("見えていない通知がある"), 0, 0, ResolveBlock.None, new[] { "済んでいないプロセスがあるか", "承知が済んでいない検知が 1 件" }, new[] { "理由: 承知が要る" } };
    }

    [Theory]
    [MemberData(nameof(WordsRows))]
    public void N4f2_7_the_words_say_what_held_the_clean_up_and_the_reason_of_the_detection(string row, DetectionAckInfo ack, int remaining, int replaced, ResolveBlock why, string[] mustSay, string[] mustNotSay)
    {
        var rep = new ResolveReport(ResolveAction.Unfreeze, 0, remaining, replaced, true, 0, new[] { ack }, BusyAckOnly: why == ResolveBlock.AckMissing, Why: why);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.Equal(AdminResult.Incomplete, answer.Result);
        foreach (var s in mustSay) Assert.True(answer.Message.Contains(s), row + ": the words do not say '" + s + "': " + answer.Message);
        foreach (var s in mustNotSay) Assert.False(answer.Message.Contains(s), row + ": the words say '" + s + "': " + answer.Message);
        Assert.Single(answer.Detections!);
    }

    [Fact]
    public void N4f2_7_an_acknowledgement_missing_with_a_ring_of_the_places_own_watch_open_is_not_said_to_be_the_acknowledgement_alone()
    {
        using var f = new Fx(1);
        string a = f.Places[0];
        RingAndSettle(f, a);
        AckAll(f.E);
        var gate = f.NewGate();
        bool armed = false;
        f.AfterRing = (pl, ep) => { if (armed && Same(pl, a)) { armed = false; gate.Hit(); } };
        f.BeforeSeal = () =>
        {
            f.BeforeSeal = null; armed = true;
            f.Run(() => Ring(f, a, 1));   // the place's own watch: a second decoy rung (K1), held at the mark
            Assert.True(gate.Reached.Wait(15000), "the ring was not reached");
            f.E.Absorb(NeedsAck(AckReason.UnseenTouches));
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy);
        Assert.False(rep.BusyAckOnly);
        Assert.Equal(ResolveBlock.InHand | ResolveBlock.AckMissing, rep.Why);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.Contains("済んでいないプロセスがあるか", answer.Message);
        Assert.DoesNotContain("理由: 承知が要る", answer.Message);
        gate.Open();
    }

    [Fact]
    public void N4f2_7_a_detection_that_waits_and_a_ring_open_in_another_place_is_not_said_to_be_the_acknowledgement_alone()
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);   // no source: the owner is not known, not acknowledged
        var waiting = Assert.Single(f.E.DetectionsAwaitingAck());
        var gate = f.NewGate();
        bool armed = true;
        f.AfterRing = (pl, ep) => { if (armed && Same(pl, b)) { armed = false; gate.Hit(); } };
        f.Run(() => Ring(f, b));
        Assert.True(gate.Reached.Wait(15000), "the ring in the other place was not reached");

        var rep = f.E.Resolve(ResolveAction.Terminate);

        Assert.True(rep.Busy);
        Assert.False(rep.BusyAckOnly);
        Assert.Equal(waiting.Id, Assert.Single(rep.AwaitingAck!).Id);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.DoesNotContain("理由: 承知が要る", answer.Message);
        Assert.Contains("承知が済んでいない検知が 1 件", answer.Message);
        gate.Open();
    }

    [Fact]
    public void N4f2_7_the_list_that_goes_with_a_stop_for_the_acknowledgement_is_the_one_at_the_stop_not_the_one_after_an_acknowledgement_written_since()
    {
        using var f = new Fx(2);
        string a = f.Places[0];
        RingAndSettle(f, f.Places[0]); RingAndSettle(f, f.Places[1]);
        AckAll(f.E);
        f.AfterDetach = (pl, unstarted, result) =>
        {
            if (result == "Detached") f.E.Absorb(NeedsAck(AckReason.UnseenTouches));   // the first place is let go, then a detection that needs the acknowledgement comes in
            else AckAll(f.E);                                                          // the second place was held by it; the person acknowledges after the stop
        };

        var rep = f.E.Resolve(ResolveAction.Terminate);

        Assert.Equal(1, rep.PlacesReplaced);
        Assert.True(rep.Busy); Assert.True(rep.BusyAckOnly);
        Assert.Empty(f.E.DetectionsAwaitingAck());   // acknowledged since
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Single(answer.Detections!);          // the list at the stop (the words say a detection needs it, so the list has it)
        Assert.Contains("理由: 承知が要る", answer.Message);
        Assert.Contains("見えていない通知があるため", answer.Message);
    }

    [Fact]
    public void N4f2_7_an_opponent_that_comes_in_after_the_stop_means_the_stop_was_not_the_acknowledgement_alone()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]); RingAndSettle(f, f.Places[1]);
        AckAll(f.E);
        f.AfterDetach = (pl, unstarted, result) =>
        {
            if (result == "Detached") f.E.Absorb(NeedsAck(AckReason.UnseenTouches));
            else f.E.Absorb(new StopOutcome(AttributionKind.Unknown, "r", new[] { new StoppedParty("g.exe", 0x7FFFFFE1, DateTimeOffset.UtcNow, "主", false) }, AckReasons: AckReason.MainUnknown));   // an opponent comes in after the stop
        };

        var rep = f.E.Resolve(ResolveAction.Terminate);

        Assert.Equal(1, rep.PlacesReplaced);
        Assert.True(rep.Busy);
        Assert.Equal(1, rep.Remaining);
        Assert.False(rep.BusyAckOnly);
        Assert.Contains("済んでいないプロセスがあるか", AdminCommands.SettleResponse(rep, ResolveAction.Terminate).Message);
    }
}
