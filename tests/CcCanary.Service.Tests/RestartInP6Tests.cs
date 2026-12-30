using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Places;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// N27: a place that was P6 (a decoy rang, the clean-up is not done) when the service stopped is guarded again when the service starts: the locks and change notices over the decoys that are still there,
/// and the deletion of an ordinary file as a signal. The place stays P6. Test folders and children the test starts itself only.
/// </summary>
public class RestartInP6Tests
{
    private static EngineOptions Opt(TempDir t) => new(t.Sub("cfg"), TimeSpan.FromSeconds(1));
    internal static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);
    internal static PlaceStatus Only(WatchEngine e) => Assert.Single(Status(e).Places);

    internal static string Head(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    internal static string[] RingLines(EngineOptions o)
    {
        if (!File.Exists(o.RingsFile)) return Array.Empty<string>();
        using var fs = new FileStream(o.RingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);   // the service may be appending at this moment
        using var sr = new StreamReader(fs);
        string all = sr.ReadToEnd();
        int lastNl = all.LastIndexOf('\n');
        if (lastNl < 0) return Array.Empty<string>();   // not even the first line has reached its newline
        // only lines the writer ended with its newline: a last piece without one is still being written (not a record yet)
        return all.Substring(0, lastNl).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
    }

    /// <summary>The first run: a decoy is deleted, the place is P6 and saved so, the service stops. Returns the options for the second run (the same folder).</summary>
    internal static void FirstRunEndsInP6(EngineOptions o, string place, ChildSet kids)
    {
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        string first = Head(o, place, 0);
        kids.Delete(first);
        Assert.True(Wait.Until(() => Only(e).State == PlaceState.P6RangCleaning), "the place did not become P6");
        Assert.True(Wait.Until(() => !File.Exists(first)), "the delete did not finish");
        Assert.True(Wait.Until(() => RingLines(o).Length == 1 && !e.AnswersRunning));
        Assert.True(Wait.Until(() => PlaceStore.Load(o.PlacesFile).List!.Places.Single().State == PlaceState.P6RangCleaning), "P6 was not saved");
        Thread.Sleep(400);   // the delete's own notices come in
        Assert.Single(RingLines(o));
    }

    internal static WatchEngine Restarted(EngineOptions o)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
        e.RunStartupInspection();
        return e;
    }

    [Fact]
    public void After_a_restart_a_P6_place_stays_P6_and_a_decoy_touched_now_rings()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        FirstRunEndsInP6(o, place, kids);

        using var e = Restarted(o);
        Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
        Assert.True(Only(e).UsableDecoys == PoolSetup.Heads - 1, "the decoys that are still there are not locked: " + Only(e).UsableDecoys + " notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(OverallState.S5Alert, Status(e).Overall);

        string second = Head(o, place, 1);
        kids.Delete(second);
        Assert.True(Wait.Until(() => RingLines(o).Length == 2), "a decoy deleted after the restart did not ring: notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
        Assert.Equal(second, System.Text.Json.JsonSerializer.Deserialize<RingRecord>(RingLines(o)[1])!.DecoyPath);
    }

    [Fact]
    public void After_a_restart_the_deletion_of_an_ordinary_file_in_a_P6_place_is_a_signal()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        using var kids = new ChildSet();
        FirstRunEndsInP6(o, place, kids);

        using var e = Restarted(o);
        File.Delete(real);
        Assert.True(Wait.Until(() => RingLines(o).Any(l => l.Contains("RealFileDelete"))), "the ordinary file deleted after the restart was not a signal: notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
    }

    [Fact]
    public void After_a_restart_a_P6_place_that_is_gone_is_P7_and_one_with_no_usable_record_stays_P6_unguarded_until_the_record_is_back()
    {
        // gone
        using (var t = new TempDir())
        {
            var o = Opt(t);
            string place = t.Sub("place");
            using var kids = new ChildSet();
            FirstRunEndsInP6(o, place, kids);
            Directory.Move(place, place + "_moved");
            using var e = Restarted(o);
            Assert.Equal(PlaceState.P7Unknown, Only(e).State);
            Assert.Contains(e.Changes, c => c.From == PlaceState.P6RangCleaning && c.To == PlaceState.P7Unknown && c.Event == PlaceEvent.PlaceVanished);
        }
        // no record: the alert is not hidden, nothing is guarded, a note says so; the periodic inspection guards it once the record is back
        using (var t = new TempDir())
        {
            var o = Opt(t);
            string place = t.Sub("place");
            using var kids = new ChildSet();
            FirstRunEndsInP6(o, place, kids);
            string lf = o.LedgerFileFor(place);
            File.Move(lf, lf + ".aside");
            using var e = Restarted(o);
            Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
            Assert.Equal(0, Only(e).UsableDecoys);
            Assert.Contains(e.Notes, n => n.Contains("not guarded"));
            e.InspectPeriodic();
            Assert.Equal(0, Only(e).UsableDecoys);   // still no record: still unguarded, still P6
            Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);

            File.Move(lf + ".aside", lf);
            e.InspectPeriodic();
            Assert.Equal(PlaceState.P6RangCleaning, Only(e).State);
            Assert.True(Only(e).UsableDecoys == PoolSetup.Heads - 1, "the periodic inspection did not guard the place: " + Only(e).UsableDecoys);
        }
    }
}
