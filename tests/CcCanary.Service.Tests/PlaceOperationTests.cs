using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Places;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>"場所を足す" / "場所を外す" through the admin pipe (the confirmation exe's road) and the engine under it. Every folder is a temporary one; the test deletes only what it made.</summary>
public class PlaceOperationTests
{
    private static AdminRequest Add(string? place, string? pw = AdminHarness.Pw) => new(AdminProtocol.AddPlaceKind, pw, Place: place);
    private static AdminRequest Remove(string? place, string? pw = AdminHarness.Pw) => new(AdminProtocol.RemovePlaceKind, pw, Place: place);

    private static string[] Everything(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static string PersonsFolder(AdminHarness h, string name)
    {
        string p = h.T.Sub(name);
        File.WriteAllText(Path.Combine(p, "user.txt"), "the person's own file");
        Directory.CreateDirectory(Path.Combine(p, "sub"));
        File.WriteAllText(Path.Combine(p, "sub", "inner.txt"), "own, too");
        return p;
    }

    private static readonly string[] OwnOnly = { "sub", Path.Combine("sub", "inner.txt"), "user.txt" };

    private static PlaceStatus? Find(AdminHarness h, string place) =>
        h.Status().Places.FirstOrDefault(p => string.Equals(p.Path, place, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task Adding_a_place_with_the_right_password_places_decoys_records_them_and_starts_watching()
    {
        using var h = new AdminHarness();
        string second = PersonsFolder(h, "second");

        var call = await h.Send(Add(second));

        Assert.True(call.IsOk, call.Detail);
        Assert.Equal(AdminResult.Done, call.Response!.Result);
        var st = Find(h, second);
        Assert.NotNull(st);
        Assert.Equal(PlaceState.P2Watching, st!.State);
        Assert.Equal(PoolSetup.Heads, st.UsableDecoys);
        Assert.Equal(LedgerLoadStatus.Ok, LedgerStore.Load(h.Opt.LedgerFileFor(second)).Status);
        Assert.True(Directory.Exists(Path.Combine(second, "1000c000")));
        Assert.Equal("the person's own file", File.ReadAllText(Path.Combine(second, "user.txt")));
        // the list on disk has it too (the next start finds it)
        var saved = PlaceStore.Load(h.Opt.PlacesFile);
        Assert.Contains(saved.List!.Places, e => string.Equals(e.Path, second, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, h.Status().Places.Count);
        Assert.Equal(PlaceState.P2Watching, h.Status().Places.First(p => p.Path == h.Place).State);   // the first place is as it was
    }

    [Fact]
    public async Task A_wrong_password_or_none_set_or_no_folder_changes_nothing()
    {
        using var h = new AdminHarness();
        string second = PersonsFolder(h, "second");
        var before = Everything(second);

        var wrong = await h.Send(Add(second, "not-the-password"));
        Assert.Equal(AdminResult.WrongPassword, wrong.Response!.Result);
        var none = await h.Send(Add(second, null));
        Assert.Equal(AdminResult.WrongPassword, none.Response!.Result);
        var noFolder = await h.Send(Add(null));
        Assert.Equal(AdminResult.BadRequest, noFolder.Response!.Result);
        var blank = await h.Send(Add("  "));
        Assert.Equal(AdminResult.BadRequest, blank.Response!.Result);

        Assert.Equal(before, Everything(second));                 // no decoy was placed
        Assert.Null(Find(h, second));
        Assert.False(File.Exists(h.Opt.LedgerFileFor(second)));
        Assert.Single(h.Status().Places);

        using var fresh = new AdminHarness(setPassword: false);
        string other = PersonsFolder(fresh, "other");
        var notSet = await fresh.Send(Add(other));
        Assert.Equal(AdminResult.PasswordNotSet, notSet.Response!.Result);
        Assert.Equal(OwnOnly, Everything(other));
    }

    [Fact]
    public async Task Folders_that_cannot_be_guarded_are_refused_and_nothing_is_changed()
    {
        using var h = new AdminHarness();
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string users = Path.Combine(Path.GetPathRoot(win)!, "Users");
        var names = new Dictionary<string, string>
        {
            ["drive root"] = @"Q:\",   // a drive this machine does not have: no real root is ever asked of the service
            ["Windows"] = win,
            ["inside Windows"] = Path.Combine(win, "System32"),
            ["Program Files"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["Users"] = users,
            ["a profile"] = Path.Combine(users, "someone"),
            ["own settings place"] = h.Opt.ConfigDir,
            ["inside own settings place"] = Path.Combine(h.Opt.ConfigDir, "ledgers"),
            ["relative"] = "folder\\sub",
            ["network"] = @"\\server\share\folder",
            ["missing"] = Path.Combine(h.T.Path, "nope"),
            ["already listed"] = h.Place,
        };
        foreach (var (what, path) in names)
        {
            var call = await h.Send(Add(path));
            Assert.True(call.IsOk, what + ": " + call.Detail);
            Assert.True(call.Response!.Result == AdminResult.Refused, what + " -> " + call.Response.Result + " " + call.Response.Message);
            Assert.False(string.IsNullOrWhiteSpace(call.Response.Message), what);
        }
        Assert.Single(h.Status().Places);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.False(Directory.Exists(Path.Combine(h.Opt.ConfigDir, "ledgers", "nothing")));
    }

    [Fact]
    public async Task The_limit_on_the_number_of_places_is_kept()
    {
        using var h = new AdminHarness(placeLimit: 1);
        string second = PersonsFolder(h, "second");
        var call = await h.Send(Add(second));
        Assert.Equal(AdminResult.Refused, call.Response!.Result);
        Assert.Contains("1 か所", call.Response.Message);
        Assert.Equal(OwnOnly, Everything(second));
        Assert.Single(h.Status().Places);
    }

    [Fact]
    public async Task Removing_a_place_takes_away_its_own_decoys_only_and_the_other_place_is_untouched()
    {
        using var h = new AdminHarness();
        string second = PersonsFolder(h, "second");
        Assert.Equal(AdminResult.Done, (await h.Send(Add(second))).Response!.Result);
        var firstBefore = Everything(h.Place);

        var call = await h.Send(Remove(second));

        Assert.True(call.IsOk, call.Detail);
        Assert.Equal(AdminResult.Done, call.Response!.Result);
        Assert.Equal(OwnOnly, Everything(second));                              // only the person's own things are left
        Assert.Equal("the person's own file", File.ReadAllText(Path.Combine(second, "user.txt")));
        Assert.Null(Find(h, second));
        Assert.False(File.Exists(h.Opt.LedgerFileFor(second)));                 // the record went with the decoys
        Assert.False(File.Exists(h.Opt.LedgerFileFor(second) + ".left"));
        var saved = PlaceStore.Load(h.Opt.PlacesFile);
        Assert.DoesNotContain(saved.List!.Places, e => string.Equals(e.Path, second, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(firstBefore, Everything(h.Place));                         // the other place keeps every decoy
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.Equal(PoolSetup.Heads, h.Status().Places.Single().UsableDecoys);
        Assert.Contains(h.Engine.Changes, c => c.Place == second && c.Event == PlaceEvent.RemovePlace && c.To == PlaceState.P0NotListed);

        var again = await h.Send(Remove(second));
        Assert.Equal(AdminResult.Refused, again.Response!.Result);              // not in the list any more
    }

    [Fact]
    public async Task Removing_with_a_wrong_password_or_a_folder_that_is_not_listed_changes_nothing()
    {
        using var h = new AdminHarness();
        string second = PersonsFolder(h, "second");
        Assert.Equal(AdminResult.Done, (await h.Send(Add(second))).Response!.Result);
        var before = Everything(second);

        Assert.Equal(AdminResult.WrongPassword, (await h.Send(Remove(second, "not-the-password"))).Response!.Result);
        Assert.Equal(AdminResult.BadRequest, (await h.Send(Remove(null))).Response!.Result);
        Assert.Equal(AdminResult.Refused, (await h.Send(Remove(Path.Combine(h.T.Path, "not-listed")))).Response!.Result);

        Assert.Equal(before, Everything(second));
        Assert.Equal(PlaceState.P2Watching, Find(h, second)!.State);
        Assert.Equal(PoolSetup.Heads, Find(h, second)!.UsableDecoys);
        Assert.Equal(LedgerLoadStatus.Ok, LedgerStore.Load(h.Opt.LedgerFileFor(second)).Status);
    }

    [Fact]
    public async Task A_place_can_be_added_again_after_it_was_removed()
    {
        using var h = new AdminHarness();
        string second = PersonsFolder(h, "second");
        Assert.Equal(AdminResult.Done, (await h.Send(Add(second))).Response!.Result);
        Assert.Equal(AdminResult.Done, (await h.Send(Remove(second))).Response!.Result);
        Assert.Equal(AdminResult.Done, (await h.Send(Add(second + "\\"))).Response!.Result);   // a trailing separator is the same folder
        var st = Find(h, second)!;
        Assert.Equal(PlaceState.P2Watching, st.State);
        Assert.Equal(PoolSetup.Heads, st.UsableDecoys);
    }

    [Fact]
    public async Task A_place_in_the_middle_of_a_detection_cannot_be_removed_but_a_new_place_can_be_added()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        var onDisk = Everything(h.Place);

        var call = await h.Send(Remove(h.Place));

        Assert.Equal(AdminResult.Refused, call.Response!.Result);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);                  // still listed, still waiting for the person's decision
        Assert.Equal(onDisk, Everything(h.Place));                              // no decoy was taken away

        string second = PersonsFolder(h, "second");
        var add = await h.Send(Add(second));                                    // guarding more is allowed in an alert
        Assert.Equal(AdminResult.Done, add.Response!.Result);
        Assert.Equal(PlaceState.P2Watching, Find(h, second)!.State);
        // while the alert lasts, the new (healthy) place cannot be removed either: only places that failed inspection can
        Assert.Equal(AdminResult.Refused, (await h.Send(Remove(second))).Response!.Result);
    }

    [Fact]
    public void Decoys_that_changed_before_the_removal_stay_with_their_folders_and_are_written_to_the_side_file()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1));
        string place = t.Sub("place");
        File.WriteAllText(Path.Combine(place, "user.txt"), "own");
        var placed = DecoyPlacer.Place(place);
        LedgerStore.Save(o.LedgerFileFor(place), placed.Ledger);
        var head = placed.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile);
        string tampered = Path.Combine(place, head.Rel);
        File.WriteAllText(tampered, "someone wrote here before the service started");
        string stranger = Path.Combine(place, DecoyPlan.TailName, "stranger.txt");
        File.WriteAllText(stranger, "not ours");
        File.Delete(Path.Combine(place, placed.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile && e != head).Rel));   // gone already

        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();   // finds the gaps, starts the watch (the removal must let it go first)
        var rep = e.RemovePlace(place);

        Assert.Equal(RemovePlaceKind.RemovedWithLeftovers, rep.Kind);
        Assert.NotNull(rep.Kept);
        Assert.Contains(rep.Kept!, k => k.Rel == head.Rel);
        Assert.Contains(rep.Kept!, k => k.Rel == head.Rel.Split('\\')[0]);   // its folder
        Assert.Contains(rep.Kept!, k => k.Rel == DecoyPlan.TailName);         // the folder with a stranger in it
        Assert.Equal("someone wrote here before the service started", File.ReadAllText(tampered));
        Assert.Equal("not ours", File.ReadAllText(stranger));
        Assert.Equal("own", File.ReadAllText(Path.Combine(place, "user.txt")));
        Assert.True(rep.Removed > 0);
        Assert.True(rep.AlreadyGone >= 1);
        // everything else of ours is gone: what is left is the person's file, the kept folders and what is inside them
        var left = Directory.EnumerateDirectories(place).Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { head.Rel.Split('\\')[0], DecoyPlan.TailName }.OrderBy(x => x), left.OrderBy(x => x));
        // the record: the old one is gone, the side file holds only what was kept
        Assert.False(File.Exists(o.LedgerFileFor(place)));
        var side = LedgerStore.Load(o.LedgerFileFor(place) + ".left");
        Assert.Equal(LedgerLoadStatus.Ok, side.Status);
        Assert.Equal(rep.Kept!.Select(k => k.Rel).OrderBy(x => x), side.Ledger!.Entries.Select(x => x.Rel).OrderBy(x => x));
        Assert.Empty(e.BuildStatus("t", DateTimeOffset.Now).Places);          // it left the list
        Assert.Contains(e.Notes, n => n.Contains("kept"));
    }

    [Fact]
    public void A_place_with_no_record_just_leaves_the_list_and_nothing_is_taken_away()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1));
        string place = t.Sub("place");
        var placed = DecoyPlacer.Place(place);     // decoys on disk, but no record was ever saved for them
        var before = Everything(place);
        using var e = new WatchEngine(o);
        e.Load();
        e.AddPlace(place);   // not inspected: P1, no record

        var rep = e.RemovePlace(place);

        Assert.Equal(RemovePlaceKind.RemovedNothingTaken, rep.Kind);
        Assert.Equal(before, Everything(place));
        Assert.Empty(e.BuildStatus("t", DateTimeOffset.Now).Places);
        Assert.Equal(placed.Ledger.Entries.Count, before.Length);
    }

    [Fact]
    public void A_place_that_is_gone_leaves_the_list_and_its_record_is_kept()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1));
        string place = t.Sub("place");
        LedgerStore.Save(o.LedgerFileFor(place), DecoyPlacer.Place(place).Ledger);
        using var e = new WatchEngine(o);
        e.Load();
        e.AddPlace(place);
        Directory.Delete(place, true);   // the test's own folder

        var rep = e.RemovePlace(place);

        Assert.Equal(RemovePlaceKind.RemovedNothingTaken, rep.Kind);
        Assert.True(File.Exists(o.LedgerFileFor(place)));
        Assert.Empty(e.BuildStatus("t", DateTimeOffset.Now).Places);
    }
}
