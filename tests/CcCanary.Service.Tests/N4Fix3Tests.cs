using System.Collections;
using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Settings;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>
/// N4 first slice, fix 3. The timing is made exact by the marks of EngineOptions (nothing waits on load). Test folders only; the processes are the test's own children (AdminHarness).
/// Finding 2: ETW stopped and came back while an answer waited (the stretch the session was down in is registered meanwhile). Finding 3: the first Busy of Resolve reads a ring open / a deletion handed over in ANY place (K1, K3).
/// Finding 4: "the acknowledgement alone" is said only when nothing came into a watch after it was read as idle. Finding 6: the words for an owner that is known but ended with no origin known.
/// </summary>
public class N4Fix3Tests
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
        public volatile Action? AfterScan;
        public volatile Action<string>? AfterRead;   // N4 fix 4: after each watch is read as idle by a scan of every watch
        public int Settled;   // how many times Resolve got as far as settling the opponents (the early Busy stops before)
        private readonly List<Gate> _gates = new(); private readonly List<Task> _tasks = new();

        public Fx(int places, FakeSource? src = null)
        {
            Places = Enumerable.Range(0, places).Select(i => T.Sub("place" + (char)('A' + i))).ToArray();
            O = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1),
                Source: src, Exclusions: src is null ? null : Policy(), JobKillOnClose: src is not null, AttributionWait: src is null ? null : TimeSpan.FromMilliseconds(200),
                AfterRingMade: (pl, ep) => AfterRing?.Invoke(pl, ep),
                AfterRealDeleteReceived: (pl, c) => AfterRealDelete?.Invoke(pl, c),
                AfterSettle: () => Interlocked.Increment(ref Settled),
                AfterWatchesScanned: () => AfterScan?.Invoke(),
                AfterWatchRead: p => AfterRead?.Invoke(p));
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
            if (quiet) { E.Dispose(); T.Dispose(); }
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

    /// <summary>
    /// Brings a ring (K1) or a deletion (K3) into the target place's watch and holds it open at a mark. The target is the place that is cleaned up (own) or another one (other).
    /// Run it once the place(s) are in P6; returns when the detection is in the watch's hand.
    /// </summary>
    private static string Bring(Fx f, string where, string a, string b, Gate gate)
    {
        bool other = where.StartsWith("other"), k3 = where.EndsWith("K3");
        string target = other ? b : a;
        string real = Path.Combine(target, "zz_real_report.txt");
        bool armed = true;
        f.AfterRing = (pl, ep) => { if (armed && Same(pl, target)) { armed = false; gate.Hit(); } };
        f.AfterRealDelete = (pl, c) => { if (armed && Same(pl, target)) { armed = false; gate.Hit(); } };
        if (k3) File.Delete(real); else f.Run(() => Ring(f, target, other ? 0 : 1));
        Assert.True(gate.Reached.Wait(15000), where + " was not reached: notes=" + string.Join(" | ", f.E.Notes));
        return real;
    }

    private static void PrepareK3Target(string where, string a, string b)
    {
        string target = where.StartsWith("other") ? b : a;
        File.WriteAllText(Path.Combine(target, "zz_real_report.txt"), "data");
    }

    // ---- finding 3: the first Busy of Resolve. table: the place of the detection in hand (the place that is cleaned up / another) x (K1 a ring open / K3 a deletion being handed over) ----
    // Before the fix the first read was the count of rings and answers only: the opponents were operated on first and Busy came later. AfterSettle is reached only past the first read.

    [Theory]
    [InlineData("own-K1")]
    [InlineData("own-K3")]
    [InlineData("other-K1")]
    [InlineData("other-K3")]
    public void N4f3_3_a_ring_open_or_a_deletion_handed_over_in_any_place_is_busy_at_the_first_read_before_anything_is_done(string where)
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);
        if (where.StartsWith("other")) RingAndSettle(f, b);   // the deletion of an ordinary file is a touch only in a place that has rung
        PrepareK3Target(where, a, b);
        var gate = f.NewGate();
        Bring(f, where, a, b, gate);

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy, where);
        Assert.Equal(ResolveBlock.InHand, rep.Why & ResolveBlock.InHand);
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(0, Volatile.Read(ref f.Settled));   // it stopped at the first read: the opponents were not operated on
        gate.Open();
    }

    [Fact]
    public void N4f3_3_with_nothing_in_hand_in_any_watch_the_first_read_is_not_busy_and_the_clean_up_goes_on()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]);
        foreach (var d in f.E.DetectionsAwaitingAck()) Assert.Equal(AcknowledgeKind.Acked, f.E.Acknowledge(d.Id, d.Mark));

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.False(rep.Busy);
        Assert.Equal(1, rep.PlacesReplaced);
        Assert.Equal(1, Volatile.Read(ref f.Settled));
    }

    // ---- finding 4: "the acknowledgement alone". table: the place of the detection that comes in after the watches were read (own / other) x (K1 / K3) ----
    // The mark AfterWatchesScanned is called after every watch was read as idle and before the list that waits for an acknowledgement is read.

    [Theory]
    [InlineData("own-K1")]
    [InlineData("own-K3")]
    [InlineData("other-K1")]
    [InlineData("other-K3")]
    public void N4f3_4_a_ring_or_a_deletion_that_comes_into_a_watch_read_as_idle_is_not_the_acknowledgement_alone(string where)
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);   // no source: the owner is not known, not acknowledged: the list that waits is not empty
        if (where.StartsWith("other")) RingAndSettle(f, b);
        PrepareK3Target(where, a, b);
        var gate = f.NewGate();
        f.AfterScan = () => { f.AfterScan = null; Bring(f, where, a, b, gate); };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy, where + ": said as the acknowledgement alone with a detection in hand");
        Assert.False(rep.BusyAckOnly);
        Assert.Equal(ResolveBlock.AckMissing | ResolveBlock.InHand, rep.Why);
        Assert.NotNull(rep.AwaitingAck);
        Assert.Equal(0, rep.PlacesReplaced);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.DoesNotContain("理由: 承知が要る", answer.Message);   // not the words of the acknowledgement alone
        Assert.Contains("承知が済んでいない検知が", answer.Message);
        gate.Open();
    }

    [Fact]
    public void N4f3_4_with_nothing_coming_in_the_acknowledgement_alone_is_still_said_as_that()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]);
        Assert.Single(f.E.DetectionsAwaitingAck());

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.False(rep.Busy);
        Assert.Equal(ResolveBlock.AckMissing, rep.Why);
        Assert.Equal(0, rep.PlacesReplaced);
    }

    // ---- finding 2: the reader of the source stopped AND came back while the answer waited. table: (asked before: reading / ended) x (asked after: reading / ended) x (a stretch registered meanwhile: none / touches the times / far from them / already there before the answer / during the answer) ----
    // Expected from the design (D2, D5): the owner is not known when the reader was not reading at either ask, or a stretch the history may have lost events in, that touches the times of the answer, was registered after the answer began (the answer cannot have seen it).

    private static StopOutcome NeedsAck(AckReason why) => new(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: why);

    private static StopOutcome AnswerRaw(WatchEngine e, DateTimeOffset at, Func<StopOutcome> respond) =>
        (StopOutcome)typeof(WatchEngine).GetMethod("AnswerWithSourceState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(e, new object[] { new[] { ("C:\\guard\\a.dat", at) }, (Func<bool, StopOutcome>)(_ => respond()) })!;

    /// <summary>N4 fix 4: the reasons as they stand where the answer is put in the lists (the reading after the answer is made there: EffectiveAckReasons).</summary>
    private static StopOutcome AnswerWith(WatchEngine e, DateTimeOffset at, Func<StopOutcome> respond) { var o = AnswerRaw(e, at, respond); return o with { AckReasons = e.EffectiveAckReasons(o) }; }

    [Theory]
    [InlineData(false, false, "none", false)]
    [InlineData(true, false, "none", true)]
    [InlineData(false, true, "none", true)]
    [InlineData(true, true, "none", true)]
    [InlineData(false, false, "between", true)]     // the case that was missing: stopped and back between the two asks
    [InlineData(false, false, "during", true)]      // registered while the answer ran
    [InlineData(false, true, "between", true)]
    [InlineData(false, false, "far", false)]        // a stretch far from the times of the answer
    [InlineData(false, false, "already", false)]    // registered before the answer began: the answer sees it itself
    public void N4f3_2_a_stretch_registered_while_the_answer_waited_that_touches_its_times_is_an_owner_not_known(bool endedBefore, bool endedAfter, string loss, bool expectReason)
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        var at = DateTimeOffset.UtcNow;
        var near = new LostInterval(at - TimeSpan.FromMilliseconds(500), at + TimeSpan.FromMilliseconds(50));
        var far = new LostInterval(at - TimeSpan.FromMinutes(10), at - TimeSpan.FromMinutes(9));
        if (loss == "already") src.Emit(near);
        int asks = 0;
        src.EndedWhyFunc = () =>
        {
            int n = ++asks;
            if (n == 2 && loss == "between") src.Emit(near);   // after the answer was made, before the second ask is judged
            if (n == 2 && loss == "far") src.Emit(far);
            return n == 1 ? (endedBefore ? "reader ended" : null) : (endedAfter ? "reader ended" : null);
        };

        var o = AnswerWith(f.E, at, () => { if (loss == "during") src.Emit(near); return NeedsAck(AckReason.None); });

        Assert.Equal(expectReason ? AckReason.MainUnknown : AckReason.None, o.AckReasons);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N4f3_2_a_ring_answered_with_the_owner_named_while_the_session_stopped_and_came_back_is_a_detection_that_needs_the_acknowledgement(bool stretchRegistered)
    {
        // A ring made by hand (no real deletion follows, so no later answer reads the record again): the answer to it is the only one that could have seen the stretch.
        var src = new FakeSource();
        using var kids = new ChildSet();
        using var f = new Fx(1, src);
        string place = f.Places[0];
        var sleeper = kids.Sleeper();   // one living opponent that is named: without a stretch the answer needs no acknowledgement
        string decoy = Path.Combine(place, HeadRel(f.O, place, 0));
        src.Emit(new ProcessBirth(ProcessProbe.TryGetIdentity(sleeper.Id)!.Value, 1, "ping.exe", null, null));
        src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        int asks = 0;
        src.EndedWhyFunc = () =>
        {
            if (++asks == 2 && stretchRegistered) src.Emit(new LostInterval(DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10), DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10)));
            return null;   // reading at both asks
        };

        Ring(f, place);

        Assert.True(Wait.Until(() => StateOf(f.E, place) == PlaceState.P6RangCleaning), "the place did not become P6");
        Assert.True(Wait.Until(() => f.E.QuietForTest(rearm: true), 20000), "the engine did not become quiet: notes=" + string.Join(" | ", f.E.Notes));
        Assert.True(asks >= 2, "the answer did not ask twice");
        if (stretchRegistered) Assert.Contains("主が分からない", Assert.Single(f.E.DetectionsAwaitingAck()).Reasons);
        else Assert.Empty(f.E.DetectionsAwaitingAck());
    }

    // ---- finding 6: the words. table: the three reasons of AckLedger.Words (owner not known / owner known, ended, origin not known / notices not seen) in every non-empty subset (7 rows) ----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void N4f3_6_each_reason_of_the_detections_is_said_as_what_it_is_and_none_is_dropped(int bits)
    {
        var reason = (AckReason)bits;   // MainUnknown 1, UnseenTouches 2, MainEndedNoOrigin 4
        var because = AdminCommands.AckBecause(new[] { new DetectionAckInfo(1, "m", AckLedger.Words(reason), 0) });

        Assert.EndsWith("ため", because);
        Assert.Equal((reason & AckReason.MainUnknown) != 0, because.Contains("囮に触ったプロセスが分かっていない"));
        Assert.Equal((reason & AckReason.MainEndedNoOrigin) != 0, because.Contains("囮に触ったプロセスは分かっているが、その元が分かっていない"));
        Assert.Equal((reason & AckReason.UnseenTouches) != 0, because.Contains("見えていない通知がある"));
    }

    [Fact]
    public void N4f3_6_an_owner_known_that_ended_with_no_origin_known_is_not_said_to_be_an_owner_not_known_in_the_report()
    {
        var ack = new DetectionAckInfo(1, "m", AckLedger.Words(AckReason.MainEndedNoOrigin), 0);
        var rep = new ResolveReport(ResolveAction.Terminate, 0, 0, 0, true, 0, new[] { ack }, BusyAckOnly: true, Why: ResolveBlock.AckMissing);

        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);

        Assert.Contains("囮に触ったプロセスは分かっているが、その元が分かっていない", answer.Message);
        Assert.DoesNotContain("囮に触ったプロセスが分かっていない", answer.Message);
    }

    [Fact]
    public void N4f3_6_an_old_hand_made_reason_with_the_owner_not_known_keeps_the_words_of_before()
    {
        Assert.Equal("囮に触ったプロセスが分かっていないため", AdminCommands.AckBecause(new[] { new DetectionAckInfo(1, "m", "主が分からない", 0) }));
        Assert.Equal("見えていない通知があるため", AdminCommands.AckBecause(new[] { new DetectionAckInfo(1, "m", "見えていない通知がある", 0) }));
        Assert.Equal("囮に触ったプロセスが分かっていないか、見えていない通知があるため", AdminCommands.AckBecause(new[] { new DetectionAckInfo(1, "m", "主が分からない・見えていない通知がある", 0) }));
    }

    // ---- N4 fix 4. One form for every reading of this kind (the table of the report): the tally is read BEFORE, and read AGAIN in the section that decides. ----
    // Findings 5 and 6: the watches are read one by one, each under its own gate and let go; a ring or a deletion that comes into a watch read earlier (or into the last one read) moves the tally, and the scan says "in hand".
    // The mark AfterWatchRead is called right after a watch was read as idle, inside the scan. Table: the site (the first read of Resolve / the recheck before the acknowledgement alone is said) x where the detection comes in
    // (after the first watch was read -> into it / into the other; after the last one was read -> into the first / into the last) x (K1 / K3) = 16 rows. (The rows into a watch not read yet are the controls: they were caught before.)

    public static IEnumerable<object[]> ScanCases()
    {
        foreach (string site in new[] { "first", "recheck" })
            foreach (var (point, target) in new[] { (1, "A"), (1, "B"), (2, "A"), (2, "B") })
                foreach (string kind in new[] { "K1", "K3" })
                    yield return new object[] { site, point, target, kind };
    }

    [Theory]
    [MemberData(nameof(ScanCases))]
    public void N4f4_5_6_a_ring_or_a_deletion_that_comes_into_a_watch_while_the_watches_are_read_one_by_one_is_in_hand(string site, int point, string target, string kind)
    {
        using var f = new Fx(2);
        string a = f.Places[0], b = f.Places[1];
        RingAndSettle(f, a);
        RingAndSettle(f, b);   // both places in P6; no source: the owner is not known and not acknowledged, so the list that waits is not empty
        string where = (target == "A" ? "own-" : "other-") + kind;
        PrepareK3Target(where, a, b);
        var gate = f.NewGate();
        int reads = 0, at = (site == "first" ? 0 : 4) + point;   // each scan reads A then B: the first scan of Resolve is read 1 and 2, the second is 3 and 4, the recheck is 5 and 6
        f.AfterRead = _ => { if (++reads == at) { f.AfterRead = null; Bring(f, where, a, b, gate); } };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy, site + " " + point + " " + where + ": a detection that came in while the watches were read was not told");
        Assert.Equal(ResolveBlock.InHand, rep.Why & ResolveBlock.InHand);
        Assert.False(rep.BusyAckOnly);
        Assert.Equal(0, rep.PlacesReplaced);
        if (site == "first") Assert.Equal(0, Volatile.Read(ref f.Settled));   // it stopped at the first read: the opponents were not operated on
        else Assert.Equal(ResolveBlock.AckMissing | ResolveBlock.InHand, rep.Why);
        gate.Open();
    }

    [Fact]
    public void N4f4_5_6_the_clean_up_of_a_place_with_a_detection_in_hand_and_one_that_waits_for_an_acknowledgement_does_not_say_the_acknowledgement_alone()
    {
        // The scan of the clean-up (ReplaceAndInspect) reads the watches the same way: a ring that comes into the first watch after it was read, with an acknowledgement missing at the decision, is not "the acknowledgement alone".
        using var f = new Fx(1);   // one place: with two, the second place's own scan would add the reason (the first one's ring is still open) and hide the first one's words
        string a = f.Places[0], b = a;
        RingAndSettle(f, a);
        foreach (var d in f.E.DetectionsAwaitingAck()) Assert.Equal(AcknowledgeKind.Acked, f.E.Acknowledge(d.Id, d.Mark));   // every detection is acknowledged: the early returns of Resolve do not stop it
        var gate = f.NewGate();
        int reads = 0;
        f.AfterRead = _ =>
        {
            if (++reads != 3) return;   // the two scans of Resolve are reads 1 and 2; the clean-up of the place reads the third (the only watch, right after it was read as idle)
            f.AfterRead = null;
            Bring(f, "own-K1", a, b, gate);
            f.E.Absorb(NeedsAck(AckReason.UnseenTouches));   // a detection of another class that waits for an acknowledgement
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.True(rep.Busy);
        Assert.Equal(ResolveBlock.InHand, rep.Why & ResolveBlock.InHand);
        Assert.False(rep.BusyAckOnly, "said as the acknowledgement alone with a ring in hand");
        gate.Open();
    }

    // Finding 7: the words, the numbers and the list of "the acknowledgement alone" are read in the same section as the decision. An acknowledgement that was given after the first reading is not told as missing; nothing else in hand: the clean-up goes on.
    [Fact]
    public void N4f4_7_an_acknowledgement_given_after_the_first_reading_is_not_told_as_missing_and_the_clean_up_goes_on()
    {
        using var f = new Fx(2);
        RingAndSettle(f, f.Places[0]);
        RingAndSettle(f, f.Places[1]);
        Assert.NotEmpty(f.E.DetectionsAwaitingAck());
        int reads = 0;
        f.AfterRead = _ =>
        {
            if (++reads != 5) return;   // the recheck (the third scan)
            f.AfterRead = null;
            foreach (var d in f.E.DetectionsAwaitingAck()) f.E.Acknowledge(d.Id, d.Mark);   // between the first reading of the list and the decision
        };

        var rep = f.E.Resolve(ResolveAction.Unfreeze);

        Assert.False(rep.Busy);
        Assert.True(rep.PlacesReplaced > 0, "the stale list was told: the clean-up did not go on");
        Assert.Null(rep.AwaitingAck);
    }

    // Finding 3: the last reading of the history is made where the detection is put in the list (Absorb, in the same _state section). A stretch registered after the answer was made and before that is not missed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N4f4_3_a_stretch_registered_after_the_answer_and_before_it_is_put_in_the_list_makes_it_a_detection_that_needs_the_acknowledgement(bool registered)
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        var at = DateTimeOffset.UtcNow;
        var o = AnswerRaw(f.E, at, () => NeedsAck(AckReason.None));   // read before and after the answer: nothing yet
        if (registered) src.Emit(new LostInterval(at - TimeSpan.FromMilliseconds(500), at + TimeSpan.FromMilliseconds(50)));

        f.E.Absorb(o);

        if (registered) Assert.Contains("主が分からない", Assert.Single(f.E.DetectionsAwaitingAck()).Reasons);
        else Assert.Empty(f.E.DetectionsAwaitingAck());
    }

    // Finding 1: the stretch is tested in the window the answer's matching used, not in the settings of the moment of the later reading.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void N4f4_1_the_stretch_is_tested_in_the_window_the_answer_matched_with_even_when_the_settings_change_meanwhile(bool narrowedMeanwhile)
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        var at = DateTimeOffset.UtcNow;
        var o = AnswerRaw(f.E, at, () =>
        {
            src.Emit(new LostInterval(at - TimeSpan.FromMilliseconds(1500), at - TimeSpan.FromMilliseconds(1200)));   // touches the window of 2 s before the ring, not the one of 100 ms
            if (narrowedMeanwhile) Assert.Equal(WatchEngine.AttributionChange.Done, f.E.ChangeAttributionWindow(100, 100, 3000, out _));
            return NeedsAck(AckReason.None) with { Window = new AttributionSettings(2000, 100, 3000) };
        });

        Assert.Equal(AckReason.MainUnknown, f.E.EffectiveAckReasons(o));
    }

    // B45 (2): a stretch registered BEFORE the answer began (the matching reads it) is taken out by the retention while the answer is made (a newer stretch far from the window comes in). The answer's matching may have run without it:
    // the owner is not known when the stretch touched the window of the answer, and not when it did not.
    [Theory]
    [InlineData("touches", true)]
    [InlineData("far", false)]
    public void B452_A2_a_stretch_registered_before_the_answer_and_taken_out_by_the_retention_while_it_ran_is_an_owner_not_known_only_when_it_touched(string kind, bool expectReason)
    {
        var src = new FakeSource();
        using var f = new Fx(1, src);
        var at = DateTimeOffset.UtcNow;
        src.Emit(kind == "touches" ? new LostInterval(at - TimeSpan.FromMilliseconds(500), at + TimeSpan.FromMilliseconds(50)) : new LostInterval(at - TimeSpan.FromMinutes(10), at - TimeSpan.FromMinutes(9)));   // registered before the answer begins

        var o = AnswerWith(f.E, at, () => { src.Emit(new LostInterval(at + TimeSpan.FromSeconds(40), at + TimeSpan.FromSeconds(41))); return NeedsAck(AckReason.None); });   // far from the window; the first is older than the retention measured from it

        Assert.Equal(expectReason ? AckReason.MainUnknown : AckReason.None, o.AckReasons);
    }
}
