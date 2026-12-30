using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CcCanary.Core.Places;

namespace CcCanary.Core.Decoys;

public sealed record PlacementResult(DecoyLedger Ledger, IReadOnlyList<string> NamesBeforeFirstDecoy);

public sealed class DecoyPlacementException : Exception
{
    /// <summary>What had been created when it failed (so a later cleanup can find it).</summary>
    public DecoyLedger Partial { get; }
    public DecoyPlacementException(string message, DecoyLedger partial, Exception inner) : base(message, inner) => Partial = partial;
}

/// <summary>Result of comparing the folder with the ledger. Extra only looks at decoy-shaped names and inside decoy folders; the user's own files are not extra.</summary>
public sealed record VerifyReport(
    IReadOnlyList<string> Ok,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Modified,
    IReadOnlyList<string> Extra)
{
    public bool IsClean => Missing.Count == 0 && Modified.Count == 0 && Extra.Count == 0;
}

public static class DecoyPlacer
{
    /// <summary>Tests only: called with the folder and the name before each item of a first placing.</summary>
    internal static Action<string, string>? BeforeItemForTest { get; set; }

    /// <summary>True for the root of a drive or of a share. A drive root takes decoy folders only, and only on a fixed NTFS drive (PlacePaths.MayHoldDecoysAtRoot).</summary>
    public static bool IsVolumeRoot(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        return root is not null && string.Equals(root.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates the planned folders and files directly inside <paramref name="root"/> and nowhere else.
    /// Refuses (before creating anything) when the folder is missing, is a root that may not hold decoys, or already has an item with a decoy name.
    /// Names that sort before the first decoy are returned so the caller can tell the user.
    /// </summary>
    public static PlacementResult Place(string root, DecoyPlan? plan = null, DateTimeOffset? now = null)
    {
        plan ??= DecoyPlan.Create();
        string full = Path.GetFullPath(root);
        if (RootGate(full, nameof(root))) plan = plan.ForRoot();
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        var existing = Directory.EnumerateFileSystemEntries(full).Select(p => Path.GetFileName(p)).ToList();
        var conflicts = plan.FindConflicts(existing);
        if (conflicts.Count > 0) throw new InvalidOperationException("Names already exist: " + string.Join(", ", conflicts));

        var time = now ?? DateTimeOffset.UtcNow;
        var entries = new List<LedgerEntry>();
        string prefix = PlacePaths.Prefix(full);
        try
        {
            foreach (var item in plan.Items)
            {
                BeforeItemForTest?.Invoke(full, item.Rel);
                string target = PlacePaths.Under(full, item.Rel);
                if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Planned path leaves the folder: " + item.Rel);
                if (item.Kind is DecoyKind.HeadDir or DecoyKind.TailDir)
                {
                    // it was not there when the names were read: one that came since is somebody else's (or a link to somewhere else)
                    if (Directory.Exists(target)) throw new IOException("A folder of this name appeared while placing: " + item.Rel);
                    Directory.CreateDirectory(target);
                    if (PlacePaths.PassesALink(full, item.Rel)) throw new IOException("The folder is a link: " + item.Rel);
                    entries.Add(new LedgerEntry(item.Rel, item.Kind, 0, "", time));
                    continue;
                }
                byte[] data = DecoyContent.Build(item.Kind, item.Rel, time);
                if (PlacePaths.PassesALink(full, item.Rel)) throw new IOException("The folder became a link while placing: " + item.Rel);
                using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)) fs.Write(data);
                entries.Add(new LedgerEntry(item.Rel, item.Kind, data.Length, Convert.ToHexString(SHA256.HashData(data)), time));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new DecoyPlacementException("Placing stopped after " + entries.Count + " items: " + e.Message,
                new DecoyLedger(DecoyLedger.CurrentFormat, full, entries), e);
        }
        return new PlacementResult(new DecoyLedger(DecoyLedger.CurrentFormat, full, entries), DecoyPlan.FindNamesBeforeFirstDecoy(existing));
    }

    /// <summary>What <see cref="RestoreMissing"/> did. Ledger is the record after it (re-made files have their own size and hash).</summary>
    public sealed record RestoreResult(DecoyLedger Ledger, IReadOnlyList<string> Restored, IReadOnlyList<string> Failed);

    /// <summary>
    /// Puts back the decoys of the record that are missing (the "置き直し"). Only missing items are made: an item that exists but differs is left alone
    /// (it is not ours to overwrite; the inspection reports it). Folders come first (the record lists them before what is inside).
    /// A re-made file is not always byte-identical (zip-based files carry a time), so the record's size and hash for it are updated to what was written.
    /// Never touches anything outside the guarded folder.
    /// </summary>
    public static RestoreResult RestoreMissing(string root, DecoyLedger ledger, DateTimeOffset? now = null)
    {
        string? problem = LedgerStore.Validate(ledger);
        if (problem is not null) throw new InvalidOperationException("Ledger is not usable: " + problem);
        string full = Path.GetFullPath(root);
        bool atRoot = RootGate(full, nameof(root));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        string prefix = PlacePaths.Prefix(full);
        var time = now ?? DateTimeOffset.UtcNow;
        var restored = new List<string>(); var failed = new List<string>();
        var entries = new List<LedgerEntry>(ledger.Entries.Count);
        foreach (var e in ledger.Entries)
        {
            string target = PlacePaths.Under(full, e.Rel);
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || (atRoot && !PlacePaths.IsRootScope(e.Rel, e.IsDirectory))) { failed.Add(e.Rel); entries.Add(e); continue; }
            try
            {
                if (PlacePaths.PassesALink(full, e.Rel)) { failed.Add(e.Rel); entries.Add(e); continue; }   // a decoy folder swapped for a link: what is made here would land somewhere else
                if (e.IsDirectory)
                {
                    if (File.Exists(target)) { failed.Add(e.Rel); entries.Add(e); continue; }   // a file in a folder's place: not ours to remove
                    if (!Directory.Exists(target)) { Directory.CreateDirectory(target); restored.Add(e.Rel); }
                    entries.Add(e);
                    continue;
                }
                if (File.Exists(target) || Directory.Exists(target)) { entries.Add(e); continue; }   // there (maybe modified): left as it is
                string? parent = Path.GetDirectoryName(target);
                if (parent is null || !Directory.Exists(parent)) { failed.Add(e.Rel); entries.Add(e); continue; }   // its folder is not there and is not in the record
                byte[] data = DecoyContent.Build(e.Kind, e.Rel, time);
                using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None)) fs.Write(data);
                restored.Add(e.Rel);
                entries.Add(new LedgerEntry(e.Rel, e.Kind, data.Length, Convert.ToHexString(SHA256.HashData(data)), time));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                failed.Add(e.Rel);
                entries.Add(e);
            }
        }
        return new RestoreResult(new DecoyLedger(ledger.Format, ledger.Root, entries), restored, failed);
    }

    /// <summary>Returns true for a root that may hold decoys, false for an ordinary folder; throws for a root that may not.</summary>
    internal static bool RootGate(string full, string parameter)
    {
        if (!PlacePaths.IsRootPlace(full)) return false;
        if (!PlacePaths.MayHoldDecoysAtRoot(full)) throw new ArgumentException("This root is not a place for decoys (only a fixed NTFS drive).", parameter);
        return true;
    }

    private static readonly Regex DecoyShaped = new("^(\uFF5A)?1000c[0-9]{3}(\\.[A-Za-z0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Compares what is on disk with the ledger: content hash and size for files, existence for folders.</summary>
    public static VerifyReport Verify(string root, DecoyLedger ledger)
    {
        string? problem = LedgerStore.Validate(ledger);
        if (problem is not null) throw new InvalidOperationException("Ledger is not usable: " + problem);
        string full = Path.GetFullPath(root);
        var ok = new List<string>(); var missing = new List<string>(); var modified = new List<string>(); var extra = new List<string>();
        var known = new HashSet<string>(ledger.Entries.Select(e => e.Rel), StringComparer.OrdinalIgnoreCase);

        foreach (var e in ledger.Entries)
        {
            string path = Path.Combine(full, e.Rel);
            if (PlacePaths.PassesALink(full, e.Rel)) { modified.Add(e.Rel); continue; }   // what is behind a link is not what was placed, however alike
            if (e.IsDirectory)
            {
                if (Directory.Exists(path)) ok.Add(e.Rel);
                else if (File.Exists(path)) modified.Add(e.Rel);
                else missing.Add(e.Rel);
                continue;
            }
            if (Directory.Exists(path)) { modified.Add(e.Rel); continue; }
            if (!File.Exists(path)) { missing.Add(e.Rel); continue; }
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length != e.Size) { modified.Add(e.Rel); continue; }
                string h = Convert.ToHexString(SHA256.HashData(fs));
                if (string.Equals(h, e.Sha256, StringComparison.OrdinalIgnoreCase)) ok.Add(e.Rel); else modified.Add(e.Rel);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                modified.Add(e.Rel); // cannot be read, so it cannot be confirmed to match
            }
        }

        if (Directory.Exists(full))
        {
            foreach (var p in Directory.EnumerateFileSystemEntries(full))
            {
                string n = Path.GetFileName(p);
                if (DecoyShaped.IsMatch(n) && !known.Contains(n)) extra.Add(n);
            }
            foreach (var e in ledger.Entries.Where(x => x.IsDirectory))
            {
                string dir = Path.Combine(full, e.Rel);
                if (!Directory.Exists(dir) || PlacePaths.PassesALink(full, e.Rel)) continue;
                foreach (var p in Directory.EnumerateFileSystemEntries(dir))
                {
                    string rel = e.Rel + "\\" + Path.GetFileName(p);
                    if (!known.Contains(rel)) extra.Add(rel);
                }
            }
        }
        return new VerifyReport(ok, missing, modified, extra);
    }

    /// <summary>
    /// "Usable decoys": head decoy files which match the ledger, whose folder matches too (and, when given, which still have their lock).
    /// The screen shows this as n / 256. What "match" means is the report's: Verify compares the content (at the start and at each inspection), the watch's own report names and sizes only. The same rule serves the records of 1.1.0 (one folder per file).
    /// </summary>
    public static int CountUsable(DecoyLedger ledger, VerifyReport report, Func<string, bool>? hasLock = null)
    {
        var ok = new HashSet<string>(report.Ok, StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(ledger.Entries.Where(e => e.Kind == DecoyKind.HeadDir && ok.Contains(e.Rel)).Select(e => e.Rel), StringComparer.OrdinalIgnoreCase);
        return ledger.Entries.Count(e => e.Kind == DecoyKind.HeadFile && ok.Contains(e.Rel)
            && folders.Contains(e.Rel.Split('\\')[0]) && (hasLock is null || hasLock(e.Rel)));
    }
}
