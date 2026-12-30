using CcCanary.Core.Decoys;
using CcCanary.Core.Places;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>A drive root as a guarded place, through the engine. A scratch folder under the temp folder stands for the root; no real root is touched.</summary>
public class RootPlaceTests
{
    private static EngineOptions Opt(TempDir t) => new(t.Sub("cfg"), TimeSpan.FromSeconds(1));
    private static PlaceState StateOf(WatchEngine e, string place) =>
        e.BuildStatus("t", DateTimeOffset.Now).Places.Single(p => string.Equals(p.Path, place, StringComparison.OrdinalIgnoreCase)).State;
    private static string[] Rings(EngineOptions o) => RestartInP6Tests.RingLines(o);
    private static string[] RingPlaces(EngineOptions o) =>
        Rings(o).Select(l => System.Text.Json.JsonSerializer.Deserialize<RingRecord>(l)!.Place).ToArray();

    private static string Decoy(EngineOptions o, string place, int n) =>
        Path.Combine(place, LedgerStore.Load(o.LedgerFileFor(place)).Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);

    private static void Churn(string root, string tag)
    {
        for (int i = 0; i < 100; i++)
        {
            string sub = Path.Combine(root, "Apps", tag + i);
            Directory.CreateDirectory(sub);
            foreach (string f in new[] { Path.Combine(root, tag + i + ".txt"), Path.Combine(sub, "a.txt"), Path.Combine(sub, "b.txt") }) { File.WriteAllText(f, "x"); File.Delete(f); }
            Directory.Delete(sub);
        }
    }

    private static WatchEngine Started(EngineOptions o, params string[] places)
    {
        var e = new WatchEngine(o);
        e.Load();
        foreach (var p in places) Assert.Equal(AddPlaceResult.Added, e.AddPlace(p));
        e.RunStartupInspection();
        return e;
    }

    [Fact]
    public void A_root_rings_only_for_its_decoys_before_and_after_a_detection()
    {
        using var t = new TempDir();
        string root = t.Sub("root");
        t.Sub(Path.Combine("root", "Apps"));
        using var asRoot = PlacePaths.TreatAsRootForTest(root);
        var o = Opt(t);
        using var e = Started(o, root);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, root));
        var status = e.BuildStatus("t", DateTimeOffset.Now).Places.Single();
        Assert.Equal((12, 12), (status.UsableDecoys, status.TotalDecoys));   // the small set of the tests (PoolSetup.Heads)
        Assert.False(File.Exists(Path.Combine(root, DecoyPlan.HeadTopFileName)));

        Churn(root, "quiet");
        Thread.Sleep(500);
        Assert.Empty(Rings(o));
        e.InspectPeriodic();
        Assert.Equal(PlaceState.P2Watching, StateOf(e, root));

        File.Delete(Decoy(o, root, 0));
        Assert.True(Wait.Until(() => Rings(o).Length >= 1 && StateOf(e, root) == PlaceState.P6RangCleaning && e.QuietForTest()));
        int first = Rings(o).Length;

        Churn(root, "guard");
        File.WriteAllText(Path.Combine(root, "own.txt"), "x"); File.Delete(Path.Combine(root, "own.txt"));
        foreach (string own in new[] { "Config.Msi", "$Work", "Somebody" }) { Directory.CreateDirectory(Path.Combine(root, own)); Directory.Delete(Path.Combine(root, own)); }   // folders directly in the root
        Thread.Sleep(500);
        Assert.True(e.QuietForTest());
        Assert.Equal(first, Rings(o).Length);

        File.Delete(Decoy(o, root, 1));   // the second one (the first is gone, so this is the next)
        Assert.True(Wait.Until(() => Rings(o).Length > first));
    }

    // The placing stops half way (a folder of the tail's name appears): the half set must not pass for a guarded place at the next inspection.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_placing_that_stopped_half_way_leaves_nothing_and_is_done_anew(bool asRootPlace)
    {
        using var t = new TempDir();
        string root = t.Sub("root"), tail = Path.Combine(root, DecoyPlan.TailName);
        using var asRoot = asRootPlace ? PlacePaths.TreatAsRootForTest(root) : null;
        var o = Opt(t);
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(root));
        Action<string, string> once = (place, rel) => { if (place == root && rel == DecoyPlan.TailName) Directory.CreateDirectory(tail); };
        DecoyPlacer.BeforeItemForTest += once;
        try { e.RunStartupInspection(); } finally { DecoyPlacer.BeforeItemForTest -= once; }
        Assert.Equal(PlaceState.P4CannotPlace, StateOf(e, root));
        Assert.Equal(new[] { DecoyPlan.TailName }, Directory.EnumerateFileSystemEntries(root).Select(x => Path.GetFileName(x)));   // the other one's folder only
        Assert.False(File.Exists(o.LedgerFileFor(root)));

        Directory.Delete(tail);
        e.InspectPeriodic();
        Assert.Equal(PlaceState.P2Watching, StateOf(e, root));
        Assert.True(Directory.Exists(tail));
        var s = e.BuildStatus("t", DateTimeOffset.Now).Places.Single();
        Assert.Equal((12, 12), (s.UsableDecoys, s.TotalDecoys));
    }

    [Fact]
    public void Nothing_is_written_in_a_persons_folder_that_has_a_decoy_folders_name()
    {
        using var t = new TempDir();
        string root = t.Sub("root"), theirs = t.Sub(Path.Combine("root", "1000c000"));
        using var asRoot = PlacePaths.TreatAsRootForTest(root);
        var made = new List<string>();
        using var w = new FileSystemWatcher(theirs) { EnableRaisingEvents = true };
        w.Created += (_, c) => { lock (made) made.Add(c.Name ?? ""); };
        using var e = Started(Opt(t), root);
        Assert.Equal(PlaceState.P4CannotPlace, StateOf(e, root));
        Thread.Sleep(300);
        lock (made) Assert.Empty(made);
    }

    [Fact]
    public void A_root_and_a_folder_in_it_each_ring_for_their_own_decoys_only()
    {
        using var t = new TempDir();
        string root = t.Sub("root"), child = t.Sub(Path.Combine("root", "Data"));
        using var asRoot = PlacePaths.TreatAsRootForTest(root);
        var o = Opt(t);
        using var e = Started(o, root, child);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, root));
        Assert.Equal(PlaceState.P2Watching, StateOf(e, child));

        File.Delete(Decoy(o, child, 0));
        Assert.True(Wait.Until(() => StateOf(e, child) == PlaceState.P6RangCleaning && e.QuietForTest()));
        Thread.Sleep(500);
        Assert.All(RingPlaces(o), p => Assert.Equal(child, p, ignoreCase: true));
        Assert.Equal(PlaceState.P2Watching, StateOf(e, root));

        int before = Rings(o).Length;
        File.Delete(Decoy(o, root, 0));
        Assert.True(Wait.Until(() => StateOf(e, root) == PlaceState.P6RangCleaning && e.QuietForTest()));
        Thread.Sleep(500);
        Assert.All(RingPlaces(o).Skip(before), p => Assert.Equal(root, p, ignoreCase: true));
    }

    [Fact]
    public void The_history_of_a_root_is_kept_for_the_two_decoy_folders_only()
    {
        using var t = new TempDir();
        string root = t.Sub("root");
        using var asRoot = PlacePaths.TreatAsRootForTest(root);
        using var e = new WatchEngine(Opt(t));
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(root));
        Assert.True(e.UnderAPlace(Path.Combine(root, "1000c000")));
        Assert.True(e.UnderAPlace(Path.Combine(root, "1000c000", "1000c001.txt")));
        Assert.True(e.UnderAPlace(Path.Combine(root, DecoyPlan.TailName, "x")));
        Assert.False(e.UnderAPlace(root));
        Assert.False(e.UnderAPlace(Path.Combine(root, "own.txt")));
        Assert.False(e.UnderAPlace(Path.Combine(root, "Apps", "deep", "own.txt")));
        Assert.False(e.UnderAPlace(Path.Combine(root, "1000c000x")));
        Assert.False(e.UnderAPlace(Path.GetPathRoot(root)!));   // a drive root cannot be renamed
        Assert.True(e.UnderAPlace(t.Path));                      // a folder above a place can
    }

    [Fact]
    public void The_service_argument_refuses_what_a_person_is_refused()
    {
        using var t = new TempDir();
        using var e = new WatchEngine(Opt(t));
        string place = t.Sub("place");
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        foreach (var (path, why) in new[]
        {
            (@"Q:\", PlaceRefusal.DriveRoot),
            (Environment.GetFolderPath(Environment.SpecialFolder.Windows), PlaceRefusal.SystemFolder),
            (Path.Combine(place, "1000c000"), PlaceRefusal.DecoyFolder),
            (@"\\server\share\folder", PlaceRefusal.NotFullPath),
        })
        {
            Assert.Equal(AddPlaceResult.Invalid, e.AddPlace(path, out var refusal));
            Assert.Equal(why, refusal);
            Assert.Equal(AddPlaceKind.Refused, e.AddPlaceChecked(path).Kind);
        }
        Assert.Single(e.BuildStatus("t", DateTimeOffset.Now).Places);
    }

    [Fact]
    public void Removing_a_root_takes_the_decoys_and_nothing_else()
    {
        using var t = new TempDir();
        string root = t.Sub("root");
        File.WriteAllText(Path.Combine(root, "own.txt"), "mine");
        using var asRoot = PlacePaths.TreatAsRootForTest(root);
        using var e = Started(Opt(t), root);
        var rep = e.RemovePlace(root);
        Assert.Equal(RemovePlaceKind.Removed, rep.Kind);
        Assert.Equal(new[] { "own.txt" }, Directory.EnumerateFileSystemEntries(root).Select(p => Path.GetFileName(p)));
    }
}
