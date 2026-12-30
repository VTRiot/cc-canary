using System.Diagnostics;
using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

public class DecoyRemoverTests
{
    private static string[] Everything(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private static (string Root, DecoyLedger Ledger, string[] Mine) Prepare(TempDir t)
    {
        string root = t.Sub("guarded");
        File.WriteAllText(Path.Combine(root, "mine.txt"), "the person's own file");
        Directory.CreateDirectory(Path.Combine(root, "my folder"));
        File.WriteAllText(Path.Combine(root, "my folder", "inner.txt"), "own, too");
        var placed = DecoyPlacer.Place(root);
        return (root, placed.Ledger, new[] { "mine.txt", "my folder", Path.Combine("my folder", "inner.txt") });
    }

    [Fact]
    public void Every_matching_decoy_goes_and_the_persons_own_files_stay()
    {
        using var t = new TempDir();
        var (root, ledger, mine) = Prepare(t);

        var o = DecoyRemover.RemoveMatching(root, ledger);

        Assert.Empty(o.Kept);
        Assert.Empty(o.AlreadyGone);
        Assert.Equal(ledger.Entries.Count, o.Removed.Count);
        Assert.Empty(o.Remaining.Entries);
        Assert.Equal(mine.OrderBy(x => x, StringComparer.Ordinal), Everything(root));
        Assert.Equal("the person's own file", File.ReadAllText(Path.Combine(root, "mine.txt")));
    }

    [Fact]
    public void A_changed_decoy_stays_with_its_folder_and_the_rest_goes()
    {
        using var t = new TempDir();
        var (root, ledger, mine) = Prepare(t);
        var head = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile);
        string changed = Path.Combine(root, head.Rel);
        byte[] bytes = File.ReadAllBytes(changed);
        bytes[0] ^= 0xFF;                                   // same size, other content
        File.WriteAllBytes(changed, bytes);
        var other = ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(1);
        File.AppendAllText(Path.Combine(root, other.Rel), "more");   // other size

        var o = DecoyRemover.RemoveMatching(root, ledger);

        Assert.Contains(o.Kept, k => k.Rel == head.Rel && k.Reason.Contains("content"));
        Assert.Contains(o.Kept, k => k.Rel == other.Rel && k.Reason.Contains("size"));
        Assert.True(File.Exists(changed));
        Assert.Equal(bytes, File.ReadAllBytes(changed));    // not touched
        // their folder holds files that were kept, so the folder stays too; the description beside them went
        string headDir = head.Rel.Split('\\')[0];
        Assert.True(Directory.Exists(Path.Combine(root, headDir)));
        Assert.Equal(3, o.Kept.Count);                       // 2 files + their folder
        Assert.Equal(o.Kept.Select(k => k.Rel).OrderBy(x => x), o.Remaining.Entries.Select(e => e.Rel).OrderBy(x => x));
        foreach (var m in mine) Assert.True(File.Exists(Path.Combine(root, m)) || Directory.Exists(Path.Combine(root, m)), m);
        // a decoy that matched is gone
        Assert.False(File.Exists(Path.Combine(root, ledger.Entries.First(e => e.Kind == DecoyKind.TopFile).Rel)));
    }

    [Fact]
    public void A_folder_with_something_unknown_inside_is_not_removed_and_the_unknown_thing_is_not_touched()
    {
        using var t = new TempDir();
        var (root, ledger, _) = Prepare(t);
        string dir = Path.Combine(root, DecoyPlan.TailName);
        string stranger = Path.Combine(dir, "stranger.txt");
        File.WriteAllText(stranger, "not ours");

        var o = DecoyRemover.RemoveMatching(root, ledger);

        Assert.Equal("not ours", File.ReadAllText(stranger));
        var k = Assert.Single(o.Kept);
        Assert.Equal(DecoyPlan.TailName, k.Rel);
        Assert.Equal(new[] { DecoyPlan.TailName }, Directory.EnumerateDirectories(root).Select(Path.GetFileName).Where(n => n != "my folder").ToArray());
    }

    [Fact]
    public void A_decoy_already_gone_is_counted_and_a_second_run_finds_nothing_to_do()
    {
        using var t = new TempDir();
        var (root, ledger, _) = Prepare(t);
        var gone = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile);
        File.Delete(Path.Combine(root, gone.Rel));
        Directory.Delete(Path.Combine(root, DecoyPlan.TailName), true);      // the test's own decoy folder

        var o = DecoyRemover.RemoveMatching(root, ledger);
        Assert.Empty(o.Kept);
        Assert.Contains(gone.Rel, o.AlreadyGone);
        Assert.Contains(DecoyPlan.TailName, o.AlreadyGone);

        var again = DecoyRemover.RemoveMatching(root, ledger);
        Assert.Empty(again.Removed);
        Assert.Empty(again.Kept);
        Assert.Equal(ledger.Entries.Count, again.AlreadyGone.Count);
    }

    [Fact]
    public void A_decoy_held_open_by_someone_else_is_kept_not_an_error()
    {
        using var t = new TempDir();
        var (root, ledger, _) = Prepare(t);
        var head = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile);
        using var held = new FileStream(Path.Combine(root, head.Rel), FileMode.Open, FileAccess.Read, FileShare.Read);

        var o = DecoyRemover.RemoveMatching(root, ledger);

        Assert.Contains(o.Kept, k => k.Rel == head.Rel);
        Assert.True(File.Exists(Path.Combine(root, head.Rel)));
    }

    [Fact]
    public void A_link_in_place_of_a_decoy_folder_is_not_followed_and_what_it_points_to_is_untouched()
    {
        using var t = new TempDir();
        var (root, ledger, _) = Prepare(t);
        string outside = t.Sub("outside");
        string precious = Path.Combine(outside, "precious.txt");
        File.WriteAllText(precious, "keep me");
        string dirName = DecoyPlan.TailName;
        // Behind the link are exact copies of the decoy folder's children (they match the record), so only the link check keeps them.
        string realDir = Path.Combine(root, dirName);
        foreach (var f in Directory.GetFiles(realDir)) File.Copy(f, Path.Combine(outside, Path.GetFileName(f)));
        string[] copies = Directory.GetFiles(outside).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray()!;
        Directory.Delete(realDir, true);   // the test's own decoy folder
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + realDir + "\" \"" + outside + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
        try
        {
            Assert.True(Directory.Exists(realDir), "the test could not make a junction");
            var o = DecoyRemover.RemoveMatching(root, ledger);
            Assert.Contains(o.Kept, k => k.Rel == dirName && k.Reason.Contains("link"));
            Assert.Equal(1 + 1 + 12, o.Kept.Count(k => k.Rel == dirName || k.Rel.StartsWith(dirName + "\\", StringComparison.Ordinal)));
            Assert.Equal(copies, Directory.GetFiles(outside).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray());   // nothing behind the link was removed
            Assert.Equal("keep me", File.ReadAllText(precious));
        }
        finally
        {
            if (Directory.Exists(realDir)) Directory.Delete(realDir, false);   // removes the link only (the test made it)
        }
    }

    [Fact]
    public void A_volume_root_or_a_missing_folder_or_a_bad_record_is_refused_before_anything_is_touched()
    {
        using var t = new TempDir();
        var (root, ledger, _) = Prepare(t);
        Assert.Throws<ArgumentException>(() => DecoyRemover.RemoveMatching(@"Q:\", ledger));
        Assert.Throws<DirectoryNotFoundException>(() => DecoyRemover.RemoveMatching(Path.Combine(t.Path, "nope"), ledger));
        var bad = ledger with { Entries = new[] { new LedgerEntry("..\\x", DecoyKind.HeadFile, 0, "", DateTimeOffset.UtcNow) } };
        Assert.Throws<InvalidOperationException>(() => DecoyRemover.RemoveMatching(root, bad));
        Assert.Equal(ledger.Entries.Count + 3, Everything(root).Length);   // nothing was removed (+ the person's own 3)
    }
}
