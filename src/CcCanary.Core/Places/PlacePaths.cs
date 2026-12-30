using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CcCanary.Core.Decoys;

namespace CcCanary.Core.Places;

/// <summary>
/// The paths of a guarded place, in one spot. A drive root is always written with its separator ("C:\"): "C:" means the current folder of drive C to the OS,
/// so cutting the separator off a root would put decoys (or take them away) somewhere else.
/// At a drive root only the two decoy folders and what is inside them belong to CC Canary: nothing else there is placed, watched, recorded or removed.
/// </summary>
public static class PlacePaths
{
    // Folders the tests treat as a drive root (no real root is ever used by a test). Nothing outside the test assemblies can add to it.
    private static readonly ConcurrentDictionary<string, int> TestRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tests only (set once when a test assembly is loaded): no real drive root is accepted, so a test cannot place or remove anything on one.</summary>
    internal static bool RealRootsForbiddenForTests { get; set; }

    /// <summary>Tests only: a scratch folder under the system temp folder behaves as a drive root until the returned object is disposed.</summary>
    internal static IDisposable TreatAsRootForTest(string folder)
    {
        string full = PlaceStore.NormalizeKey(folder);
        if (!full.StartsWith(Prefix(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only a folder under the temp folder can stand for a root.", nameof(folder));
        TestRoots[full] = 1;
        return new Undo(full);
    }

    private sealed class Undo(string key) : IDisposable
    {
        public void Dispose() => TestRoots.TryRemove(key, out _);
    }

    /// <summary>The folder with a separator at its end (one, never two).</summary>
    public static string Prefix(string folder) => folder.EndsWith('\\') ? folder : folder + "\\";

    /// <summary>The full path of a decoy (rel) in a place.</summary>
    public static string Under(string place, string rel) => Path.GetFullPath(Path.Combine(Prefix(place), rel));

    /// <summary>True for a place that is a drive (or share) root.</summary>
    public static bool IsRootPlace(string path)
    {
        string full = PlaceStore.NormalizeKey(path);
        return TestRoots.ContainsKey(full) || DecoyPlacer.IsVolumeRoot(full);
    }

    /// <summary>
    /// May decoys be put in this root? Only the root of a drive letter that Windows calls a fixed drive, formatted NTFS. A network or removable drive and a share root are not.
    /// </summary>
    /// <param name="drive">The question about the drive (tests give their own). Null = ask Windows.</param>
    internal static bool MayHoldDecoysAtRoot(string root, Func<string, (DriveType Type, string Format)>? drive = null)
    {
        string full = PlaceStore.NormalizeKey(root);
        if (TestRoots.ContainsKey(full)) return true;
        if (drive is null && RealRootsForbiddenForTests) return false;
        if (full.Length != 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\') return false;
        try
        {
            var (type, format) = (drive ?? AskWindows)(full);
            return type == DriveType.Fixed && string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static (DriveType Type, string Format) AskWindows(string path)
    {
        var d = new DriveInfo(Path.GetPathRoot(path)!);
        return (d.DriveType, d.DriveFormat);
    }

    /// <summary>Does the way from the place down to this item (the item included) pass a link? What is behind a link is another place: nothing is put there or taken away. An item that is not there is no link.</summary>
    public static bool PassesALink(string place, string rel)
    {
        string at = Prefix(place);
        foreach (var part in rel.Split('\\'))
        {
            at = Path.Combine(at, part);
            try { if ((File.GetAttributes(at) & FileAttributes.ReparsePoint) != 0) return true; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }   // cannot be told apart from a link: left alone
        }
        return false;
    }

    /// <summary>Is this item of a root place one of CC Canary's: one of the two decoy folders (a folder), or a file directly inside one (a file)? The kind and the depth have to go together.</summary>
    public static bool IsRootScope(string rel, bool isDirectory)
    {
        var parts = rel.Split('\\');
        if (parts.Length != (isDirectory ? 1 : 2)) return false;
        string first = parts[0];
        return string.Equals(first, DecoyPlan.HeadName(0), StringComparison.OrdinalIgnoreCase) || string.Equals(first, DecoyPlan.TailName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The folders under which the history of file requests is kept for a place: the place itself, or for a root its two decoy folders only.</summary>
    public static IReadOnlyList<string> RecordPrefixes(string place) =>
        IsRootPlace(place)
            ? new[] { Prefix(Under(place, DecoyPlan.HeadName(0))), Prefix(Under(place, DecoyPlan.TailName)) }
            : new[] { Prefix(place) };

    // the names of decoy folders, including the 256 of the older records (1000c000 .. 1000c255)
    private static readonly Regex DecoyFolderName = new("^(" + DecoyPlan.FullWidthZ + ")?1000c[0-9]{3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Is the folder a decoy folder of one of the guarded places, or inside one? (Such a folder cannot be a place of its own.)</summary>
    public static bool IsInDecoyFolder(string full, IEnumerable<string> places)
    {
        foreach (var place in places)
        {
            string prefix = Prefix(place);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string first = full[prefix.Length..].Split('\\')[0];
            if (IsRootPlace(place) ? IsRootScope(first, isDirectory: true) : DecoyFolderName.IsMatch(first)) return true;
        }
        return false;
    }
}
