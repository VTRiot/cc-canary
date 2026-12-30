using System.Security.Cryptography;
using CcCanary.Core.Places;

namespace CcCanary.Core.Decoys;

public sealed record KeptDecoy(string Rel, string Reason);

/// <param name="Removed">Removed by this call (matched the record).</param>
/// <param name="AlreadyGone">In the record but not on disk any more (nothing to remove).</param>
/// <param name="Kept">Left alone: changed, replaced, not empty, a link, or could not be removed.</param>
/// <param name="Remaining">The record entries that were kept (what is still on disk and still ours to report).</param>
public sealed record RemoveOutcome(IReadOnlyList<string> Removed, IReadOnlyList<string> AlreadyGone, IReadOnlyList<KeptDecoy> Kept, DecoyLedger Remaining);

/// <summary>
/// Takes the decoys of one guarded folder away, and only the ones that still match the record (design doc "囮の片付け": only our own decoys that match the record, no recursive delete).
/// Children go before their folder (the record lists a folder before what is inside, so it is walked backwards). A file is opened exclusively, its size and hash are
/// compared with the record, and only then it is deleted; a changed file stays. A folder is removed only with the OS's "remove an empty folder" operation, so a folder with
/// anything else inside stays. A link (reparse point) is never followed or removed. Anything in the folder that is not in the record is never looked at.
/// At a drive root only the entries in the two decoy folders are taken away: whatever else a record may say is kept.
/// PROVISIONAL: no "消す途中" mark is written to the record first (an interrupted run is simply run again: what is gone counts as already gone); the match and the delete
/// are two steps, not one handle.
/// </summary>
public static class DecoyRemover
{
    public static RemoveOutcome RemoveMatching(string root, DecoyLedger ledger)
    {
        string? problem = LedgerStore.Validate(ledger);
        if (problem is not null) throw new InvalidOperationException("Ledger is not usable: " + problem);
        string full = Path.GetFullPath(root);
        bool atRoot = DecoyPlacer.RootGate(full, nameof(root));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        string prefix = PlacePaths.Prefix(full);

        var removed = new List<string>(); var gone = new List<string>(); var kept = new List<KeptDecoy>();
        var keptEntries = new List<LedgerEntry>();
        void Keep(LedgerEntry e, string why) { kept.Add(new KeptDecoy(e.Rel, why)); keptEntries.Add(e); }

        foreach (var e in ledger.Entries.Reverse())
        {
            string target = PlacePaths.Under(full, e.Rel);
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { Keep(e, "outside the folder"); continue; }
            if (atRoot && !PlacePaths.IsRootScope(e.Rel, e.IsDirectory)) { Keep(e, "not in a decoy folder of the drive root"); continue; }
            try
            {
                if (e.Rel.LastIndexOf('\\') is > 0 and int cut && PlacePaths.PassesALink(full, e.Rel[..cut])) { Keep(e, "its folder is a link"); continue; }
                if (e.IsDirectory) RemoveFolder(e, target, removed, gone, Keep);
                else RemoveFile(e, target, removed, gone, Keep);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Keep(e, ex.GetType().Name + ": " + ex.Message);
            }
        }
        keptEntries.Reverse();   // back to the record's order
        return new RemoveOutcome(removed, gone, kept, new DecoyLedger(ledger.Format, ledger.Root, keptEntries));
    }

    private static void RemoveFolder(LedgerEntry e, string target, List<string> removed, List<string> gone, Action<LedgerEntry, string> keep)
    {
        if (File.Exists(target)) { keep(e, "a file stands where the folder was"); return; }
        if (!Directory.Exists(target)) { gone.Add(e.Rel); return; }
        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) { keep(e, "the folder is a link"); return; }
        try
        {
            Directory.Delete(target, false);   // the OS refuses when anything is inside
            removed.Add(e.Rel);
        }
        catch (IOException) when (Directory.Exists(target))
        {
            keep(e, "not empty or in use");
        }
    }

    private static void RemoveFile(LedgerEntry e, string target, List<string> removed, List<string> gone, Action<LedgerEntry, string> keep)
    {
        if (Directory.Exists(target)) { keep(e, "a folder stands where the file was"); return; }
        if (!File.Exists(target)) { gone.Add(e.Rel); return; }
        if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) { keep(e, "the file is a link"); return; }
        string hash;
        using (var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (fs.Length != e.Size) { keep(e, "changed (size)"); return; }
            hash = Convert.ToHexString(SHA256.HashData(fs));
        }
        if (!string.Equals(hash, e.Sha256, StringComparison.OrdinalIgnoreCase)) { keep(e, "changed (content)"); return; }
        File.Delete(target);
        removed.Add(e.Rel);
    }
}
