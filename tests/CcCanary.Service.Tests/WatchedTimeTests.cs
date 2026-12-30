using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

// 1.4 stage A, T6: the watched time. The wall time and the stopwatch stamp are handed in.
public class WatchedTimeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    private static long Stamp(double seconds) => (long)((100000 + seconds) * Stopwatch.Frequency);

    // rounds "step" seconds apart, starting "at" seconds after T0
    private static void Run(WatchedTime w, double at, int rounds, double step = 1, bool watched = true)
    {
        for (int i = 0; i < rounds; i++) w.Tick(watched, T0.AddSeconds(at + i * step), Stamp(at + i * step));
    }

    private static (DateTimeOffset? From, byte[] Minutes) Shown(WatchedTime w, double at)
    {
        w.Publish(T0.AddSeconds(at), Stamp(at));
        return (w.Snapshot!.From, w.Snapshot.Minutes);
    }

    private static int[] Saved(string dir, out DateTimeOffset from)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "watched.json")))!;
        from = json["from"]!.GetValue<DateTimeOffset>();
        return json["seconds"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray();
    }

    private static int[] Save(WatchedTime w, string dir, double at)
    {
        w.Save(T0.AddSeconds(at), Stamp(at));
        return Saved(dir, out _);
    }

    [Fact]
    public void T6_only_two_true_rounds_in_a_row_within_ten_seconds_count()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 1);
        Run(w, 1, 1);                       // +1
        Run(w, 2, 1, watched: false);       // nothing
        Run(w, 3, 1);                       // nothing: the round before was false
        Run(w, 13, 1);                      // +10
        Run(w, 23.5, 1);                    // nothing: 10.5 s
        Run(w, 24.5, 1);                    // +1
        Assert.Equal(new[] { 12 }, Save(w, t.Path, 25));
    }

    [Fact]
    public void T6_a_clock_that_is_moved_adds_nothing_in_that_round()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        w.Tick(true, T0, Stamp(0));
        w.Tick(true, T0.AddSeconds(4), Stamp(1));      // forward
        w.Tick(true, T0.AddSeconds(5), Stamp(2));      // +1
        w.Tick(true, T0.AddSeconds(1), Stamp(3));      // back
        w.Tick(true, T0.AddSeconds(2), Stamp(4));      // the time up to 5 was counted already
        Assert.Equal(new[] { 1 }, Save(w, t.Path, 10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T6_the_same_time_is_not_counted_twice_after_the_clock_was_put_back(bool restarted)
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 301);
        w.Save(T0.AddSeconds(300), Stamp(300));
        if (restarted) w = new WatchedTime(t.Path, _ => { });
        for (int i = 0; i <= 310; i++) w.Tick(true, T0.AddSeconds(i), Stamp(1000 + i));   // through the same five minutes again, and ten seconds more
        Assert.Equal(new[] { 310 }, Save(w, t.Path, 311));
    }

    [Fact]
    public void T6_a_restart_adds_nothing_to_the_time_and_an_end_that_does_not_fit_is_not_believed()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 2, step: 9.4);
        for (int i = 0; i < 5; i++)
        {
            w.Save(T0.AddSeconds(9.4), Stamp(9.4));
            w = new WatchedTime(t.Path, _ => { });
            Assert.True(w.EnsureLoaded(T0.AddSeconds(9.4), Stamp(9.4)));
        }
        string file = Path.Combine(t.Path, "watched.json");
        Assert.Equal(9.4, JsonNode.Parse(File.ReadAllText(file))!["seconds"]![0]!.GetValue<double>());

        File.WriteAllText(file, "{\"format\":1,\"from\":\"2026-12-20T10:00:00+00:00\",\"seconds\":[600],\"upTo\":\"2026-12-20T10:00:00+00:00\"}");
        w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 100);
        Assert.Equal(new[] { 600 }, Save(w, t.Path, 100));
    }

    [Fact]
    public void T6_a_clock_that_was_far_ahead_holds_the_count_back_for_one_slot_at_most()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 86400 * 300, 10);
        for (int i = 0; i <= 1000; i++) w.Tick(true, T0.AddSeconds(i), Stamp(86400 * 300 + 100 + i));
        Assert.Equal(100, Save(w, t.Path, 1001).Sum());
    }

    [Fact]
    public void T6_a_round_across_a_slot_or_a_day_is_split()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        DateTimeOffset midnight = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        w.Tick(true, midnight.AddSeconds(-3), Stamp(0));
        w.Tick(true, midnight.AddSeconds(5), Stamp(8));
        w.Save(midnight.AddSeconds(5), Stamp(8));
        Assert.Equal(new[] { 3, 5 }, Saved(t.Path, out var from));
        Assert.Equal(midnight.AddMinutes(-15), from);
    }

    [Fact]
    public void T6_a_slot_with_some_seconds_is_one_minute_and_an_empty_one_is_none()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 2, step: 0.5);
        Run(w, 1800, 62);
        var (from, minutes) = Shown(w, 1900);
        Assert.Equal(T0, from);
        Assert.Equal(new byte[] { 1, 0, 2 }, minutes);
        Run(w, 2700, 1000);
        Assert.Equal(15, Shown(w, 3800).Minutes[3]);
    }

    [Fact]
    public void T6_slots_older_than_35_days_or_later_than_now_are_dropped()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        const double day = 86400;
        Run(w, 0, 3);
        Run(w, 34 * day, 3);
        Assert.Equal(34 * 96 + 1, Shown(w, 34 * day + 10).Minutes.Length);
        Assert.Single(Shown(w, 35 * day + 10).Minutes);
        Assert.Empty(Shown(w, 0).Minutes);   // the clock was put far back: what lies ahead of it is not claimed
    }

    [Fact]
    public void T6_it_is_saved_every_five_minutes_and_read_at_the_start()
    {
        using var t = new TempDir();
        var w = new WatchedTime(t.Path, _ => { });
        Run(w, 0, 300);
        Assert.False(File.Exists(Path.Combine(t.Path, "watched.json")));
        Run(w, 300, 1);
        Assert.Equal(new[] { 300 }, Saved(t.Path, out _));
        var next = new WatchedTime(t.Path, _ => { });
        Assert.True(next.EnsureLoaded(T0.AddSeconds(400), Stamp(400)));
        Assert.Equal(new byte[] { 5 }, next.Snapshot!.Minutes);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"format\":2,\"seconds\":[]}")]
    [InlineData("{\"format\":1,\"seconds\":[5]}")]
    [InlineData("{\"format\":1,\"from\":\"2026-12-20T10:00:00+00:00\",\"seconds\":[901]}")]
    public void T6_a_broken_file_is_set_aside_and_a_new_one_begins(string text)
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "watched.json"), text);
        var notes = new List<string>();
        var w = new WatchedTime(t.Path, notes.Add);
        Run(w, 0, 3);
        Assert.Equal(new[] { 2 }, Save(w, t.Path, 3));
        Assert.Equal(text, File.ReadAllText(Path.Combine(t.Path, "watched.1.json")));
        Assert.Single(notes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void T6_a_link_is_neither_read_nor_written_nor_set_aside(bool folder)
    {
        using var t = new TempDir();
        string target = t.Sub("target"), dir = Path.Combine(t.Path, "history");
        if (!folder) Directory.CreateDirectory(dir);
        string link = folder ? dir : Path.Combine(dir, "watched.json");
        Junction.Make(link, target);
        try
        {
            var w = new WatchedTime(dir, _ => { });
            Run(w, 0, 400);
            w.Save(T0.AddSeconds(400), Stamp(400));
            Assert.Null(w.Snapshot);
            Assert.Empty(Directory.GetFileSystemEntries(target));
            Assert.False(File.Exists(Path.Combine(dir, "watched.1.json")));
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void T6_a_write_that_fails_is_noted_once_and_only_the_saved_part_survives()
    {
        using var t = new TempDir();
        var notes = new List<string>();
        var w = new WatchedTime(t.Path, notes.Add);
        Run(w, 0, 301);
        using (new FileStream(Path.Combine(t.Path, "watched.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Run(w, 301, 700);
        }
        Assert.Single(notes);
        Assert.Equal(17, Shown(w, 1001).Minutes.Sum(b => b));   // 1000 s: the value handed out is the one now, written or not
        var next = new WatchedTime(t.Path, _ => { });   // the service dropped here
        Assert.True(next.EnsureLoaded(T0.AddSeconds(1100), Stamp(1100)));
        Assert.Equal(new byte[] { 5 }, next.Snapshot!.Minutes);
    }

    // ---- what counts as watched ----

    private static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(o)!;
    private static void Set(object o, string name, object value) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(o, value);

    [Fact]
    public void T6_watched_only_when_every_place_is_really_watched()
    {
        using var t = new TempDir();
        using var e = new WatchEngine(new EngineOptions(t.Sub("cfg"), HistoryPeriod: Timeout.InfiniteTimeSpan));
        e.Load();
        e.RunStartupInspection();
        Assert.False(e.WatchedNowForTest(), "no places");
        e.AddPlace(t.Sub("a"));
        Assert.False(e.WatchedNowForTest(), "added, not inspected yet");
        e.AddPlace(t.Sub("b"));
        e.RunStartupInspection();
        foreach (var place in Field<List<PlaceRuntime>>(e, "_places")) e.InspectPlace(place.Path);
        Assert.True(e.WatchedNowForTest());

        var p = Field<List<PlaceRuntime>>(e, "_places")[1];
        void Case(string why, bool expected, Action change, Action back)
        {
            change();
            Assert.True(e.WatchedNowForTest() == expected, why);
            back();
            Assert.True(e.WatchedNowForTest(), why + " (restored)");
        }
        var watch = p.Watch!;
        Case("start inspection running", false, () => Set(e, "_startupRunning", true), () => Set(e, "_startupRunning", false));
        Case("notices lost", false, () => p.NotifyFailed = true, () => p.NotifyFailed = false);
        Case("no watch", false, () => p.Watch = null, () => p.Watch = watch);
        Case("watch not finished starting", false, () => Set(watch, "_listening", false), () => Set(watch, "_listening", true));
        Case("partly", false, () => p.State = PlaceState.P3PartialGap, () => p.State = PlaceState.P2Watching);
        Case("cleaning after a ring", true, () => p.State = PlaceState.P6RangCleaning, () => p.State = PlaceState.P2Watching);
        Case("inspected again from watching", true, () => { p.State = PlaceState.P1Inspecting; p.Prior = PlaceState.P2Watching; }, () => { p.State = PlaceState.P2Watching; p.Prior = null; });
        Case("inspected again from partly", false, () => { p.State = PlaceState.P1Inspecting; p.Prior = PlaceState.P3PartialGap; }, () => { p.State = PlaceState.P2Watching; p.Prior = null; });
        Case("inspected for the first time", false, () => p.State = PlaceState.P1Inspecting, () => p.State = PlaceState.P2Watching);
    }

    [Fact]
    public void T6_the_writer_counts_the_time_and_writes_it_at_a_normal_end()
    {
        using var t = new TempDir();
        var now = T0;
        var o = new EngineOptions(t.Sub("cfg"), HistoryPeriod: Timeout.InfiniteTimeSpan);
        string file = Path.Combine(o.ConfigDir, "history", "watched.json");
        using (var e = new WatchEngine(o, () => now))
        {
            e.Load();
            e.AddPlace(t.Sub("a"));
            e.RunStartupInspection();
            var sw = Stopwatch.StartNew();
            e.HistoryTickForTest();
            Thread.Sleep(50);   // the writer's stopwatch is real: the wall time handed in moves with it
            now = T0 + sw.Elapsed;
            e.HistoryTickForTest();
            Assert.False(File.Exists(file));
        }
        double kept = Assert.Single(JsonNode.Parse(File.ReadAllText(file))!["seconds"]!.AsArray())!.GetValue<double>();
        Assert.InRange(kept, 0.04, 5);
    }
}
