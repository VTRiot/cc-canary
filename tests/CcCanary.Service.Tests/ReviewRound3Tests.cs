using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Attribution;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>
/// Review round 3: [2] notices that come before the watch is registered, [3] the queue of a place when an answer fails or the service ends, (b) a touch while a failure of the notices is handled,
/// (c) a failure of the notices while a ring is answered, [9] the row of an opponent shows the latest check. No history source: nobody is frozen here; the places are put in P6 by a real ring (a child deletes a decoy).
/// The seams (EngineOptions.OnEpisode / OnAnswer / AfterNoticesOn) make the timing exact, with no load.
/// </summary>
public class ReviewRound3Tests
{
    private static string Head(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel;
    }

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);

    private static RingRecord[] Rings(EngineOptions o)
    {
        // Only the lines the writer ended with a newline (a half-written last line is not a record yet; it can end with an inner '}').
        return RestartInP6Tests.RingLines(o).Select(l => System.Text.Json.JsonSerializer.Deserialize<RingRecord>(l)!).ToArray();
    }

    private static WatchEngine Started(EngineOptions o, string place)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        return e;
    }

    private static DecoyWatch WatchOf(WatchEngine e, string place)
    {
        var places = (System.Collections.IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        foreach (var p in places)
        {
            var path = (string)p.GetType().GetProperty("Path")!.GetValue(p)!;
            if (string.Equals(path, place, StringComparison.OrdinalIgnoreCase)) return (DecoyWatch)p.GetType().GetProperty("Watch")!.GetValue(p)!;
        }
        throw new InvalidOperationException("no such place");
    }

    private static bool NotifyFailed(WatchEngine e, string place)
    {
        var places = (System.Collections.IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        foreach (var p in places)
            if (string.Equals((string)p.GetType().GetProperty("Path")!.GetValue(p)!, place, StringComparison.OrdinalIgnoreCase)) return (bool)p.GetType().GetProperty("NotifyFailed")!.GetValue(p)!;
        throw new InvalidOperationException("no such place");
    }

    /// <summary>A real ring by a child that deletes a decoy: the place is P6 afterwards and the ring has been recorded and answered.</summary>
    private static void RingByChild(WatchEngine e, EngineOptions o, ChildSet kids, string place)
    {
        string decoy = Path.Combine(place, Head(o, place, 0));
        kids.Delete(decoy);
        Assert.True(Wait.Until(() => Status(e).Places[0].State == PlaceState.P6RangCleaning && Rings(o).Length == 1 && !e.AnswersRunning), "the ring did not make the place P6: notes=" + string.Join(" | ", e.Notes));
    }

    // ---- [2] ----
    [Fact]
    public void A_touch_that_comes_after_the_notices_are_on_and_before_the_watch_is_registered_is_answered()
    {
        using var t = new TempDir();
        string cfg = t.Sub("cfg"), place = t.Sub("place");
        var probe = new EngineOptions(cfg);
        WatchEngine? e = null;
        bool once = false;
        Action hook = () =>
        {
            if (once) return;
            once = true;
            string d0 = Path.Combine(place, Head(probe, place, 0));
            File.AppendAllText(d0, "x");                                    // the first touch: a ring (the place is P1 now, so it goes P6)
            Wait.Until(() => Rings(probe).Length >= 1 && !e!.AnswersRunning, 5000);
            File.AppendAllText(d0, "y");                                    // the same decoy again: the tail of that ring, answered in the place's queue
            Wait.Until(() => e!.FollowResponses >= 1, 3000);
        };
        var o = new EngineOptions(cfg, TimeSpan.FromSeconds(1), AfterNoticesOn: hook);
        e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        using var _ = e;

        Assert.True(e.FollowResponses >= 1, "the touch that came before the watch was registered was dropped: notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(PlaceState.P6RangCleaning, Status(e).Places[0].State);
        Assert.True(Wait.Until(() => !e.AnswersRunning));
    }

    // ---- [3] ----
    [Fact]
    public void An_error_in_one_answer_does_not_lose_the_touches_waiting_behind_it()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string place = t.Sub("place"), bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        var files = Enumerable.Range(0, 3).Select(i => Path.Combine(bulk, "zz_f" + i + ".txt")).ToList();
        foreach (var f in files) File.WriteAllText(f, "x");
        var seen = new List<string>();
        using var gate = new ManualResetEventSlim(false);
        int calls = 0;
        Action<IReadOnlyList<string>> onAnswer = rels =>
        {
            lock (seen) seen.AddRange(rels);
            if (Interlocked.Increment(ref calls) == 1) { gate.Wait(10000); throw new InvalidOperationException("answer failed (test)"); }
        };
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), RealBatchLimit: 1, OnAnswer: onAnswer);
        using var e = Started(o, place);
        RingByChild(e, o, kids, place);
        lock (seen) seen.Clear();
        Interlocked.Exchange(ref calls, 0);

        File.Delete(files[0]);
        Assert.True(Wait.Until(() => Volatile.Read(ref calls) == 1), "the first answer did not start");
        File.Delete(files[1]); File.Delete(files[2]);                      // they wait behind the first answer
        Thread.Sleep(600);
        gate.Set();                                                       // the first answer now fails

        Assert.True(Wait.Until(() => { lock (seen) return files.All(f => seen.Contains(Path.Combine("zz_bulk", Path.GetFileName(f)))); }),
            "the touches behind the failed answer were lost: seen=" + string.Join(",", seen) + " notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !e.AnswersRunning), "the place's queue never finished (a ring stays 'being judged')");
    }

    [Fact]
    public void Touches_still_waiting_when_the_service_ends_are_counted_in_the_ring_record()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string place = t.Sub("place"), bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        var files = Enumerable.Range(0, 3).Select(i => Path.Combine(bulk, "zz_f" + i + ".txt")).ToList();
        foreach (var f in files) File.WriteAllText(f, "x");
        using var gate = new ManualResetEventSlim(false);
        int calls = 0;
        Action<IReadOnlyList<string>> onAnswer = _ => { if (Interlocked.Increment(ref calls) == 1) gate.Wait(10000); };
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), RealBatchLimit: 1, OnAnswer: onAnswer);
        var e = Started(o, place);
        try
        {
            RingByChild(e, o, kids, place);
            Interlocked.Exchange(ref calls, 0);
            File.Delete(files[0]);
            Assert.True(Wait.Until(() => Volatile.Read(ref calls) == 1), "the first answer did not start");
            File.Delete(files[1]); File.Delete(files[2]);
            Thread.Sleep(600);
            e.Dispose();                                                  // the service ends while the first answer is still running and two touches wait
            gate.Set();
            Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "TouchesUnansweredAtEnd")), "nothing was recorded for the touches that were never answered");
            var line = Rings(o).Single(r => r.Source == "TouchesUnansweredAtEnd");
            Assert.True(int.Parse(line.Detail!.Split(' ')[0]) >= 2, line.Detail);   // the two deleted files that waited (the tail of the ring's own decoy may be there too)
        }
        finally { gate.Set(); e.Dispose(); }
    }

    // ---- (b) ----
    [Fact]
    public void A_decoy_touched_while_a_failure_of_the_notices_is_handled_is_answered_as_a_ring()
    {
        using var t = new TempDir();
        string cfg = t.Sub("cfg"), place = t.Sub("place");
        var probe = new EngineOptions(cfg);
        DecoyWatch? w = null;
        string d0rel = "";
        bool injected = false;
        Action<RingEpisode> onEpisode = ep =>
        {
            if (ep.Source != RingSource.ChangeFailure || injected) return;
            injected = true;                                              // a decoy is touched while the failure is being handled
            long ts = Stopwatch.GetTimestamp();
            w!.Note(RingSource.Change, d0rel, ts, null, new DecoyChange(d0rel, null, ChangeKind.Changed, ts), null);
        };
        var o = new EngineOptions(cfg, TimeSpan.FromSeconds(1), OnEpisode: onEpisode);
        using var e = Started(o, place);
        w = WatchOf(e, place);
        d0rel = Head(o, place, 0);

        w.Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)");

        Assert.True(Wait.Until(() => Status(e).Places[0].State == PlaceState.P6RangCleaning && !e.AnswersRunning),
            "the touch of the decoy during the failure was dropped: state=" + Status(e).Places[0].State + " notes=" + string.Join(" | ", e.Notes));
        Assert.Contains(Rings(o), r => r.Source == "Change" && r.Decoy == d0rel);
        Assert.Contains(Rings(o), r => r.Source == "ChangeFailure");
    }

    // ---- (c) ----
    [Fact]
    public void A_failure_of_the_notices_while_a_ring_is_answered_is_recorded_and_flags_the_place()
    {
        using var t = new TempDir();
        string cfg = t.Sub("cfg"), place = t.Sub("place");
        DecoyWatch? w = null;
        string d0rel = "";
        bool injected = false;
        Action<RingEpisode> onEpisode = ep =>
        {
            if (ep.Source == RingSource.ChangeFailure || injected) return;
            injected = true;                                              // the notices fail while this ring is being answered
            w!.Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)");
        };
        var o = new EngineOptions(cfg, TimeSpan.FromSeconds(1), OnEpisode: onEpisode);
        using var e = Started(o, place);
        w = WatchOf(e, place);
        d0rel = Head(o, place, 0);
        Assert.False(NotifyFailed(e, place));

        long ts = Stopwatch.GetTimestamp();
        w.Note(RingSource.Change, d0rel, ts, null, new DecoyChange(d0rel, null, ChangeKind.Changed, ts), null);

        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "ChangeFailure")), "the failure of the notices left no line in the ring record: notes=" + string.Join(" | ", e.Notes));
        Assert.Contains("buffer overflow (test)", Rings(o).First(r => r.Source == "ChangeFailure").Detail);
        Assert.True(NotifyFailed(e, place), "the place was not flagged for a new watch");
    }

    // The request for a new watch is made while the failure is still being handled: an inspection that starts at once finds the place at work and passes it over. It must be tried again soon, not at the next periodic one.
    [Fact]
    public async Task A_failure_of_the_notices_is_repaired_soon_even_when_the_inspection_it_asked_for_came_too_early()
    {
        using var t = new TempDir();
        string cfg = t.Sub("cfg"), place = t.Sub("place");
        var o = new EngineOptions(cfg, AfterAcknowledge: (_, ep) => { if (ep.Source == RingSource.ChangeFailure) Thread.Sleep(500); });   // still at work (K2) while the inspection comes and goes
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        using var stop = new CancellationTokenSource();
        var loop = e.RunAsync(TimeSpan.FromHours(1), stop.Token);
        Assert.True(Wait.Until(() => Status(e).Condition == ServiceCondition.Watching), "not watching at the start");
        var first = WatchOf(e, place);

        first.Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)");
        Assert.True(Wait.Until(() => !NotifyFailed(e, place) && !ReferenceEquals(first, WatchOf(e, place)) && Status(e).Condition == ServiceCondition.Watching),
            "the watch was not built anew: flagged=" + NotifyFailed(e, place) + " notes=" + string.Join(" | ", e.Notes));
        stop.Cancel();
        await loop;
    }

    // What the screen says of a place whose change notices are dead, or that has no watch at the moment: not "watching".
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_place_without_working_notices_is_not_called_watching(bool noWatch)
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"));
        string place = t.Sub("place");
        using var e = Started(o, place);
        Assert.Equal(ServiceCondition.Watching, Status(e).Condition);
        var places = (System.Collections.IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        var p = places.Cast<object>().Single();
        var watch = p.GetType().GetProperty("Watch")!;
        var kept = watch.GetValue(p);
        if (noWatch) watch.SetValue(p, null); else p.GetType().GetProperty("NotifyFailed")!.SetValue(p, true);
        var st = Status(e);
        watch.SetValue(p, kept);
        Assert.Equal(ServiceCondition.Partial, st.Condition);
        Assert.Equal(TrayIcon.Caution, st.Tray);
        Assert.Equal(PlaceState.P3PartialGap, st.Places[0].State);
    }

    // The new watch is registered before it starts: while it starts (notices, then the locks) the place is not called "watching" either.
    [Fact]
    public void A_place_whose_new_watch_has_not_finished_its_start_is_not_called_watching()
    {
        using var t = new TempDir();
        WatchEngine? e = null;
        var seen = new List<ServiceCondition>();
        var o = new EngineOptions(t.Sub("cfg"), AfterNoticesOn: () => { if (e is not null) seen.Add(Status(e).Condition); });
        string place = t.Sub("place");
        using var engine = Started(o, place);
        e = engine;
        WatchOf(e, place).Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)");
        Assert.True(Wait.Until(() => { e.InspectPeriodic(); return !NotifyFailed(e, place); }), "not built anew");
        Assert.Equal(new[] { ServiceCondition.Partial }, seen);
        Assert.Equal(ServiceCondition.Watching, Status(e).Condition);
    }

    // P1 too: an inspection asked for by another caller can still be at the place when the request is taken; it ends in P2 or P3 with the flag on. P6 is not inspected.
    [Theory]
    [InlineData(PlaceState.P1Inspecting, true, true)]
    [InlineData(PlaceState.P2Watching, true, true)]
    [InlineData(PlaceState.P3PartialGap, true, true)]
    [InlineData(PlaceState.P2Watching, false, false)]
    [InlineData(PlaceState.P6RangCleaning, true, false)]
    public void Only_a_place_flagged_for_a_new_watch_and_open_to_inspection_shortens_the_wait(PlaceState state, bool flagged, bool soon)
    {
        using var t = new TempDir();
        using var e = Started(new EngineOptions(t.Sub("cfg")), t.Sub("place"));
        var p = ((System.Collections.IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!).Cast<object>().Single();
        p.GetType().GetProperty("State")!.SetValue(p, state);
        p.GetType().GetProperty("NotifyFailed")!.SetValue(p, flagged);
        var wait = (TimeSpan)typeof(WatchEngine).GetMethod("NextInspectionIn", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(e, new object[] { TimeSpan.FromHours(1) })!;
        Assert.Equal(soon ? TimeSpan.FromSeconds(2) : TimeSpan.FromHours(1), wait);
    }

    // ---- [9] ----
    private static StoppedParty Party(bool frozen, string? note, string role = "主") => new("x.exe", 4242, new DateTimeOffset(2026, 12, 14, 1, 2, 3, TimeSpan.Zero), role, frozen, note);

    [Fact]
    public void The_row_of_an_opponent_shows_the_latest_check_and_the_earlier_confirmed_fact_is_recorded()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"));
        using var e = new WatchEngine(o);
        e.Load();
        Assert.True(e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { Party(true, null) })));
        Assert.True(Status(e).Stopped!.Single().Frozen);
        Assert.Empty(Rings(o));

        Assert.False(e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { Party(false, "its threads could not be read, so the freeze is not confirmed") })));   // nobody new
        var row = Status(e).Stopped!.Single();
        Assert.False(row.Frozen);
        Assert.Equal("its threads could not be read, so the freeze is not confirmed", row.Note);
        var line = Assert.Single(Rings(o));
        Assert.Equal("FreezeRecheck", line.Source);
        Assert.Contains("4242", line.Detail);

        Assert.False(e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { Party(false, "its threads could not be read, so the freeze is not confirmed") })));   // the same again: nothing new to say
        Assert.Single(Rings(o));
        Assert.True(e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { Party(true, null) })));    // confirmed later: a better answer
        Assert.True(Status(e).Stopped!.Single().Frozen);
    }
}
