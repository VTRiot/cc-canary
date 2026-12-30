using System.Security.Cryptography;
using System.Text;
using CcCanary.Core.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Decoys;

/// <summary>
/// What 1.1.0 left on a PC: 256 head folders (description + one file), one tail folder of the same shape and the top file, with the record in its JSON form.
/// The record text is written out here by hand so that a later change of the product's serializer or names cannot move the fixture along with it.
/// </summary>
internal static class Legacy110
{
    private static readonly string[] Kinds = { "docx", "xlsx", "pptx", "pdf", "txt", "md", "csv", "jpg", "png", "zip", "json", "sqlite" };

    /// <summary>Makes the decoys in root and the record file; returns the record as the product loads it.</summary>
    public static DecoyLedger Make(string root, string ledgerPath)
    {
        var json = new List<string>();
        static string Esc(string s) => s.Replace("\\", "\\\\");
        void Add(string rel, string kind, byte[]? data)
        {
            string full = Path.Combine(root, rel);
            if (data is null) Directory.CreateDirectory(full); else File.WriteAllBytes(full, data);
            json.Add("{\"Rel\":\"" + Esc(rel) + "\",\"Kind\":\"" + kind + "\",\"Size\":" + (data?.Length ?? 0)
                + ",\"Sha256\":\"" + (data is null ? "" : Convert.ToHexString(SHA256.HashData(data))) + "\",\"PlacedAt\":\"2026-12-25T00:00:00+00:00\",\"IsDirectory\":" + (data is null ? "true" : "false") + "}");
        }
        static byte[] Old(string name) => Encoding.UTF8.GetBytes("This is a decoy placed by CC Canary. Name: " + name + ". Do not modify or delete.\n");
        for (int i = 0; i <= 256; i++)
        {
            string name = i < 256 ? "1000c" + i.ToString("D3") : (char)0xFF5A + "1000c000";
            string head = i < 256 ? "Head" : "Tail";
            Add(name, head + "Dir", null);
            Add(name + "\\" + name, head + "Desc", Old(name));
            Add(name + "\\" + name + "." + Kinds[i % 12], head + "File", Old(name + " file"));
        }
        Add("1000c000.txt", "TopFile", Old("1000c000.txt"));
        File.WriteAllText(ledgerPath, "{\"Format\":1,\"Root\":\"" + Esc(root) + "\",\"Entries\":[" + string.Join(",", json) + "]}");
        var loaded = LedgerStore.Load(ledgerPath);
        Assert.Equal(LedgerLoadStatus.Ok, loaded.Status);
        return loaded.Ledger!;
    }
}

public class LegacyLedgerTests
{
    private static (string root, DecoyLedger ledger) Make(TempDir t)
    {
        string root = t.Sub("guarded");
        return (root, Legacy110.Make(root, Path.Combine(t.Sub("state"), "ledger.json")));
    }

    [Fact]
    public void A_record_of_1_1_0_is_read_checked_and_counted()
    {
        using var t = new TempDir();
        var (root, ledger) = Make(t);
        Assert.Equal(257 * 3 + 1, ledger.Entries.Count);
        var rep = DecoyPlacer.Verify(root, ledger);
        Assert.True(rep.IsClean);
        Assert.Equal(256, DecoyPlacer.CountUsable(ledger, rep));
        File.Delete(Path.Combine(root, "1000c004", "1000c004.txt"));
        Assert.Equal(255, DecoyPlacer.CountUsable(ledger, DecoyPlacer.Verify(root, ledger)));
    }

    [Fact]
    public void Missing_parts_of_a_record_of_1_1_0_are_put_back_under_the_same_names()
    {
        using var t = new TempDir();
        var (root, ledger) = Make(t);
        Directory.Delete(Path.Combine(root, "1000c007"), true);                 // a whole folder (its file is a jpg)
        File.Delete(Path.Combine(root, "1000c003", "1000c003.pdf"));
        File.Delete(Path.Combine(root, "1000c100", "1000c100"));
        var r = DecoyPlacer.RestoreMissing(root, ledger);
        Assert.Empty(r.Failed);
        Assert.Equal(3 + 1 + 1, r.Restored.Count);
        Assert.Equal(ledger.Entries.Select(e => e.Rel), r.Ledger.Entries.Select(e => e.Rel));
        var rep = DecoyPlacer.Verify(root, r.Ledger);
        Assert.True(rep.IsClean);
        Assert.Equal(256, DecoyPlacer.CountUsable(r.Ledger, rep));
        Assert.Equal(257, Directory.GetDirectories(root).Length);              // not turned into the new shape by itself
    }

    [Fact]
    public void A_record_of_1_1_0_can_be_removed_and_only_what_it_lists_goes()
    {
        using var t = new TempDir();
        var (root, ledger) = Make(t);
        File.WriteAllText(Path.Combine(root, "mine.txt"), "mine");
        var r = DecoyRemover.RemoveMatching(root, ledger);
        Assert.Empty(r.Kept);
        Assert.Equal(ledger.Entries.Count, r.Removed.Count);
        Assert.Equal(new[] { "mine.txt" }, Directory.EnumerateFileSystemEntries(root).Select(x => Path.GetFileName(x)));
    }

    [Fact]
    public void A_record_of_1_1_0_is_watched_with_a_lock_on_every_file()
    {
        using var t = new TempDir();
        var (root, ledger) = Make(t);
        using var w = new DecoyWatch(root, ledger);
        w.Start();
        Assert.Equal(new UsableDecoys(256, 256), w.CountUsable());
        Assert.Equal(0, w.MissingLockCount);
    }
}
