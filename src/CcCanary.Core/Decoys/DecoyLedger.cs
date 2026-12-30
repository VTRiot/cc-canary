using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CcCanary.Core.Decoys;

/// <summary>One placed decoy. Rel is relative to the guarded folder (backslashes). Sha256 is upper-case hex, empty for folders.</summary>
public sealed record LedgerEntry(string Rel, DecoyKind Kind, long Size, string Sha256, DateTimeOffset PlacedAt)
{
    public bool IsDirectory => Kind is DecoyKind.HeadDir or DecoyKind.TailDir;
}

/// <summary>The record ("控え") of what was placed in one guarded folder.</summary>
public sealed record DecoyLedger(int Format, string Root, IReadOnlyList<LedgerEntry> Entries)
{
    public const int CurrentFormat = 1;
}

public enum LedgerLoadStatus { Ok, Missing, Corrupt }

public sealed record LedgerLoadResult(LedgerLoadStatus Status, DecoyLedger? Ledger, string? Problem);

/// <summary>Test seams for the failure paths of Save. Production code passes null.</summary>
public sealed record LedgerSaveHooks(Func<Stream, Stream>? WrapTempStream = null, Action? BeforeReplace = null);

/// <summary>
/// Saves the ledger by writing a separate file next to it and then replacing: if the process dies at any point the old ledger or the new one
/// is on disk (design doc revision 11: the ledger replacement must leave the previous or the next one). Loading tells "missing" from "corrupt".
/// </summary>
public static class LedgerStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string TempPathFor(string path) => path + ".new";

    public static void Save(string path, DecoyLedger ledger, LedgerSaveHooks? hooks = null)
    {
        string full = Path.GetFullPath(path);
        string temp = TempPathFor(full);
        string? dir = Path.GetDirectoryName(full);
        if (dir is not null) Directory.CreateDirectory(dir);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ledger, Options));
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                Stream s = hooks?.WrapTempStream?.Invoke(fs) ?? fs;
                s.Write(bytes, 0, bytes.Length);
                s.Flush();
                fs.Flush(true); // reach the disk before the replacement
            }
            hooks?.BeforeReplace?.Invoke();
            if (File.Exists(full)) File.Replace(temp, full, null);
            else File.Move(temp, full);
        }
        catch
        {
            // Only our own temp file; the previous ledger was not touched.
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static LedgerLoadResult Load(string path)
    {
        if (!File.Exists(path)) return new LedgerLoadResult(LedgerLoadStatus.Missing, null, null);
        DecoyLedger? l;
        try
        {
            l = JsonSerializer.Deserialize<DecoyLedger>(File.ReadAllBytes(path), Options);
        }
        catch (JsonException e) { return Corrupt(e.Message); }
        catch (NotSupportedException e) { return Corrupt(e.Message); }
        if (l is null) return Corrupt("empty");
        string? problem = Validate(l);
        return problem is null ? new LedgerLoadResult(LedgerLoadStatus.Ok, l, null) : Corrupt(problem);
    }

    private static LedgerLoadResult Corrupt(string why) => new(LedgerLoadStatus.Corrupt, null, why);

    /// <summary>A ledger is a list of things the product may later remove: a path that leaves the guarded folder makes the ledger unusable.</summary>
    internal static string? Validate(DecoyLedger l)
    {
        if (l.Format != DecoyLedger.CurrentFormat) return "format " + l.Format;
        if (string.IsNullOrEmpty(l.Root)) return "no root";
        if (l.Entries is null) return "no entries";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in l.Entries)
        {
            if (e is null || string.IsNullOrEmpty(e.Rel)) return "empty path";
            if (!IsSafeRel(e.Rel)) return "path leaves the folder: " + e.Rel;
            if (!Enum.IsDefined(e.Kind)) return "kind of " + e.Rel;
            if (e.Sha256 is null || e.Size < 0) return "values of " + e.Rel;
            if (!seen.Add(e.Rel)) return "duplicate " + e.Rel;
        }
        return null;
    }

    internal static bool IsSafeRel(string rel)
    {
        if (Path.IsPathRooted(rel) || rel.Contains(':') || rel.Contains('/')) return false;
        foreach (var seg in rel.Split('\\'))
            if (seg.Length == 0 || seg == "." || seg == "..") return false;
        return true;
    }
}
