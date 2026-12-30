using System.Security.Cryptography;
using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

public class PlacementTests
{
    private static List<string> Snapshot(string dir) =>
        Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(dir, p) + "|" + (Directory.Exists(p) ? "d" : new FileInfo(p).Length + "|" + new FileInfo(p).LastWriteTimeUtc.Ticks))
            .OrderBy(x => x, StringComparer.Ordinal).ToList();

    [Fact]
    public void PlacesTheWholePlanAndNothingElse()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        // directly inside the place: two folders and one file
        Assert.Equal(new[] { "1000c000", DecoyPlan.TailName }.OrderBy(x => x, StringComparer.Ordinal),
            Directory.EnumerateDirectories(root).Select(x => Path.GetFileName(x)).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(new[] { "1000c000.txt" }, Directory.EnumerateFiles(root).Select(x => Path.GetFileName(x)));
        Assert.Equal(1 + 256, Directory.GetFiles(Path.Combine(root, "1000c000")).Length);
        Assert.Equal(1 + 12, Directory.GetFiles(Path.Combine(root, DecoyPlan.TailName)).Length);
        Assert.Empty(Directory.EnumerateDirectories(root).SelectMany(x => Directory.EnumerateDirectories(x)));
        Assert.Equal(DecoyPlan.Create().Items.Count, r.Ledger.Entries.Count);
        Assert.Equal((1 + 1 + 256) + (1 + 1 + 12) + 1, r.Ledger.Entries.Count);
        Assert.Equal(2, r.Ledger.Entries.Count(e => e.IsDirectory));
        foreach (var e in r.Ledger.Entries)
        {
            string p = Path.Combine(root, e.Rel);
            Assert.True(e.IsDirectory ? Directory.Exists(p) : File.Exists(p), e.Rel);
        }
        Assert.Empty(r.NamesBeforeFirstDecoy);
    }

    [Fact]
    public void FilesHaveTheirExtensionAndAtLeast8KB()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        var heads = r.Ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ToList();
        Assert.Equal(256, heads.Count);
        for (int i = 0; i < heads.Count; i++)
        {
            string name = DecoyPlan.HeadName(i);
            string ext = DecoyPlan.Extensions[i % 12];
            Assert.Equal("1000c000\\" + name + "." + ext, heads[i].Rel);
            Assert.True(heads[i].Size >= 8192, heads[i].Rel + " " + heads[i].Size);
            Assert.Equal(heads[i].Size, new FileInfo(Path.Combine(root, heads[i].Rel)).Length);
        }
        foreach (var d in r.Ledger.Entries.Where(e => e.Kind is DecoyKind.HeadDesc or DecoyKind.TailDesc))
        {
            Assert.Equal("", Path.GetExtension(d.Rel)); // the description has no extension
            Assert.Contains("CC Canary", File.ReadAllText(Path.Combine(root, d.Rel)));
        }
        var tails = r.Ledger.Entries.Where(e => e.Kind == DecoyKind.TailFile).ToList();
        Assert.Equal(12, tails.Count);
        for (int i = 0; i < tails.Count; i++)
        {
            Assert.Equal(DecoyPlan.TailName + "\\" + DecoyPlan.TailFileName(i) + "." + DecoyPlan.Extensions[i], tails[i].Rel);
            Assert.True(tails[i].Size >= 8192, tails[i].Rel + " " + tails[i].Size);
        }
        Assert.True(File.Exists(Path.Combine(root, "1000c000.txt")));
    }

    [Fact]
    public void KnownStructuresAreWritten()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        byte[] Read(string ext) => File.ReadAllBytes(Path.Combine(root, r.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile && e.Rel.EndsWith("." + ext)).Rel));
        foreach (var ext in new[] { "docx", "xlsx", "pptx", "zip" }) Assert.Equal((byte)'P', Read(ext)[0]); // zip signature PK
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(Read("pdf"), 0, 5));
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, Read("png")[..4]);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, Read("jpg")[..2]);
        Assert.StartsWith("SQLite format 3", System.Text.Encoding.ASCII.GetString(Read("sqlite"), 0, 15));
        Assert.StartsWith("{", System.Text.Encoding.UTF8.GetString(Read("json")));
        Assert.StartsWith("notice\r\n", System.Text.Encoding.UTF8.GetString(Read("csv")));
        // zip-based files open as archives
        foreach (var ext in new[] { "docx", "xlsx", "pptx", "zip" })
        {
            using var ms = new MemoryStream(Read(ext));
            using var z = new System.IO.Compression.ZipArchive(ms);
            Assert.NotEmpty(z.Entries);
        }
    }

    [Fact]
    public void LedgerMatchesWhatIsOnDisk()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root, now: new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero));
        foreach (var e in r.Ledger.Entries.Where(x => !x.IsDirectory))
        {
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, e.Rel)))), e.Sha256);
            Assert.Equal(new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero), e.PlacedAt);
        }
        Assert.All(r.Ledger.Entries.Where(x => x.IsDirectory), e => Assert.Equal("", e.Sha256));
        Assert.Equal(root, r.Ledger.Root);
    }

    [Fact]
    public void NothingIsCreatedOutsideTheGivenFolder()
    {
        using var t = new TempDir();
        string parent = t.Sub("parent");
        File.WriteAllText(Path.Combine(parent, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(parent, "other"));
        File.WriteAllText(Path.Combine(parent, "other", "x.txt"), "x");
        string root = Path.Combine(parent, "guarded");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "mine.txt"), "mine");

        var beforeParent = Snapshot(parent).Where(s => !s.StartsWith("guarded")).ToList();
        var beforeTemp = Directory.EnumerateFileSystemEntries(t.Path).Select(Path.GetFileName).OrderBy(x => x).ToList();
        var r = DecoyPlacer.Place(root);
        var afterParent = Snapshot(parent).Where(s => !s.StartsWith("guarded")).ToList();
        var afterTemp = Directory.EnumerateFileSystemEntries(t.Path).Select(Path.GetFileName).OrderBy(x => x).ToList();

        Assert.Equal(beforeParent, afterParent);
        Assert.Equal(beforeTemp, afterTemp);
        Assert.Equal(new[] { "guarded", "keep.txt", "other" }, Directory.EnumerateFileSystemEntries(parent).Select(Path.GetFileName).OrderBy(x => x));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "mine.txt"))); // the user's file is untouched
        Assert.All(r.Ledger.Entries, e => Assert.StartsWith("1000c", e.Rel.TrimStart(DecoyPlan.FullWidthZ)));
    }

    [Fact]
    public void ReportsExistingNamesThatSortBeforeTheFirstDecoy()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, "$keep"), "x");
        File.WriteAllText(Path.Combine(root, "1000c"), "x");
        File.WriteAllText(Path.Combine(root, "Documents.txt"), "x");
        var r = DecoyPlacer.Place(root);
        Assert.Equal(new[] { ".git", "$keep", "1000c" }.OrderBy(x => x, StringComparer.Ordinal), r.NamesBeforeFirstDecoy.OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(root, "Documents.txt"))); // still there
    }

    [Fact]
    public void RefusesWithoutCreatingAnythingWhenADecoyNameExists()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        File.WriteAllText(Path.Combine(root, "1000C000"), "user's file");
        var before = Snapshot(root);
        Assert.Throws<InvalidOperationException>(() => DecoyPlacer.Place(root));
        Assert.Equal(before, Snapshot(root));
    }

    [Fact]
    public void RefusesAMissingFolderAndCreatesNothing()
    {
        using var t = new TempDir();
        string root = Path.Combine(t.Path, "nope");
        Assert.Throws<DirectoryNotFoundException>(() => DecoyPlacer.Place(root));
        Assert.False(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(t.Path));
    }

    [Fact]
    public void AVolumeRootIsDetectedFromTheStringAlone()
    {
        // pure string checks on a made-up share; nothing is touched
        Assert.True(DecoyPlacer.IsVolumeRoot(@"\\somehost\someshare\"));
        Assert.False(DecoyPlacer.IsVolumeRoot(@"\\somehost\someshare\sub"));
        using var t = new TempDir();
        Assert.False(DecoyPlacer.IsVolumeRoot(t.Path));
    }

    [Fact]
    public void VerifyOnAFreshPlacementIsCleanAndAll256AreUsable()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        File.WriteAllText(Path.Combine(root, "Documents.txt"), "user file");
        var r = DecoyPlacer.Place(root);
        var rep = DecoyPlacer.Verify(root, r.Ledger);
        Assert.True(rep.IsClean);
        Assert.Equal(r.Ledger.Entries.Count, rep.Ok.Count);
        Assert.Equal(256, DecoyPlacer.CountUsable(r.Ledger, rep));
    }

    [Fact]
    public void VerifySeparatesMissingModifiedAndExtra()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        var heads = r.Ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).Select(e => e.Rel).ToList();

        File.Delete(Path.Combine(root, heads[3]));                                       // missing
        string sameSize = Path.Combine(root, heads[5]);                                  // same size, other bytes -> hash must catch it
        var bytes = File.ReadAllBytes(sameSize); bytes[bytes.Length / 2] ^= 0xFF; File.WriteAllBytes(sameSize, bytes);
        File.AppendAllText(Path.Combine(root, heads[7]), "more");                        // size changed
        File.WriteAllText(Path.Combine(root, "1000c000", "stranger.txt"), "x");          // extra inside a decoy folder
        File.WriteAllText(Path.Combine(root, "1000c999"), "x");                          // extra decoy-shaped name at top
        File.WriteAllText(Path.Combine(root, "mine.docx"), "user file");                 // the user's own file: not extra

        var rep = DecoyPlacer.Verify(root, r.Ledger);
        Assert.Equal(new[] { heads[3] }, rep.Missing);
        Assert.Equal(new[] { heads[5], heads[7] }.OrderBy(x => x), rep.Modified.OrderBy(x => x));
        Assert.Equal(new[] { "1000c000\\stranger.txt", "1000c999" }.OrderBy(x => x), rep.Extra.OrderBy(x => x));
        Assert.False(rep.IsClean);
        Assert.Equal(256 - 3, DecoyPlacer.CountUsable(r.Ledger, rep));
    }

    [Fact]
    public void AMissingFolderMakesItsWholeUnitMissingAndUnusable()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        string dir = Path.Combine(root, "1000c000");
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        Directory.Delete(dir);
        var rep = DecoyPlacer.Verify(root, r.Ledger);
        Assert.Equal(1 + 1 + 256, rep.Missing.Count);
        Assert.All(rep.Missing, m => Assert.StartsWith("1000c000", m));
        Assert.Equal(0, DecoyPlacer.CountUsable(r.Ledger, rep));
    }

    [Fact]
    public void CountUsableCanRequireTheLock()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        var rep = DecoyPlacer.Verify(root, r.Ledger);
        var unlocked = r.Ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).Take(6).Select(e => e.Rel).ToHashSet();
        Assert.Equal(250, DecoyPlacer.CountUsable(r.Ledger, rep, rel => !unlocked.Contains(rel)));
        Assert.Equal(0, DecoyPlacer.CountUsable(r.Ledger, rep, _ => false));
    }

    [Fact]
    public void AFolderStandingWhereAFileShouldBeIsModified()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root);
        string rel = r.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        File.Delete(Path.Combine(root, rel));
        Directory.CreateDirectory(Path.Combine(root, rel));
        var rep = DecoyPlacer.Verify(root, r.Ledger);
        Assert.Equal(new[] { rel }, rep.Modified);
    }

    [Fact]
    public void VerifyRefusesALedgerWhosePathsLeaveTheFolder()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var bad = new DecoyLedger(1, root, new[] { new LedgerEntry("..\\outside.txt", DecoyKind.HeadFile, 1, "AA", DateTimeOffset.UtcNow) });
        Assert.Throws<InvalidOperationException>(() => DecoyPlacer.Verify(root, bad));
    }
}
