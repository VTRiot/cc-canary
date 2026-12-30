using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

public class RestoreTests
{
    private static string[] Everything(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Missing_files_and_a_whole_missing_folder_are_put_back_and_the_record_matches_what_is_on_disk()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var placed = DecoyPlacer.Place(root);
        // what a deletion leaves: one head file, the head description, a whole folder with its content, the head top file
        var heads = placed.Ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ToList();
        File.Delete(Path.Combine(root, heads[0].Rel));
        File.Delete(Path.Combine(root, DecoyPlan.HeadName(0), DecoyPlan.HeadName(0)));
        Directory.Delete(Path.Combine(root, DecoyPlan.TailName), true);
        File.Delete(Path.Combine(root, DecoyPlan.HeadTopFileName));
        Assert.False(DecoyPlacer.Verify(root, placed.Ledger).IsClean);

        var r = DecoyPlacer.RestoreMissing(root, placed.Ledger);

        Assert.Empty(r.Failed);
        Assert.Equal(1 + 1 + (1 + 1 + 12) + 1, r.Restored.Count);   // file, description, folder + its description + its 12 files, top file
        var after = DecoyPlacer.Verify(root, r.Ledger);
        Assert.True(after.IsClean, "missing: " + string.Join(",", after.Missing) + " modified: " + string.Join(",", after.Modified));
        Assert.Equal(placed.Ledger.Entries.Count, r.Ledger.Entries.Count);
        Assert.Equal(placed.Ledger.Entries.Select(e => e.Rel), r.Ledger.Entries.Select(e => e.Rel));   // same names, same order
    }

    [Fact]
    public void Nothing_missing_means_nothing_is_touched()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var placed = DecoyPlacer.Place(root);
        var before = Everything(root);
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(root, DecoyPlan.HeadTopFileName));
        var r = DecoyPlacer.RestoreMissing(root, placed.Ledger);
        Assert.Empty(r.Restored);
        Assert.Empty(r.Failed);
        Assert.Equal(before, Everything(root));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(root, DecoyPlan.HeadTopFileName)));
        Assert.Equal(placed.Ledger, r.Ledger with { Entries = placed.Ledger.Entries });
    }

    [Fact]
    public void A_decoy_that_exists_but_was_changed_is_left_as_it_is_and_still_reported_by_the_check()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var placed = DecoyPlacer.Place(root);
        string top = Path.Combine(root, DecoyPlan.HeadTopFileName);
        File.WriteAllText(top, "someone's own words");
        var r = DecoyPlacer.RestoreMissing(root, placed.Ledger);
        Assert.Empty(r.Restored);
        Assert.Equal("someone's own words", File.ReadAllText(top));
        Assert.Contains(DecoyPlan.HeadTopFileName, DecoyPlacer.Verify(root, r.Ledger).Modified);
    }

    [Fact]
    public void Other_items_in_the_folder_and_outside_it_are_not_touched()
    {
        using var t = new TempDir();
        string outer = t.Sub("outer");
        string root = Path.Combine(outer, "guarded");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "mine.txt"), "mine");
        File.WriteAllText(Path.Combine(outer, "beside.txt"), "beside");
        var placed = DecoyPlacer.Place(root);
        Directory.Delete(Path.Combine(root, DecoyPlan.HeadName(0)), true);
        DecoyPlacer.RestoreMissing(root, placed.Ledger);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "mine.txt")));
        Assert.Equal("beside", File.ReadAllText(Path.Combine(outer, "beside.txt")));
        Assert.Equal(2, Directory.GetFiles(outer).Length + Directory.GetDirectories(outer).Length);
    }

    [Fact]
    public void A_record_with_a_path_that_leaves_the_folder_is_refused_before_anything_is_made()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var bad = new DecoyLedger(DecoyLedger.CurrentFormat, root, new[] { new LedgerEntry("..\\escape.txt", DecoyKind.TopFile, 1, "", DateTimeOffset.UtcNow) });
        Assert.Throws<InvalidOperationException>(() => DecoyPlacer.RestoreMissing(root, bad));
        Assert.False(File.Exists(Path.Combine(t.Path, "escape.txt")));
    }

    [Fact]
    public void A_folder_that_is_gone_is_an_error_not_a_new_folder()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var placed = DecoyPlacer.Place(root);
        Directory.Delete(root, true);
        Assert.Throws<DirectoryNotFoundException>(() => DecoyPlacer.RestoreMissing(root, placed.Ledger));
        Assert.False(Directory.Exists(root));
    }
}
