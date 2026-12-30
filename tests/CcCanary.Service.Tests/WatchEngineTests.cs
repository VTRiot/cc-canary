using System.Security.AccessControl;
using System.Security.Principal;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Places;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

public class WatchEngineTests
{
    // A short hold keeps the tests quick: a ring releases the other side after this long.
    private static EngineOptions Opt(TempDir t) => new(t.Sub("cfg"), TimeSpan.FromSeconds(1));

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);

    private static PlaceStatus Only(StatusResponse r) => Assert.Single(r.Places);

    private static string FirstHeadFile(EngineOptions o, string place)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel);
    }

    private static string NthHeadFile(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    private static string[] RingLines(EngineOptions o) =>
        RestartInP6Tests.RingLines(o);   // read with sharing allowed: the service may be appending at this moment

    private static WatchEngine Started(EngineOptions o, params string[] places)
    {
        var e = new WatchEngine(o);
        e.Load();
        foreach (var p in places) Assert.Equal(AddPlaceResult.Added, e.AddPlace(p));
        e.RunStartupInspection();
        return e;
    }

    [Fact]
    public void Before_the_startup_inspection_ends_the_product_is_inspecting_and_the_place_is_P1()
    {
        using var t = new TempDir();
        using var e = new WatchEngine(Opt(t));
        e.AddPlace(t.Sub("place"));
        var s = Status(e);
        Assert.Equal(OverallState.S2Inspecting, s.Overall);
        Assert.Equal(PlaceState.P1Inspecting, Only(s).State);
        Assert.Null(Only(s).LastChecked);
    }

    [Fact]
    public async Task A_place_gets_decoys_and_the_product_is_watching_and_the_pipe_says_so()
    {
        using var t = new TempDir();
        var o = Opt(t) with { Plan = null };   // the full set, as the product places it
        string place = t.Sub("place");
        using var e = Started(o, place);

        var s = Status(e);
        Assert.Equal(OverallState.S3Watching, s.Overall);
        Assert.Equal(ServiceCondition.Watching, s.Condition);
        var ps = Only(s);
        Assert.Equal(PlaceState.P2Watching, ps.State);
        Assert.Equal(256, ps.UsableDecoys);
        Assert.Equal(256, ps.TotalDecoys);
        Assert.NotNull(ps.LastChecked);
        Assert.True(Directory.Exists(Path.Combine(place, "1000c000")));
        Assert.Equal(LedgerLoadStatus.Ok, LedgerStore.Load(o.LedgerFileFor(place)).Status);

        string pipe = "CcCanaryTest." + Guid.NewGuid().ToString("N");
        await using var server = new StatusPipeServer(pipe, () => Status(e), restrictToLogonUsers: false);
        server.Start();
        var read = await StatusPipeClient.ReadStatusAsync(pipe, TimeSpan.FromSeconds(5));
        Assert.True(read.IsOk, read.Detail);
        Assert.Equal(OverallState.S3Watching, read.Response!.Overall);
        var rp = Only(read.Response);
        Assert.Equal(place, rp.Path);
        Assert.Equal(PlaceState.P2Watching, rp.State);
        Assert.Equal(256, rp.UsableDecoys);
        Assert.Equal(256, rp.TotalDecoys);
    }

    [Fact]
    public void A_decoy_deleted_by_another_process_makes_the_place_P6_the_product_alert_and_one_line_in_the_record()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);

        kids.Delete(decoy);
        Assert.True(Wait.Until(() => Only(Status(e)).State == PlaceState.P6RangCleaning), "the place did not become P6");
        var s = Status(e);
        Assert.Equal(OverallState.S5Alert, s.Overall);
        Assert.Equal(ServiceCondition.Alert, s.Condition);
        Assert.Equal(TrayIcon.Alert, s.Tray);

        // Let the other side's delete finish (the hold ends by itself) and the follow-up notices come in: still one ring, one line.
        Assert.True(Wait.Until(() => !File.Exists(decoy)), "the delete did not finish");
        Thread.Sleep(500);
        var lines = RingLines(o);
        var line = Assert.Single(lines);
        var rec = System.Text.Json.JsonSerializer.Deserialize<RingRecord>(line)!;
        Assert.Equal(place, rec.Place);
        Assert.Equal(decoy, rec.DecoyPath);
        Assert.StartsWith("1000c", rec.Decoy);
        Assert.True(rec.Time > DateTimeOffset.Now.AddMinutes(-5) && rec.Time <= DateTimeOffset.Now);
        Assert.Contains(rec.Source, new[] { "Lock", "Change" });
        if (rec.Source == "Lock" && rec.AccessMode is not null) Assert.Contains("DELETE", rec.AccessNames);

        // The alert survives a periodic inspection (P6 is not inspected away) and is saved for the next start.
        e.InspectPeriodic();
        Assert.Equal(PlaceState.P6RangCleaning, Only(Status(e)).State);
        Assert.Equal(PlaceState.P6RangCleaning, Assert.Single(PlaceStore.Load(o.PlacesFile).List!.Places).State);
    }

    [Fact]
    public void A_second_decoy_touched_after_the_first_ring_was_handled_rings_again_in_P6_and_the_tail_of_the_first_is_not_a_ring()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = Started(o, place);
        string first = NthHeadFile(o, place, 0), second = NthHeadFile(o, place, 1);

        kids.Delete(first);
        Assert.True(Wait.Until(() => Only(Status(e)).State == PlaceState.P6RangCleaning), "the place did not become P6");
        Assert.True(Wait.Until(() => !File.Exists(first)), "the first delete did not finish");
        Assert.True(Wait.Until(() => RingLines(o).Length == 1));
        Thread.Sleep(400);                                    // the delete's own notices (after the hold) come in: the same incident, not a new ring
        Assert.Single(RingLines(o));

        kids.Delete(second);                                  // another tool (or the same one again) goes on in the place that is already P6
        Assert.True(Wait.Until(() => RingLines(o).Length == 2), "the second decoy did not ring in P6");
        Assert.True(Wait.Until(() => !File.Exists(second)));
        Thread.Sleep(400);
        var lines = RingLines(o);
        Assert.Equal(2, lines.Length);
        var rec = System.Text.Json.JsonSerializer.Deserialize<RingRecord>(lines[1])!;
        Assert.Equal(second, rec.DecoyPath);
        Assert.Equal(PlaceState.P6RangCleaning, Only(Status(e)).State);
    }

    [Fact]
    public void A_decoy_whose_lock_broke_without_a_delete_is_locked_again_in_P6_and_rings_again_when_touched_again()
    {
        using var t = new TempDir();
        var o = Opt(t) with { Plan = null };   // the full set: every one of its locks
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = Started(o, place);
        string decoy = NthHeadFile(o, place, 3);
        string other = NthHeadFile(o, place, 4);

        Assert.True(kids.Touch(decoy).WaitForExit(10000), "the touch did not finish");
        Assert.True(Wait.Until(() => Only(Status(e)).State == PlaceState.P6RangCleaning), "the place did not become P6");
        Assert.True(File.Exists(decoy));
        // The broken lock is spent; the place stays P6 (nothing inspects it), yet the decoy is locked again and counts as usable.
        Assert.True(Wait.Until(() => Only(Status(e)).UsableDecoys == 256), "the broken lock was not taken again");
        Assert.Single(RingLines(o));

        Assert.True(kids.Touch(decoy).WaitForExit(10000));
        Assert.True(Wait.Until(() => RingLines(o).Length == 2), "the same decoy touched again did not ring");
        Assert.True(kids.Touch(other).WaitForExit(10000));
        Assert.True(Wait.Until(() => RingLines(o).Length == 3), "another decoy touched later did not ring");
        Assert.True(Wait.Until(() => Only(Status(e)).UsableDecoys == 256), "the locks were not taken again after the later rings");
    }

    [Fact]
    public void A_place_that_cannot_be_written_is_P4_and_is_inspected_again_when_it_can()
    {
        // The deny rule is put on a folder that has no decoys yet: changing the rules of a folder that holds decoys passes the change on to
        // every decoy, which opens each one and rings (measured while writing this test).
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        var dir = new DirectoryInfo(place);
        var me = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny);
        var acl = dir.GetAccessControl();
        acl.AddAccessRule(deny);
        dir.SetAccessControl(acl);
        try
        {
            using var e = Started(o, place);
            var s = Status(e);
            Assert.Equal(PlaceState.P4CannotPlace, Only(s).State);
            Assert.Equal(OverallState.S4PartiallyWatching, s.Overall);
            Assert.Equal(0, Only(s).UsableDecoys);
            Assert.False(Directory.Exists(Path.Combine(place, "1000c000")));
            Assert.Empty(Directory.GetFileSystemEntries(place)); // the probe file is gone too

            acl = dir.GetAccessControl();
            acl.RemoveAccessRule(deny);
            dir.SetAccessControl(acl);
            e.InspectPeriodic();
            Assert.Equal(PlaceState.P2Watching, Only(Status(e)).State);
            Assert.Equal(OverallState.S3Watching, Status(e).Overall);
        }
        finally
        {
            acl = dir.GetAccessControl();
            acl.RemoveAccessRule(deny);
            dir.SetAccessControl(acl);
        }
    }

    [Fact]
    public void A_place_that_stops_being_writable_is_P4_keeps_its_watch_and_a_ring_there_is_still_a_detection()
    {
        using var t = new TempDir();
        bool broken = false;
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), WriteProbe: _ => broken ? "denied (test)" : null);
        string place = t.Sub("place");
        using var kids = new ChildSet();
        using var e = Started(o, place);
        Assert.Equal(PlaceState.P2Watching, Only(Status(e)).State);

        broken = true;
        e.InspectPeriodic();
        var s = Status(e);
        Assert.Equal(PlaceState.P4CannotPlace, Only(s).State);
        Assert.Equal(OverallState.S4PartiallyWatching, s.Overall);
        Assert.Equal(PoolSetup.Heads, Only(s).UsableDecoys); // the decoys still protect

        kids.Delete(FirstHeadFile(o, place));
        Assert.True(Wait.Until(() => Only(Status(e)).State == PlaceState.P6RangCleaning), "a ring in P4 did not make the place P6");
        Assert.Equal(OverallState.S5Alert, Status(e).Overall);
    }

    [Fact]
    public void A_place_that_does_not_exist_is_P7_the_product_is_partial_and_it_recovers_once_the_folder_is_there()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = Path.Combine(t.Path, "not_yet");
        using var e = Started(o, place);
        var s = Status(e);
        Assert.Equal(PlaceState.P7Unknown, Only(s).State);
        Assert.Equal(OverallState.S4PartiallyWatching, s.Overall);
        Assert.Equal(0, Only(s).UsableDecoys);

        Directory.CreateDirectory(place);
        e.InspectPeriodic();
        Assert.Equal(PlaceState.P2Watching, Only(Status(e)).State);
    }

    [Fact]
    public void A_missing_decoy_is_a_gap_P3_and_is_not_put_back_by_itself()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        string decoy;
        using (var e1 = Started(o, place))
        {
            Assert.Equal(PlaceState.P2Watching, Only(Status(e1)).State);
            decoy = FirstHeadFile(o, place);
        }
        File.Delete(decoy); // the first engine is gone, so nothing watched this

        using var e2 = new WatchEngine(o);
        e2.Load();
        Assert.Equal(PlaceState.P1Inspecting, Only(Status(e2)).State); // a saved place starts the new run un-inspected
        e2.RunStartupInspection();
        var s = Status(e2);
        Assert.Equal(PlaceState.P3PartialGap, Only(s).State);
        Assert.Equal(OverallState.S4PartiallyWatching, s.Overall);
        Assert.Equal(PoolSetup.Heads - 1, Only(s).UsableDecoys);
        Assert.False(File.Exists(decoy));
    }

    [Fact]
    public void A_decoy_whose_content_changed_while_nobody_watched_is_a_gap()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        string decoy;
        using (var e1 = Started(o, place)) decoy = FirstHeadFile(o, place);
        File.AppendAllText(decoy, "x");
        using var e2 = Started(o);
        Assert.Equal(PlaceState.P3PartialGap, Only(Status(e2)).State);
    }

    [Fact]
    public void Existing_items_with_a_decoy_name_stop_the_placing_and_stay_untouched()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string place = t.Sub("place");
        string mine = Path.Combine(place, "1000c000");
        File.WriteAllText(mine, "mine");
        using var e = Started(o, place);
        Assert.Equal(PlaceState.P4CannotPlace, Only(Status(e)).State);
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.False(Directory.Exists(Path.Combine(place, DecoyPlan.TailName)));
    }

    [Fact]
    public void The_same_place_is_listed_once_and_a_relative_path_is_refused()
    {
        using var t = new TempDir();
        using var e = new WatchEngine(Opt(t));
        string place = t.Sub("place");
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        Assert.Equal(AddPlaceResult.AlreadyListed, e.AddPlace(place.ToUpperInvariant() + "\\"));
        Assert.Equal(AddPlaceResult.Invalid, e.AddPlace("relative\\folder"));
        Assert.Equal(AddPlaceResult.Invalid, e.AddPlace(""));
        Assert.Single(Status(e).Places);
    }

    [Fact]
    public void A_place_added_later_is_inspected_on_its_own_and_both_are_watched()
    {
        using var t = new TempDir();
        var o = Opt(t);
        string a = t.Sub("a"), b = t.Sub("b");
        using var e = Started(o, a);
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(b));
        e.InspectPlace(b);
        var s = Status(e);
        Assert.Equal(2, s.Places.Count);
        Assert.All(s.Places, p => Assert.Equal(PlaceState.P2Watching, p.State));
        Assert.Equal(OverallState.S3Watching, s.Overall);
        Assert.Equal(2, PlaceStore.Load(o.PlacesFile).List!.Places.Count);
    }

    [Fact]
    public void A_corrupt_places_list_is_set_aside_and_the_service_starts_with_no_places()
    {
        using var t = new TempDir();
        var o = Opt(t);
        File.WriteAllText(o.PlacesFile, "{ not json");
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Empty(Status(e).Places);
        Assert.True(File.Exists(o.PlacesFile + ".corrupt"));
        Assert.False(File.Exists(o.PlacesFile));
        Assert.Contains(e.Notes, n => n.Contains("corrupt"));
    }

    [Fact]
    public void No_places_at_all_is_not_watching()
    {
        using var t = new TempDir();
        using var e = Started(Opt(t));
        var s = Status(e);
        Assert.Equal(OverallState.S4PartiallyWatching, s.Overall);
        Assert.Empty(s.Places);
    }

    [Fact]
    public void Access_masks_are_named()
    {
        Assert.Equal(new[] { "DELETE", "SYNCHRONIZE" }, WatchEngine.AccessNames(0x110000));
    }
}

public class ServiceOptionsTests
{
    [Fact]
    public void Options_are_read_and_places_can_repeat()
    {
        var o = ServiceOptions.Parse(new[] { "--pipe-name", "p", "--run-for", "5", "--config-dir", "C:\\x\\cfg", "--add-place", "C:\\a", "--add-place", "C:\\b", "--inspect-interval", "30" });
        Assert.Equal("p", o.PipeName);
        Assert.Equal(5, o.RunForSeconds);
        Assert.Equal("C:\\x\\cfg", o.ConfigDir);
        Assert.Equal(new[] { "C:\\a", "C:\\b" }, o.AddPlaces);
        Assert.Equal(30, o.InspectIntervalSeconds);
    }

    [Fact]
    public void Defaults_are_used_when_nothing_is_given()
    {
        var o = ServiceOptions.Parse(Array.Empty<string>());
        Assert.Equal(IpcProtocol.DefaultPipeName, o.PipeName);
        Assert.Null(o.RunForSeconds);
        Assert.Equal(EngineOptions.DefaultConfigDir, o.ConfigDir);
        Assert.Empty(o.AddPlaces);
        Assert.Equal(600, o.InspectIntervalSeconds);
    }
}
