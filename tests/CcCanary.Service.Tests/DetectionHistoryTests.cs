using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

// 1.4: the detection records (one file per detection, a copy of what the service knows now). The test numbers are those of the plan (section 8).
// Every process here is started by the test itself; every folder is a temporary one.
[Collection("RealFreeze")]
public class DetectionHistoryTests
{
    private static readonly TimeSpan Manual = Timeout.InfiniteTimeSpan;

    private static AdminHarness Harness(Func<EngineOptions, EngineOptions>? tweak = null) =>
        new(tweak: o => { var x = o with { HistoryPeriod = Manual }; return tweak is null ? x : tweak(x); });

    private static string Dir(EngineOptions o) => Path.Combine(o.ConfigDir, "history");

    private static List<JsonNode> Records(EngineOptions o) => !Directory.Exists(Dir(o)) ? new()
        : Directory.GetFiles(Dir(o), "*Z-*.json").Select(f => Read(f)).OrderBy(Begun).ToList();

    // By the time in the record: the name has milliseconds only, and two made within one would come in the order of their random ids.
    private static DateTimeOffset Begun(JsonNode r) => (r["startedAt"] ?? r["resumedAt"])!.GetValue<DateTimeOffset>();

    private static JsonNode Read(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(fs)!;
    }

    private static JsonNode Tick(WatchEngine e, EngineOptions o) { e.HistoryTickForTest(); return Assert.Single(Records(o)); }

    private static JsonNode Ended(WatchEngine e, EngineOptions o)
    {
        Assert.True(Wait.Until(() => { e.HistoryTickForTest(); return Records(o).LastOrDefault()?["endedAt"] is not null; }), "no end: " + string.Join(" | ", Records(o).Select(r => r.ToJsonString())) + " notes=" + string.Join(" | ", e.Notes));
        return Records(o).Last();
    }

    private static JsonNode Party(JsonNode r) => Assert.Single(r["parties"]!.AsArray())!;
    private static string[] Strings(JsonNode r, string name) => r[name]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
    private static string[] Verdicts(JsonNode r) => r["verdicts"]!.AsArray().Select(x => x!["kind"]!.GetValue<string>()).ToArray();

    private static StopOutcome Outcome(AckReason ack = AckReason.None, params StoppedParty[] parties) => new(AttributionKind.Unique, "r", parties, AckReasons: ack);

    private static StoppedParty Row(ProcessIdentity id, bool frozen, string? note = null) => new("x.exe", id.Pid, DateTimeOffset.FromFileTime(id.StartFileTime), "主", frozen, note);

    private static string Head(AdminHarness h, int n) => RestartInP6Tests.Head(h.Opt, h.Place, n);

    private static void Ring(AdminHarness h, Process culprit, string decoy)
    {
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(culprit), 1, "ping.exe", null, null));
        h.Src.Emit(new FileOpen(culprit.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        h.Kids.Delete(decoy);
    }

    [Fact]
    public void T1_a_ring_then_end_leaves_one_record_with_an_end()
    {
        using var h = Harness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        var open = Tick(h.Engine, h.Opt);
        Assert.Null(open["endedAt"]);
        Assert.Null(open["resumedAt"]);
        Assert.NotNull(open["startedAt"]);
        Assert.Null(Party(open)["outcome"]);
        Assert.True(Party(open)["everFrozen"]!.GetValue<bool>());
        Assert.False(open["personActed"]!.GetValue<bool>());

        h.Engine.Resolve(ResolveAction.Terminate);
        var end = Ended(h.Engine, h.Opt);

        Assert.Single(Records(h.Opt));
        Assert.Equal(StoppedParty.ResolvedTerminated, Party(end)["outcome"]!.GetValue<string>());
        Assert.True(Party(end)["everFrozen"]!.GetValue<bool>());
        Assert.Equal(sleeper.Id, Party(end)["pid"]!.GetValue<int>());
        Assert.True(end["personActed"]!.GetValue<bool>());
        Assert.Equal(open["startedAt"]!.ToJsonString(), end["startedAt"]!.ToJsonString());
        Assert.Equal(new[] { h.Place }, Strings(end, "places"));
        Assert.Equal(new[] { "Unknown" }, Verdicts(end));   // the parent of the ping is not in the record: the chain is cut
        Assert.Equal(sleeper.Id, end["chains"]![0]![0]!["pid"]!.GetValue<int>());
    }

    [Fact]
    public void T2_unfreeze_then_frozen_again_is_one_party_with_no_outcome_in_between()
    {
        using var h = Harness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        var id = AdminHarness.Id(sleeper);
        h.Engine.Resolve(ResolveAction.Unfreeze);
        h.Engine.Absorb(Outcome(parties: Row(id, frozen: false, note: "n")));   // before the writer looked: the same detection
        var mid = Tick(h.Engine, h.Opt);
        Assert.Null(mid["endedAt"]);
        Assert.Null(Party(mid)["outcome"]);
        Assert.True(Party(mid)["everFrozen"]!.GetValue<bool>(), "was frozen once");

        h.Engine.Resolve(ResolveAction.Terminate);
        var end = Ended(h.Engine, h.Opt);
        Assert.Single(Records(h.Opt));
        Assert.Equal(StoppedParty.ResolvedTerminated, Party(end)["outcome"]!.GetValue<string>());
        Assert.True(Party(end)["everFrozen"]!.GetValue<bool>());
        Assert.Equal("主", Party(end)["role"]!.GetValue<string>());
    }

    [Fact]
    public void T2_the_outcomes_unfrozen_gone_left_running_and_acknowledged()
    {
        using var h = Harness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        h.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(StoppedParty.ResolvedUnfrozen, Party(Ended(h.Engine, h.Opt))["outcome"]!.GetValue<string>());

        var dead = h.Kids.Sleeper();
        var deadId = AdminHarness.Id(dead);
        dead.Kill();
        Assert.True(dead.WaitForExit(10000));
        h.Engine.Absorb(Outcome(parties: Row(deadId, frozen: false, note: "n")));
        h.Engine.Resolve(ResolveAction.Unfreeze);
        var gone = Ended(h.Engine, h.Opt);
        Assert.Equal(StoppedParty.ResolvedGone, Party(gone)["outcome"]!.GetValue<string>());
        Assert.False(gone["personActed"]!.GetValue<bool>(), "found gone is not a person's operation");

        var free = h.Kids.Sleeper();
        h.Engine.Absorb(Outcome(parties: Row(AdminHarness.Id(free), frozen: false, note: "n")));
        var first = h.Engine.Resolve(ResolveAction.Unfreeze);
        h.Engine.Resolve(ResolveAction.Unfreeze, first.UnstoppableMark);
        var left = Ended(h.Engine, h.Opt);
        Assert.Equal(StoppedParty.ResolvedWithoutStopping, Party(left)["outcome"]!.GetValue<string>());
        Assert.False(Party(left)["everFrozen"]!.GetValue<bool>());
        Assert.True(left["personActed"]!.GetValue<bool>());

        h.Engine.Absorb(Outcome(AckReason.MainUnknown));
        h.Engine.HistoryTickForTest();
        var waiting = Records(h.Opt).Last();
        Assert.True(waiting["awaitingAck"]!.GetValue<bool>());
        Assert.False(waiting["acknowledged"]!.GetValue<bool>());
        var d = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(AcknowledgeKind.Acked, h.Engine.Acknowledge(d.Id, d.Mark));
        var acked = Ended(h.Engine, h.Opt);
        Assert.True(acked["acknowledged"]!.GetValue<bool>());
        Assert.False(acked["awaitingAck"]!.GetValue<bool>());
        Assert.Equal(new[] { "Unknown" }, Verdicts(acked));
    }

    // ---- T3: where a detection begins ----

    [Fact]
    public void T3_two_places_at_once_are_one_record()
    {
        using var h = Harness();
        string second = h.T.Sub("place2");
        Assert.Equal(AddPlaceResult.Added, h.Engine.AddPlace(second));
        h.Engine.RunStartupInspection();
        h.Kids.Delete(Head(h, 0));
        h.Kids.Delete(RestartInP6Tests.Head(h.Opt, second, 0));
        Assert.True(Wait.Until(() => h.Status().Places.Count(p => p.State == PlaceState.P6RangCleaning) == 2 && !h.Engine.AnswersRunning));
        var r = Tick(h.Engine, h.Opt);
        Assert.Equal(new[] { h.Place, second }.OrderBy(x => x), Strings(r, "places").OrderBy(x => x));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T3_a_ring_with_no_answer_begins_a_record_from_nothing(bool throwBeforeTheState)
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual,
            OnEpisode: throwBeforeTheState ? _ => throw new InvalidOperationException("test") : null);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = new WatchEngine(o);
        e.Load();
        e.AddPlace(place);
        e.RunStartupInspection();
        kids.Delete(RestartInP6Tests.Head(o, place, 0));
        Assert.True(Wait.Until(() => e.DetectionsAwaitingAck().Count > 0 && !e.AnswersRunning));
        var r = Tick(e, o);
        Assert.Equal(new[] { place }, Strings(r, "places"));
        Assert.Equal(new[] { "Unknown" }, Verdicts(r));
        Assert.Null(r["endedAt"]);
    }

    // The same decoy again, an ordinary file, and touches that are only counted: each enters the open record, and each begins one by itself.
    [Theory]
    [InlineData("tail", false)]
    [InlineData("tail", true)]
    [InlineData("ordinary", false)]
    [InlineData("ordinary", true)]
    [InlineData("counted", true)]
    public void T3_a_touch_during_P6(string what, bool fromNothing)
    {
        int answers = 0;
        using var h = Harness(o => o with { AfterAnswerTaken = _ => Interlocked.Increment(ref answers), RealPendingLimit = what == "counted" ? 0 : null });
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        h.Engine.HistoryTickForTest();
        if (fromNothing) h.Engine.DropHistoryEpisodeForTest();
        int before = Volatile.Read(ref answers);
        string touched = what == "ordinary" ? Path.Combine(h.Place, "zz_real.txt") : decoy;
        File.WriteAllText(touched, "");
        File.Delete(touched);
        Assert.True(Wait.Until(() => Volatile.Read(ref answers) > before && !h.Engine.AnswersRunning), "not answered");
        h.Engine.HistoryTickForTest();
        var records = Records(h.Opt);
        Assert.Equal(fromNothing ? 2 : 1, records.Count);
        Assert.All(records, r => Assert.Equal(new[] { h.Place }, Strings(r, "places")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T3_the_outer_catch_of_the_answer_thread(bool fromNothing)
    {
        bool armed = false;
        AdminHarness? hr = null;
        using var h = Harness(o => o with
        {
            OnRealRound = _ =>
            {
                if (!armed) return;
                armed = false;
                if (fromNothing) hr!.Engine.DropHistoryEpisodeForTest();
                throw new InvalidOperationException("test");
            },
        });
        hr = h;
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        h.Engine.HistoryTickForTest();
        armed = true;
        string real = Path.Combine(h.Place, "zz_real.txt");
        File.WriteAllText(real, "");
        File.Delete(real);
        Assert.True(Wait.Until(() => h.Engine.DetectionsAwaitingAck().Count > 0 && !h.Engine.AnswersRunning), "the outer catch did not run");
        h.Engine.HistoryTickForTest();
        var records = Records(h.Opt);
        Assert.Equal(fromNothing ? 2 : 1, records.Count);
        var last = records.Single(r => r["awaitingAck"]!.GetValue<bool>());
        Assert.Contains("Unknown", Verdicts(last));
        Assert.Equal(new[] { h.Place }, Strings(last, "places"));
    }

    // ---- T4: what keeps a record open, one at a time ----

    private static object Field(object o, string name) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(o)!;
    private static void SetField(object o, string name, object value) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(o, value);

    private static void StaysOpenThenEnds(AdminHarness h, Action release)
    {
        h.Engine.HistoryTickForTest();
        h.Engine.HistoryTickForTest();
        Assert.Null(Assert.Single(Records(h.Opt))["endedAt"]);
        release();
        h.Engine.HistoryTickForTest();   // nothing in the record changed: it must end all the same
        Assert.NotNull(Assert.Single(Records(h.Opt))["endedAt"]);
    }

    [Theory]
    [InlineData("P6")]
    [InlineData("party")]
    [InlineData("judging")]
    [InlineData("ack")]
    public void T4_one_thing_alone_keeps_it_open(string what)
    {
        using var h = Harness();
        h.Engine.Absorb(what == "party" ? Outcome(parties: Row(new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc()), false, "n"))
            : Outcome(what == "ack" ? AckReason.MainUnknown : AckReason.None));
        var place = ((System.Collections.IList)Field(h.Engine, "_places"))[0]!;
        var state = place.GetType().GetProperty("State")!;
        if (what == "P6") state.SetValue(place, PlaceState.P6RangCleaning);
        if (what == "judging") SetField(h.Engine, "_ringsInFlight", 1);
        StaysOpenThenEnds(h, () =>
        {
            if (what == "P6") state.SetValue(place, PlaceState.P2Watching);
            if (what == "judging") SetField(h.Engine, "_ringsInFlight", 0);
            if (what == "party") ((System.Collections.IList)Field(h.Engine, "_stopped")).Clear();
            if (what == "ack")
            {
                var acks = Field(h.Engine, "_acks");
                var list = (System.Collections.IList)Field(acks, "_list");
                list.Clear();
            }
        });
    }

    [Fact]
    public void T4_a_ring_the_watch_still_holds_keeps_it_open()
    {
        var made = new ManualResetEventSlim(false);
        var go = new ManualResetEventSlim(false);
        using var h = Harness(o => o with { AfterRingMade = (_, _) => { made.Set(); go.Wait(30000); } });
        h.Engine.Absorb(Outcome());
        h.Kids.Delete(Head(h, 0));
        Assert.True(made.Wait(10000), "no ring");
        Assert.False(h.Engine.AnswersRunning);
        h.Engine.HistoryTickForTest();
        var held = Assert.Single(Records(h.Opt));
        go.Set();
        Assert.Null(held["endedAt"]);
    }

    // ---- T5 ----

    [Fact]
    public void T5_with_the_writer_held_two_detections_are_still_frozen()
    {
        var entered = new ManualResetEventSlim(false);
        var go = new ManualResetEventSlim(false);
        using var h = new AdminHarness(tweak: o => o with { HistoryPeriod = TimeSpan.FromMilliseconds(20), BeforeHistoryWrite = _ => { entered.Set(); go.Wait(60000); } });
        var one = h.Kids.Sleeper();
        var two = h.Kids.Sleeper();
        try
        {
            Ring(h, one, Head(h, 0));
            Assert.True(entered.Wait(10000), "the writer did not begin");
            Assert.True(Wait.Until(() => AdminHarness.IsFrozen(one)), "the first was not frozen");
            Ring(h, two, Head(h, 1));
            Assert.True(Wait.Until(() => AdminHarness.IsFrozen(two)), "the second was not frozen");
        }
        finally { go.Set(); }
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
        Assert.True(Wait.Until(() => Records(h.Opt).Count == 1 && Records(h.Opt)[0]["parties"]!.AsArray().Count == 2), "one record with both");
    }

    // ---- T6: a restart ----

    private sealed class Earlier : IDisposable
    {
        public readonly TempDir T = new();
        public readonly ChildSet Kids = new();
        public readonly string Place;
        public EngineOptions Opt;

        public Earlier()
        {
            var ping = Kids.Sleeper();
            var id = AdminHarness.Id(ping);
            var src = new FakeSource();
            Opt = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1), null, src,
                new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>()),
                JobKillOnClose: false, AttributionWait: TimeSpan.FromSeconds(3), MayFreeze: x => x == id, HistoryPeriod: Manual);
            Place = T.Sub("place");
            using var e = new WatchEngine(Opt);
            e.Load();
            e.AddPlace(Place);
            e.RunStartupInspection();
            string decoy = RestartInP6Tests.Head(Opt, Place, 0);
            src.Emit(new ProcessBirth(id, Environment.ProcessId, "ping.exe", null, null));
            src.Emit(new FileOpen(ping.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
            Kids.Delete(decoy);
            Assert.True(Wait.Until(() => RestartInP6Tests.RingLines(Opt).Length >= 1 && !e.AnswersRunning && !File.Exists(decoy)));
            Thread.Sleep(400);
        }

        public WatchEngine Restart()
        {
            Opt = Opt with { Source = new FakeSource() };
            var e = new WatchEngine(Opt);
            e.Load();
            return e;
        }

        public void Dispose() { Kids.Dispose(); T.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T6_after_a_restart_with_a_frozen_process_the_detection_goes_on_as_a_new_record(bool listOfPlacesBroken)
    {
        using var s = new Earlier();
        if (listOfPlacesBroken) File.WriteAllText(s.Opt.PlacesFile, "{ not a list");
        using var e = s.Restart();
        e.HistoryTickForTest();
        var records = Records(s.Opt);
        Assert.Equal(2, records.Count);
        var old = records.Single(r => r["startedAt"] is not null);
        var next = records.Single(r => r["resumedAt"] is not null);
        Assert.Null(old["endedAt"]);
        Assert.Null(next["startedAt"]);
        Assert.True(Party(next)["everFrozen"]!.GetValue<bool>());
        Assert.Null(Party(next)["outcome"]);
        Assert.Equal(listOfPlacesBroken ? Array.Empty<string>() : new[] { s.Place }, Strings(next, "places"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T6_a_restart_with_a_guarded_place_only(bool placeGone)
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        RestartInP6Tests.FirstRunEndsInP6(o, place, kids);
        if (placeGone) Directory.Move(place, place + "_moved");
        using var e = new WatchEngine(o);
        e.Load();
        e.HistoryTickForTest();
        var next = Records(o).Single(r => r["resumedAt"] is not null);
        Assert.Equal(new[] { place }, Strings(next, "places"));
        if (!placeGone) return;
        e.RunStartupInspection();
        Assert.True(Wait.Until(() => { e.HistoryTickForTest(); return Records(o).Single(r => r["resumedAt"] is not null)["endedAt"] is not null; }));
        Assert.False(Records(o).Single(r => r["resumedAt"] is not null)["personActed"]!.GetValue<bool>());
    }

    [Fact]
    public void T6_a_restart_with_nothing_open_makes_no_record()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual);
        using (var e = new WatchEngine(o)) { e.Load(); e.AddPlace(t.Sub("place")); e.RunStartupInspection(); }
        using var again = new WatchEngine(o);
        again.Load();
        again.HistoryTickForTest();
        Assert.False(Directory.Exists(Dir(o)));
    }

    // ---- T7 / T14: a write that fails, and anything thrown in the writer ----

    [Fact]
    public void T7_a_failed_write_keeps_the_version_before_it_and_is_noted_once()
    {
        bool fail = false;
        JsonNode? seen = null;
        AdminHarness? hr = null;
        using var h = Harness(o => o with
        {
            BeforeHistoryPublish = temp =>
            {
                string real = temp[..^4];
                if (File.Exists(real)) seen = Read(real);   // what a reader finds just before the new version is put in place
                if (fail) throw new IOException("test");
            },
        });
        hr = h;
        h.Engine.Absorb(Outcome(parties: Row(new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc()), false, "n")));
        var before = Tick(h.Engine, h.Opt);
        fail = true;
        h.Engine.Absorb(Outcome(AckReason.MainUnknown));
        h.Engine.HistoryTickForTest();
        h.Engine.HistoryTickForTest();
        Assert.Equal(before.ToJsonString(), Assert.Single(Records(h.Opt)).ToJsonString());
        Assert.Equal(before.ToJsonString(), seen!.ToJsonString());
        Assert.Single(h.Engine.Notes, n => n.Contains("detection record"));
        Assert.Empty(Directory.GetFiles(Dir(h.Opt), "*.tmp"));
        fail = false;
        Assert.True(Tick(h.Engine, h.Opt)["awaitingAck"]!.GetValue<bool>());
    }

    [Fact]
    public void T7_two_that_ended_while_nothing_could_be_written_are_both_written_later()
    {
        bool fail = true;
        using var h = Harness(o => o with { BeforeHistoryWrite = _ => { if (fail) throw new IOException("test"); } });
        h.Engine.Absorb(Outcome());
        h.Engine.HistoryTickForTest();
        h.Engine.Absorb(Outcome());
        h.Engine.Absorb(Outcome(AckReason.MainUnknown));
        var d = Assert.Single(h.Engine.DetectionsAwaitingAck());
        h.Engine.Acknowledge(d.Id, d.Mark);
        h.Engine.HistoryTickForTest();
        fail = false;
        h.Engine.HistoryTickForTest();
        Assert.Equal(new[] { false, true }, Records(h.Opt).Select(r => r["acknowledged"]!.GetValue<bool>()));
        Assert.All(Records(h.Opt), r => Assert.NotNull(r["endedAt"]));
    }

    // An older version is on the disk without an end; the end could not be written, and another detection ended meanwhile.
    [Fact]
    public void T7_the_end_of_a_record_already_on_the_disk_is_not_lost_to_the_next_one()
    {
        bool fail = false;
        using var h = Harness(o => o with { BeforeHistoryWrite = _ => { if (fail) throw new IOException("test"); } });
        h.Engine.Absorb(Outcome(AckReason.MainUnknown));
        Assert.Null(Tick(h.Engine, h.Opt)["endedAt"]);
        fail = true;
        var d = Assert.Single(h.Engine.DetectionsAwaitingAck());
        h.Engine.Acknowledge(d.Id, d.Mark);
        h.Engine.HistoryTickForTest();
        for (int i = 0; i < 40; i++) { h.Engine.Absorb(Outcome()); h.Engine.HistoryTickForTest(); }   // more than are kept in memory
        Assert.Null(Assert.Single(Records(h.Opt))["endedAt"]);
        fail = false;
        h.Engine.HistoryTickForTest();
        var all = Records(h.Opt);
        Assert.Equal(32, all.Count);
        Assert.NotNull(all[0]["endedAt"]);
        Assert.True(all[0]["acknowledged"]!.GetValue<bool>());
    }

    // The writer did not look between the clean-up and the next ring (a slow disk): still two detections.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // some work that is no detection (the failure of the notices of another place) is being handled at that moment
    public void A_ring_after_the_clean_up_is_another_record_even_when_the_writer_never_looked_in_between(bool otherWork)
    {
        using var h = Harness();
        h.RingWith(h.Kids.Sleeper());
        h.Engine.Resolve(ResolveAction.Terminate);
        Assert.True(Wait.Until(() => h.Status().Places.All(p => p.State != PlaceState.P6RangCleaning) && !h.Engine.AnswersRunning), "not cleaned up");
        Thread.Sleep(50);
        var after = DateTimeOffset.Now;
        h.Engine.RunStartupInspection();
        if (otherWork) SetField(h.Engine, "_ringsInFlight", (int)Field(h.Engine, "_ringsInFlight") + 1);
        h.Kids.Delete(Head(h, 1));
        Assert.True(Wait.Until(() => h.Status().Places.Any(p => p.State == PlaceState.P6RangCleaning) && h.Engine.DetectionsAwaitingAck().Count + h.Status().Stopped!.Count(s => !s.IsSettled) > 0), "no second ring");
        if (otherWork) SetField(h.Engine, "_ringsInFlight", (int)Field(h.Engine, "_ringsInFlight") - 1);
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
        h.Engine.HistoryTickForTest();
        var all = Records(h.Opt);
        Assert.Equal(2, all.Count);
        Assert.Equal(StoppedParty.ResolvedTerminated, Party(all[0])["outcome"]!.GetValue<string>());
        Assert.True(all[0]["endedAt"]!.GetValue<DateTimeOffset>() <= after.AddMilliseconds(20), "the end is when the last thing was noted, not when the writer looked");
        Assert.True(all[0]["savedAt"]!.GetValue<DateTimeOffset>() >= all[0]["endedAt"]!.GetValue<DateTimeOffset>());
        Assert.Null(all[1]["endedAt"]);
        Assert.DoesNotContain(all[1]["parties"]!.AsArray(), p => p!["outcome"] is not null);
    }

    [Fact]
    public void A_party_says_whether_it_is_frozen_now_and_whether_it_ever_was()
    {
        using var h = Harness();
        var id = new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc());
        h.Engine.Absorb(Outcome(parties: Row(id, frozen: true)));
        Assert.True(Party(Tick(h.Engine, h.Opt))["frozen"]!.GetValue<bool>());
        h.Engine.Absorb(Outcome(parties: Row(id, frozen: false, note: "n")));
        var p = Party(Tick(h.Engine, h.Opt));
        Assert.Equal((false, true), (p["frozen"]!.GetValue<bool>(), p["everFrozen"]!.GetValue<bool>()));
    }


    [Fact]
    public void T14_anything_thrown_in_the_writer_leaves_the_writer_the_watch_and_the_freeze_going()
    {
        int throwing = 1, writes = 0;
        using var h = new AdminHarness(tweak: o => o with
        {
            HistoryPeriod = TimeSpan.FromMilliseconds(20),
            BeforeHistoryWrite = _ => { Interlocked.Increment(ref writes); if (Volatile.Read(ref throwing) == 1) throw new InvalidOperationException("test"); },
        });
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.True(AdminHarness.IsFrozen(sleeper));
        Assert.True(Wait.Until(() => Volatile.Read(ref writes) >= 3), "the writer stopped trying");
        Assert.Empty(Records(h.Opt));
        Volatile.Write(ref throwing, 0);
        Assert.True(Wait.Until(() => Records(h.Opt).Count == 1), "the writer did not go on");
        h.Engine.Resolve(ResolveAction.Terminate);
        Assert.True(Wait.Until(() => Records(h.Opt)[0]["endedAt"] is not null));
    }

    // ---- T8: how many are kept ----

    private static string Old(int n) => "20200101T00000000" + n + "Z-" + new string('a', 32) + ".json";

    [Fact]
    public void T8_only_the_oldest_records_beyond_the_limit_are_removed()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual, HistoryLimit: 3);
        string dir = Directory.CreateDirectory(Dir(o)).FullName;
        for (int i = 1; i <= 5; i++) File.WriteAllText(Path.Combine(dir, Old(i)), "{}");
        File.WriteAllText(Path.Combine(dir, Old(1) + ".tmp"), "half");
        File.WriteAllText(Path.Combine(dir, "note.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "x.tmp"), "x");
        Directory.CreateDirectory(Path.Combine(dir, Old(0)));
        using var e = new WatchEngine(o);
        e.Load();
        Assert.True(Wait.Until(() => Directory.GetFiles(dir).Length == 5), string.Join(",", Directory.GetFiles(dir).Select(Path.GetFileName)));
        Assert.Equal(new[] { Old(3), Old(4), Old(5), "note.json", "x.tmp" }, Directory.GetFiles(dir).Select(f => Path.GetFileName(f)).OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(Directory.Exists(Path.Combine(dir, Old(0))));

        e.Absorb(Outcome(parties: Row(new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc()), false, "n")));
        e.HistoryTickForTest();   // a new file is made: one too many, the oldest goes
        Assert.False(File.Exists(Path.Combine(dir, Old(3))));
        Assert.Equal(3, Directory.GetFiles(dir, "2*.json").Length);
    }

    [Fact]
    public void T8_a_history_folder_that_is_a_link_is_neither_written_nor_cleared()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual, HistoryLimit: 0);
        string target = t.Sub("elsewhere");
        File.WriteAllText(Path.Combine(target, Old(1)), "{}");
        var mk = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + Dir(o) + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        mk.WaitForExit();
        Assert.True(Directory.Exists(Dir(o)));
        try
        {
            using var e = new WatchEngine(o);
            e.Load();
            e.Absorb(Outcome());
            e.HistoryTickForTest();
            Assert.Equal(new[] { Path.Combine(target, Old(1)) }, Directory.GetFiles(target));
            Assert.Single(e.Notes, n => n.Contains("is a link"));
        }
        finally { Directory.Delete(Dir(o)); }   // the junction only
    }

    // ---- T10 ----

    [Fact]
    public void T10_no_command_line_and_no_note_goes_into_a_record()
    {
        using var h = Harness();
        var sleeper = h.Kids.Sleeper();
        var parent = new ProcessIdentity(1, 1);
        h.Src.Emit(new ProcessBirth(parent, 0, "python.exe", null, "python.exe -c \"SECRET_PARENT\""));
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(sleeper), 1, "ping.exe", null, "ping.exe SECRET_CHILD"));
        string decoy = Head(h, 0);
        h.Src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count > 0 && !h.Engine.AnswersRunning));
        h.Engine.Absorb(Outcome(parties: Row(new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc()), false, "SECRET_NOTE")));
        h.Engine.HistoryTickForTest();
        string text = File.ReadAllText(Assert.Single(Directory.GetFiles(Dir(h.Opt))));
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain(Path.GetFileName(decoy), text);
        var chain = JsonNode.Parse(text)!["chains"]![0]!.AsArray();
        Assert.Equal("inline", chain[1]!["passed"]!.GetValue<string>());
        Assert.Contains("Script", Verdicts(JsonNode.Parse(text)!));
    }

    // ---- T11 ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T11_a_large_ring_record_is_set_aside_at_the_start(bool cannot)
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual);
        using (var fs = new FileStream(o.RingsFile, FileMode.CreateNew)) fs.SetLength(WatchEngine.RingsSetAsideBytes + 1);
        string aside = Path.Combine(o.ConfigDir, "rings.1.jsonl");
        if (cannot) Directory.CreateDirectory(aside); else File.WriteAllText(aside, "older");
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(cannot, File.Exists(o.RingsFile));
        if (cannot) Assert.True(Directory.Exists(aside)); else Assert.Equal(WatchEngine.RingsSetAsideBytes + 1, new FileInfo(aside).Length);
    }

    // ---- T12 ----

    [Fact]
    public void A_clock_that_is_set_back_does_not_put_the_end_before_the_start()
    {
        using var t = new TempDir();
        var back = TimeSpan.Zero;
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual);
        using var e = new WatchEngine(o, () => DateTimeOffset.Now - back);
        e.Load();
        e.Absorb(Outcome(AckReason.MainUnknown));
        var open = Tick(e, o);
        back = TimeSpan.FromHours(1);
        var d = Assert.Single(e.DetectionsAwaitingAck());
        e.Acknowledge(d.Id, d.Mark);
        var end = Ended(e, o);
        Assert.Equal(open["startedAt"]!.ToJsonString(), end["startedAt"]!.ToJsonString());
        Assert.True(end["endedAt"]!.GetValue<DateTimeOffset>() >= end["startedAt"]!.GetValue<DateTimeOffset>());
        Assert.True(end["savedAt"]!.GetValue<DateTimeOffset>() >= end["endedAt"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public void T12_a_clock_that_throws_does_not_stop_the_freeze()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        bool broken = false;
        var src = new FakeSource { AttributionTimeFunc = _ => DateTimeOffset.UtcNow };
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src,
            new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>()),
            JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(3), HistoryPeriod: Manual);
        string place = t.Sub("place");
        using var e = new WatchEngine(o, () => broken ? throw new InvalidOperationException("clock") : DateTimeOffset.Now);
        e.Load();
        e.AddPlace(place);
        e.RunStartupInspection();
        var sleeper = kids.Sleeper();
        string decoy = RestartInP6Tests.Head(o, place, 0);
        src.Emit(new ProcessBirth(AdminHarness.Id(sleeper), 1, "ping.exe", null, null));
        src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        broken = true;
        kids.Delete(decoy);
        Assert.True(Wait.Until(() => AdminHarness.IsFrozen(sleeper)), "not frozen");
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        e.HistoryTickForTest();
        Assert.Empty(Records(o));
        broken = false;
        Assert.Single(Tick(e, o)["parties"]!.AsArray());
    }

    [Fact]
    public void T12_a_normal_end_writes_once_more_without_an_end()
    {
        var h = Harness();
        h.Engine.Absorb(Outcome());
        var opt = h.Opt;
        h.Engine.Dispose();
        var r = Assert.Single(Records(opt));
        Assert.Null(r["endedAt"]);
        h.Dispose();
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("save")]
    public void T12_the_end_gives_up_after_two_seconds(string held)
    {
        var entered = new ManualResetEventSlim(false);
        var go = new ManualResetEventSlim(false);
        using var h = Harness(o => held == "answer"
            ? o with { AfterAbsorbed = () => { entered.Set(); go.Wait(60000); } }
            : o with { BeforeHistoryWrite = _ => { entered.Set(); go.Wait(60000); } });
        var sleeper = h.Kids.Sleeper();
        try
        {
            Ring(h, sleeper, Head(h, 0));
            Assert.True(Wait.Until(() => h.Status().Stopped?.Count > 0));
            if (held == "answer") Assert.True(entered.Wait(10000));
            var sw = Stopwatch.StartNew();
            h.Engine.Dispose();
            Assert.True(sw.ElapsedMilliseconds < 6000, "waited " + sw.ElapsedMilliseconds);
            if (held == "answer") Assert.Null(Assert.Single(Records(h.Opt))["endedAt"]);   // the last copy was made although the answer was still in hand
            else { Assert.True(entered.IsSet); Assert.True(sw.ElapsedMilliseconds >= 1800, "did not wait: " + sw.ElapsedMilliseconds); }
        }
        finally { go.Set(); }
        if (held == "save") { Thread.Sleep(500); Assert.Empty(Records(h.Opt)); }   // given up: nothing goes to the disk afterwards
    }

    // ---- the caps (the order of the plan, decisions 3) ----

    [Fact]
    public void The_memory_is_bounded_and_keeps_the_unsettled_ones()
    {
        var ep = new HistoryEpisode();
        for (int i = 0; i < 300; i++) { ep.Place("p" + i); ep.Verdict(new HistoryVerdict("AI", "a" + i)); ep.Chain(new ProcessIdentity(i, i), Array.Empty<HistoryLink>()); }
        StoppedParty P(int i, string? done) => new("x", i, DateTimeOffset.UnixEpoch, "主", false, null) { Resolution = done };
        for (int i = 0; i < HistoryEpisode.MaxParties; i++) ep.Party(new ProcessIdentity(i, 1), P(i, i == 7 ? "done" : null), false);
        ep.Party(new ProcessIdentity(1000, 1), P(1000, "done"), false);   // full and settled: left out
        ep.Party(new ProcessIdentity(1001, 1), P(1001, null), false);     // full and not settled: a settled one makes room
        Assert.Equal((64, 32, 8), (ep.Places.Count, ep.Verdicts.Count, ep.Chains.Count));
        ep.Verdict(HistoryFacts.NotKnown);                                 // a kind not seen yet is never dropped
        ep.Verdict(new HistoryVerdict("Script", "s.exe"));
        ep.Verdict(new HistoryVerdict("Script", "t.exe"));
        Assert.Equal(new[] { new HistoryVerdict("Unknown", null), new HistoryVerdict("Script", null) }, ep.Verdicts.Where(v => v.Kind != "AI"));
        Assert.Equal(HistoryEpisode.MaxParties, ep.Parties.Count);
        Assert.Equal(2, ep.Omitted.Count);
        Assert.False(ep.Parties.ContainsKey(new ProcessIdentity(7, 1)));
        Assert.True(ep.Parties.ContainsKey(new ProcessIdentity(1001, 1)));

        // one that was left out comes back: it is not counted as left out any more, and what was seen first stays
        ep.Party(new ProcessIdentity(2000, 1), P(2000, null) with { Name = "first" }, true);   // full: left out, frozen once
        Assert.True(ep.Omitted.ContainsKey(new ProcessIdentity(2000, 1)));
        ep.Party(new ProcessIdentity(5, 1), P(5, "done"), false);
        ep.Party(new ProcessIdentity(2000, 1), P(2000, null) with { Name = "later" }, false);
        Assert.Equal(("first", true), (ep.Parties[new ProcessIdentity(2000, 1)].Name, ep.Parties[new ProcessIdentity(2000, 1)].EverFrozen));
        Assert.Empty(ep.Omitted.Keys.Intersect(ep.Parties.Keys));
        Assert.Equal(3, ep.Omitted.Count);   // 7, 1000 and now 5
    }

    [Fact]
    public void A_chain_made_without_the_record_gives_way_to_one_that_has_it()
    {
        var ep = new HistoryEpisode();
        var id = new ProcessIdentity(1, 1);
        ep.Chain(id, new[] { new HistoryLink("pid 1", 1, null) }, known: false);
        ep.Chain(id, new[] { new HistoryLink("a.exe", 1, null) });
        ep.Chain(id, new[] { new HistoryLink("b.exe", 1, null) });
        Assert.Equal("a.exe", Assert.Single(Assert.Single(ep.Chains.Values)).Name);
    }

    // ---- 1.4 C1: what could not be written is said with the history answer ----

    [Fact]
    public void C1_a_record_that_could_not_be_written_is_counted_until_it_is()
    {
        bool fail = true;
        using var h = Harness(o => o with { BeforeHistoryWrite = _ => { if (fail) throw new IOException("test"); } });
        HistoryResponse Answer() => h.Engine.ReadHistory(DateTimeOffset.Now);
        Assert.Equal(0, Answer().Unwritten);
        h.Engine.Absorb(Outcome(AckReason.MainUnknown));   // stays open
        h.Engine.HistoryTickForTest();
        h.Engine.HistoryTickForTest();
        var a = Answer();
        Assert.True(a.Ok);
        Assert.Empty(a.Items);
        Assert.Equal(1, a.Unwritten);
        fail = false;
        h.Engine.HistoryTickForTest();
        Assert.Equal(0, Answer().Unwritten);
        Assert.Single(Answer().Items);
        // a later writing that fails leaves what is on the disk short of what is known
        fail = true;
        h.Engine.Absorb(Outcome(parties: Row(new ProcessIdentity(4, DateTime.UtcNow.ToFileTimeUtc()), false, "n")));
        h.Engine.HistoryTickForTest();
        Assert.Equal(1, Answer().Unwritten);
        fail = false;
        h.Engine.HistoryTickForTest();
        Assert.Equal(0, Answer().Unwritten);
    }

    [Fact]
    public void C1_the_ones_given_up_while_nothing_could_be_written_are_still_counted()
    {
        using var h = Harness(o => o with { BeforeHistoryWrite = _ => throw new IOException("test") });
        for (int i = 0; i < 40; i++) { h.Engine.Absorb(Outcome()); h.Engine.HistoryTickForTest(); }   // each ends at once; fewer are kept in memory
        Assert.Equal(40, h.Engine.ReadHistory(DateTimeOffset.Now).Unwritten);
    }

    // ---- 1.4 C2: the last time it rang ----

    [Theory]
    [InlineData("ordinary")]   // a file that is no decoy
    [InlineData("decoy")]      // the same decoy again
    public void C2_the_record_says_the_last_time_it_rang_and_stays_one(string what)
    {
        using var t = new TempDir();
        var later = TimeSpan.Zero;
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), HistoryPeriod: Manual);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = new WatchEngine(o, () => DateTimeOffset.Now + later);
        e.Load();
        e.AddPlace(place);
        e.RunStartupInspection();
        string decoy = RestartInP6Tests.Head(o, place, 0);
        kids.Delete(decoy);
        Assert.True(Wait.Until(() => e.DetectionsAwaitingAck().Count > 0 && !e.AnswersRunning));
        var first = Tick(e, o);
        var begun = Begun(first);
        Assert.InRange(first["lastRungAt"]!.GetValue<DateTimeOffset>() - begun, TimeSpan.Zero, TimeSpan.FromSeconds(30));

        // the late notices of the first deletion are noted, and written with today's clock, before the clock moves
        Assert.True(Wait.Until(() => e.QuietForTest(rearm: true), 20000));
        Tick(e, o);
        later = TimeSpan.FromDays(3);   // nobody cleaned up: the deletion of a later day goes into the same detection
        string touched = what == "ordinary" ? Path.Combine(place, "zz_real.txt") : decoy;
        File.WriteAllText(touched, "");
        File.Delete(touched);
        Assert.True(Wait.Until(() => { e.HistoryTickForTest(); return Records(o) is [var r] && r["lastRungAt"]!.GetValue<DateTimeOffset>() - begun > TimeSpan.FromDays(2); }),
            "the later day was not noted: " + string.Join(" | ", Records(o).Select(r => r.ToJsonString())));
        var item = Assert.Single(e.ReadHistory(DateTimeOffset.Now).Items);
        Assert.InRange(item.LastRungAt!.Value - item.At, TimeSpan.FromDays(3) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(3) + TimeSpan.FromMinutes(5));
    }

}
