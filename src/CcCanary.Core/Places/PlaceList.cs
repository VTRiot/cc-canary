using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CcCanary.Core.State;

namespace CcCanary.Core.Places;

/// <summary>One guarded place: the folder and the state it was last in (P0 is never stored: a place that is not listed has no entry).</summary>
public sealed record PlaceEntry(string Path, PlaceState State);

/// <summary>The list of guarded places ("場所の一覧") the service keeps in its settings folder.</summary>
public sealed record PlaceList(int Format, IReadOnlyList<PlaceEntry> Places)
{
    public const int CurrentFormat = 1;
}

public enum PlaceListLoadStatus { Ok, Missing, Corrupt }

public sealed record PlaceListLoadResult(PlaceListLoadStatus Status, PlaceList? List, string? Problem);

/// <summary>Test seams for the failure paths of Save. Production code passes null.</summary>
public sealed record PlaceSaveHooks(Func<Stream, Stream>? WrapTempStream = null, Action? BeforeReplace = null);

/// <summary>
/// Saves the list by writing a separate file next to it and then replacing (same idea as the decoy record): the old list or the new one
/// is on disk whenever the process dies. Loading tells "missing" from "corrupt".
/// </summary>
public static class PlaceStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string TempPathFor(string path) => path + ".new";

    public static void Save(string path, PlaceList list, PlaceSaveHooks? hooks = null)
    {
        string? problem = Validate(list);
        if (problem is not null) throw new ArgumentException("Place list is not usable: " + problem, nameof(list));
        string full = System.IO.Path.GetFullPath(path);
        string temp = TempPathFor(full);
        string? dir = System.IO.Path.GetDirectoryName(full);
        if (dir is not null) Directory.CreateDirectory(dir);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(list, Options));
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                Stream s = hooks?.WrapTempStream?.Invoke(fs) ?? fs;
                s.Write(bytes, 0, bytes.Length);
                s.Flush();
                fs.Flush(true);
            }
            hooks?.BeforeReplace?.Invoke();
            if (File.Exists(full)) File.Replace(temp, full, null);
            else File.Move(temp, full);
        }
        catch
        {
            // Only our own temp file; the previous list was not touched.
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static PlaceListLoadResult Load(string path)
    {
        if (!File.Exists(path)) return new PlaceListLoadResult(PlaceListLoadStatus.Missing, null, null);
        PlaceList? l;
        try
        {
            l = JsonSerializer.Deserialize<PlaceList>(File.ReadAllBytes(path), Options);
        }
        catch (JsonException e) { return Corrupt(e.Message); }
        catch (NotSupportedException e) { return Corrupt(e.Message); }
        if (l is null) return Corrupt("empty");
        string? problem = Validate(l);
        return problem is null ? new PlaceListLoadResult(PlaceListLoadStatus.Ok, l, null) : Corrupt(problem);
    }

    private static PlaceListLoadResult Corrupt(string why) => new(PlaceListLoadStatus.Corrupt, null, why);

    /// <summary>A place is a full path to a folder, listed once (case ignored). P0 is not a stored state.</summary>
    public static string? Validate(PlaceList l)
    {
        if (l.Format != PlaceList.CurrentFormat) return "format " + l.Format;
        if (l.Places is null) return "no places";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in l.Places)
        {
            if (p is null || string.IsNullOrWhiteSpace(p.Path)) return "empty path";
            if (!System.IO.Path.IsPathFullyQualified(p.Path)) return "path is not a full path: " + p.Path;
            if (!Enum.IsDefined(p.State) || p.State == PlaceState.P0NotListed) return "state of " + p.Path;
            if (!seen.Add(NormalizeKey(p.Path))) return "duplicate " + p.Path;
        }
        return null;
    }

    /// <summary>The form two spellings of one folder share (full path, no trailing separator).</summary>
    public static string NormalizeKey(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        string root = System.IO.Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\') : full;
    }
}
