using CcCanary.Core.Decoys;
using CcCanary.Core.Places;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Places;

/// <summary>
/// A drive root as a guarded place. Strings only for "Q:\" (a drive this machine does not have); where files are needed, a scratch folder under the temp folder stands for the root.
/// </summary>
public class DriveRootTests
{
    private const string Q = @"Q:\";

    private static DecoyLedger Ledger(DecoyPlan plan, string root) =>
        new(DecoyLedger.CurrentFormat, root, plan.Items.Select(i => new LedgerEntry(i.Rel, i.Kind, 0, "", DateTimeOffset.UnixEpoch)).ToList());

    [Fact]
    public void Every_path_built_from_a_drive_root_keeps_the_separator()
    {
        var plan = DecoyPlan.Create().ForRoot();
        var built = new List<string> { PlaceStore.NormalizeKey(Q), PlacePaths.Prefix(Q) };
        built.AddRange(plan.Items.Select(i => PlacePaths.Under(Q, i.Rel)));
        built.AddRange(PlacePaths.RecordPrefixes(Q));
        var targets = ChangeWatcher.Targets(Q, Ledger(plan, Q), atRoot: true);
        built.AddRange(targets.Select(t => t.Path));
        Assert.True(built.Count > 270);
        Assert.All(built, p => Assert.StartsWith(Q, p));
        Assert.All(built, p => Assert.DoesNotContain(@"\\", p));
        Assert.Equal(new[] { (Q, false), (Q + "1000c000", true), (Q + DecoyPlan.TailName, true) }, targets);
        Assert.Equal(new[] { Q + @"1000c000\", Q + DecoyPlan.TailName + @"\" }, PlacePaths.RecordPrefixes(Q));
    }

    [Fact]
    public void The_plan_of_a_root_has_the_two_folders_and_no_bare_file()
    {
        var plan = DecoyPlan.Create().ForRoot();
        Assert.Equal(new[] { "1000c000", DecoyPlan.TailName }, plan.TopLevelNames);
        Assert.Equal(DecoyPlan.Create().Items.Count - 1, plan.Items.Count);
    }

    private static PlaceRuleContext Disk(List<string> asked, DriveType type = DriveType.Fixed, string format = "NTFS") =>
        new(@"Q:\Windows", new[] { @"Q:\Program Files" }, @"Q:\ProgramData", @"Q:\Users", @"Q:\ProgramData\CC Canary")
        {
            DirectoryExists = p => { asked.Add(p); return true; },
            AttributesOf = p => { asked.Add(p); return FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System; },
            DriveOf = p => { asked.Add(p); return (type, format); },
            LeadsElsewhere = p => p.EndsWith("Alias", StringComparison.Ordinal),
        };

    [Theory]
    [InlineData(@"Q:\", PlaceRefusal.None)]
    [InlineData("Q:/", PlaceRefusal.None)]
    [InlineData(@"q:\", PlaceRefusal.None)]
    [InlineData(@"Q:\.", PlaceRefusal.None)]
    [InlineData(@"Q:\x\..", PlaceRefusal.None)]
    [InlineData("Q:", PlaceRefusal.NotFullPath)]
    [InlineData(@"\\?\Q:\", PlaceRefusal.NotFullPath)]
    [InlineData(@"\\.\Q:\", PlaceRefusal.NotFullPath)]
    public void The_spellings_of_a_root(string spelled, PlaceRefusal expected)
    {
        var asked = new List<string>();
        Assert.Equal(expected, PlaceRules.Check(spelled, Disk(asked)));
        if (expected != PlaceRefusal.None) Assert.Empty(asked);
        else
        {
            Assert.NotEmpty(asked);
            Assert.All(asked, p => Assert.Equal(Q, p, ignoreCase: true));
        }
    }

    [Theory]
    [InlineData(DriveType.Network, "NTFS")]
    [InlineData(DriveType.Removable, "NTFS")]
    [InlineData(DriveType.CDRom, "NTFS")]
    [InlineData(DriveType.NoRootDirectory, "")]
    [InlineData(DriveType.Fixed, "exFAT")]
    [InlineData(DriveType.Fixed, "ReFS")]
    public void A_root_that_is_not_a_fixed_NTFS_drive_is_refused_before_it_is_looked_into(DriveType type, string format)
    {
        var asked = new List<string>();
        Assert.Equal(PlaceRefusal.DriveRoot, PlaceRules.Check(Q, Disk(asked, type, format)));
        Assert.Single(asked);   // the drive's kind only
        var unchecked_ = Disk(asked, type, format) with { CheckVolume = false };
        Assert.Equal(PlaceRefusal.DriveRoot, PlaceRules.Check(Q, unchecked_));   // a root is asked whatever the switch says
    }

    [Fact]
    public void The_tests_cannot_reach_a_real_drive_root()
    {
        Assert.False(PlacePaths.MayHoldDecoysAtRoot(Path.GetPathRoot(Environment.SystemDirectory)!));
        Assert.Throws<ArgumentException>(() => PlacePaths.TreatAsRootForTest(Path.GetPathRoot(Environment.SystemDirectory)!));
    }

    [Fact]
    public void A_decoy_folder_of_a_guarded_place_and_what_is_in_it_cannot_become_a_place()
    {
        var places = new[] { Q, @"Q:\Data" };
        foreach (string refused in new[] { @"Q:\1000c000", @"Q:\1000C000\deeper", Q + DecoyPlan.TailName, @"Q:\Data\1000c000", @"Q:\Data\1000c255", @"Q:\Data\" + DecoyPlan.TailName + @"\x" })
        {
            var asked = new List<string>();
            Assert.Equal(PlaceRefusal.DecoyFolder, PlaceRules.Check(refused, Disk(asked), places));
        }
        // the other order: a place that sits where the root would put its decoys
        foreach (string inside in new[] { @"Q:\1000c000", @"Q:\1000c000\deeper", Q + DecoyPlan.TailName })
            Assert.Equal(PlaceRefusal.DecoyFolder, PlaceRules.Check(Q, Disk(new()), new[] { inside }));
        Assert.Equal(PlaceRefusal.None, PlaceRules.Check(Q, Disk(new()), new[] { @"Q:\Data", @"Q:\1000c123" }));
        Assert.Equal(PlaceRefusal.ReparsePoint, PlaceRules.Check(@"Q:\Alias\sub\deeper", Disk(new()), places));   // another name of a folder that may be anywhere
        // the names of the older 256 folders are decoys in an ordinary place only, never in a root
        foreach (string fine in new[] { @"Q:\Data", @"Q:\Data\sub", @"Q:\1000c000x", @"Q:\Data\sub\1000c000", @"Q:\1000c123" })
            Assert.Equal(PlaceRefusal.None, PlaceRules.Check(fine, Disk(new()), places));
    }

    // A scratch folder that stands for a root, with a person's things in it.
    private static (string Root, string[] Own, IDisposable AsRoot) FakeRoot(TempDir t)
    {
        string root = t.Sub("root");
        Directory.CreateDirectory(Path.Combine(root, "Apps", "deep"));
        File.WriteAllText(Path.Combine(root, "pagefile.txt"), "mine");
        File.WriteAllText(Path.Combine(root, "Apps", "deep", "a.txt"), "mine too");
        return (root, Everything(root), PlacePaths.TreatAsRootForTest(root));
    }

    private static string[] Everything(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    // A person's process can swap the decoy folder for a link: the service (SYSTEM) must not make or remove anything behind it.
    [Fact]
    public void Nothing_is_made_or_removed_behind_a_link_that_stands_for_a_decoy_folder()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var _r = asRoot;
        string elsewhere = t.Sub("elsewhere"), link = Path.Combine(root, "1000c000");
        var placed = DecoyPlacer.Place(root);
        string sample = placed.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        File.Copy(Path.Combine(root, sample), Path.Combine(elsewhere, Path.GetFileName(sample)));   // matches the record, but is not ours
        foreach (string f in Directory.GetFiles(link)) File.Delete(f);
        Directory.Delete(link, false);
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + elsewhere + "\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        try
        {
            var back = DecoyPlacer.RestoreMissing(root, placed.Ledger);
            Assert.Empty(back.Restored);
            Assert.True(back.Failed.Count >= 257);
            Assert.Single(Directory.EnumerateFileSystemEntries(elsewhere));
            // what is behind the link does not count as ours, even where it is the same byte for byte, and no lock is taken there
            var seen = DecoyPlacer.Verify(root, placed.Ledger);
            Assert.Contains("1000c000", seen.Modified);
            Assert.Contains(sample, seen.Modified);
            using (var w = new DecoyWatch(root, placed.Ledger))
            {
                w.Start();
                Assert.False(w.HasLock(sample));
                Assert.Equal(0, w.CountUsable().Usable);
            }
            var gone = DecoyRemover.RemoveMatching(root, placed.Ledger);
            Assert.DoesNotContain(gone.Removed, r => r.StartsWith("1000c000", StringComparison.OrdinalIgnoreCase));
            Assert.Single(Directory.EnumerateFileSystemEntries(elsewhere));
        }
        finally { Directory.Delete(link, false); }   // the link itself, not what is behind it
    }

    [Fact]
    public void A_watch_of_a_root_locks_only_files_directly_in_the_two_decoy_folders()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var _r = asRoot;
        var placed = DecoyPlacer.Place(root);
        var odd = placed.Ledger with { Entries = placed.Ledger.Entries.Append(new LedgerEntry(@"Apps\deep\a.txt", DecoyKind.HeadFile, 8, "", DateTimeOffset.UtcNow)).ToList() };
        using var w = new DecoyWatch(root, odd);
        w.Start();
        File.Delete(Path.Combine(root, "Apps", "deep", "a.txt"));   // would wait for seconds (or ring) if it were locked
        Thread.Sleep(300);
        Assert.Equal((256, 256), (w.CountUsable().Usable, w.CountUsable().Total));   // the odd entry is not one of ours: neither locked nor counted
        Assert.False(PlacePaths.IsRootScope(@"1000c000\sub\file", false));
        Assert.False(PlacePaths.IsRootScope("1000c000", false));          // a bare file with a decoy folder's name
        Assert.False(PlacePaths.IsRootScope(@"1000c000\sub", true));      // a folder inside a decoy folder
        Assert.True(PlacePaths.IsRootScope("1000c000", true));
        Assert.True(PlacePaths.IsRootScope(@"1000c000\a.txt", false));
    }

    [Fact]
    public void A_root_takes_two_folders_and_is_checked_put_back_and_cleaned_without_touching_anything_else()
    {
        using var t = new TempDir();
        var (root, own, asRoot) = FakeRoot(t);
        using var _ = asRoot;
        var placed = DecoyPlacer.Place(root);
        Assert.False(File.Exists(Path.Combine(root, DecoyPlan.HeadTopFileName)));
        Assert.Equal(new[] { "1000c000", "Apps", "pagefile.txt", DecoyPlan.TailName }.OrderBy(x => x, StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(root).Select(p => Path.GetFileName(p)).OrderBy(x => x, StringComparer.Ordinal));
        var report = DecoyPlacer.Verify(root, placed.Ledger);
        Assert.True(report.IsClean);
        Assert.Equal(256, DecoyPlacer.CountUsable(placed.Ledger, report));

        string one = placed.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        File.Delete(Path.Combine(root, one));
        // a record that names things outside the two folders: they are neither made nor taken away
        var odd = placed.Ledger with
        {
            Entries = placed.Ledger.Entries.Concat(new[]
            {
                new LedgerEntry("pagefile.txt", DecoyKind.TopFile, 4, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("mine"u8.ToArray())), DateTimeOffset.UtcNow),
                new LedgerEntry("1000c000.txt", DecoyKind.TopFile, 0, "", DateTimeOffset.UtcNow),
            }).ToList(),
        };
        var back = DecoyPlacer.RestoreMissing(root, odd);
        Assert.Equal(new[] { one }, back.Restored);
        Assert.False(File.Exists(Path.Combine(root, "1000c000.txt")));

        var removed = DecoyRemover.RemoveMatching(root, back.Ledger);
        Assert.Equal(new[] { "pagefile.txt", "1000c000.txt" }, removed.Kept.Select(k => k.Rel).OrderByDescending(x => x, StringComparer.Ordinal));
        Assert.Equal(own, Everything(root));
        Assert.True(Directory.Exists(root));
    }

    private sealed class Heard
    {
        private readonly List<string> _decoys = new(), _real = new();
        public Heard(ChangeWatcher w)
        {
            w.Notified += c => { lock (_decoys) _decoys.Add(c.Rel); };
            w.RealDeleted += c => { lock (_real) _real.Add(c.Rel); };
        }
        public string[] Decoys { get { lock (_decoys) return _decoys.ToArray(); } }
        public string[] Real { get { lock (_real) return _real.ToArray(); } }
        public bool Waits(string rel) => SpinWait.SpinUntil(() => Decoys.Contains(rel), 10000);
    }

    [Fact]
    public void A_root_watch_hears_nothing_of_the_rest_of_the_drive_even_on_guard_and_hears_the_decoys()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var __ = asRoot;
        var ledger = DecoyPlacer.Place(root).Ledger;
        using var w = new ChangeWatcher(root, ledger);
        var heard = new Heard(w);
        w.GuardAll = true;
        w.Start();
        for (int i = 0; i < 100; i++)
        {
            foreach (string f in new[] { Path.Combine(root, "top_" + i + ".txt"), Path.Combine(root, "Apps", "deep", "f_" + i + ".txt") }) { File.WriteAllText(f, "x"); File.Delete(f); }
            string d = Path.Combine(root, "dir_" + i); Directory.CreateDirectory(d); Directory.Delete(d);
        }
        string decoy = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        File.Delete(Path.Combine(root, decoy));
        Assert.True(heard.Waits(decoy));
        Thread.Sleep(300);
        Assert.Equal(new[] { decoy }, heard.Decoys.Distinct());
        Assert.Empty(heard.Real);
    }

    [Fact]
    public void A_root_watch_hears_its_decoy_folders_move_and_watches_one_that_comes_back()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var __ = asRoot;
        var ledger = DecoyPlacer.Place(root).Ledger;
        string head = Path.Combine(root, "1000c000"), away = Path.Combine(root, "Apps", "moved");
        using var w = new ChangeWatcher(root, ledger);
        var heard = new Heard(w);
        w.Start();
        Directory.Move(head, away);   // as a move to the recycle bin does
        Assert.True(heard.Waits("1000c000"));
        Directory.Move(away, head);
        string decoy = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        Thread.Sleep(300);
        File.Delete(Path.Combine(root, decoy));
        Assert.True(heard.Waits(decoy));
    }

    [Fact]
    public void A_decoy_renamed_away_is_told_under_the_decoys_name()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var __ = asRoot;
        var ledger = DecoyPlacer.Place(root).Ledger;
        using var w = new ChangeWatcher(root, ledger);
        var heard = new Heard(w);
        w.Start();
        string decoy = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        File.Move(Path.Combine(root, decoy), Path.Combine(root, "1000c000", "other.name"));
        Directory.Move(Path.Combine(root, DecoyPlan.TailName), Path.Combine(root, "elsewhere"));
        Assert.True(heard.Waits(decoy));
        Assert.True(heard.Waits(DecoyPlan.TailName));
        Assert.DoesNotContain("elsewhere", heard.Decoys);
    }

    // The notice is received by the old watch, and not delivered yet, when the folder comes back and gets a new watch.
    [Fact]
    public void A_notice_waiting_in_the_replaced_watch_is_not_lost()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var __ = asRoot;
        var ledger = DecoyPlacer.Place(root).Ledger;
        string head = Path.Combine(root, "1000c000"), away = Path.Combine(root, "Apps", "moved");
        var two = ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).Take(2).Select(e => e.Rel).ToArray();
        using var w = new ChangeWatcher(root, ledger);
        var heard = new Heard(w);
        using var entered = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        w.Notified += c => { if (c.Rel == two[0]) { entered.Set(); go.Wait(10000); } };   // the old watch is held in its first notice
        w.Start();
        Directory.Move(head, away);
        Assert.True(heard.Waits("1000c000"));
        File.Delete(Path.Combine(away, Path.GetFileName(two[0])));
        Assert.True(entered.Wait(10000));
        File.Delete(Path.Combine(away, Path.GetFileName(two[1])));   // waits behind the first one
        int before = w.WatchesMadeForTest;
        Directory.Move(away, head);
        Assert.True(SpinWait.SpinUntil(() => w.WatchesMadeForTest > before, 10000));
        Thread.Sleep(100);
        go.Set();
        Assert.True(heard.Waits(two[1]));
    }

    [Fact]
    public void A_root_with_one_decoy_folder_gone_is_still_watched_through_the_other()
    {
        using var t = new TempDir();
        var (root, _, asRoot) = FakeRoot(t);
        using var __ = asRoot;
        var ledger = DecoyPlacer.Place(root).Ledger;
        Directory.Move(Path.Combine(root, "1000c000"), Path.Combine(root, "Apps", "moved"));
        using var w = new ChangeWatcher(root, ledger);
        var heard = new Heard(w);
        w.Start();
        string tail = ledger.Entries.First(e => e.Kind == DecoyKind.TailFile).Rel;
        File.Delete(Path.Combine(root, tail));
        Assert.True(heard.Waits(tail));
    }
}
