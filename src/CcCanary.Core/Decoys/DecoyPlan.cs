namespace CcCanary.Core.Decoys;

public enum DecoyKind { HeadDir, HeadDesc, HeadFile, TailDir, TailDesc, TailFile, TopFile }

/// <summary>One thing to place. Rel is relative to the guarded folder and uses backslashes. Extension has no dot; empty for folders and descriptions.</summary>
public sealed record PlannedDecoy(string Rel, DecoyKind Kind, string Extension);

/// <summary>
/// The names and kinds of decoys for one guarded folder: two folders and one file directly inside it.
/// The head folder 1000c000 holds a description (same name, no extension) and 256 decoy files 1000c000.ext .. 1000c255.ext (the 12 extensions in turn);
/// the tail folder (full-width z + 1000c000) holds a description and one decoy file per extension; the head file is 1000c000.txt.
/// Records written by 1.1.0 and before have 256 head folders with one file each (and one file in the tail folder). Everything that reads a record
/// (verify, count, put back, remove, watch) works from its entries, so both shapes are served.
/// </summary>
public sealed class DecoyPlan
{
    public const int HeadCount = 256;
    public const char FullWidthZ = '\uFF5A';

    /// <summary>Initial extensions, in assignment order (design doc: 12 kinds, 8 KB or more).</summary>
    public static readonly IReadOnlyList<string> Extensions =
        new[] { "docx", "xlsx", "pptx", "pdf", "txt", "md", "csv", "jpg", "png", "zip", "json", "sqlite" };

    /// <summary>Name (without extension) of the head folder's i-th decoy file; index 0 is also the folder's name.</summary>
    public static string HeadName(int index)
    {
        if (index < 0 || index >= HeadCount) throw new ArgumentOutOfRangeException(nameof(index));
        return "1000c" + index.ToString("D3");
    }

    public static readonly string TailName = FullWidthZ + "1000c000";

    /// <summary>Name (without extension) of the tail folder's i-th decoy file; index 0 is also the folder's name.</summary>
    public static string TailFileName(int index) => FullWidthZ + HeadName(index);
    public static readonly string HeadTopFileName = HeadName(0) + ".txt";

    public IReadOnlyList<PlannedDecoy> Items { get; }

    private DecoyPlan(IReadOnlyList<PlannedDecoy> items) => Items = items;

    /// <summary>The plan for a drive root: the two decoy folders and what is inside them. No bare file is put directly in a root (a person's process could not delete it, so it would never ring).</summary>
    internal DecoyPlan ForRoot() => new(Items.Where(i => CcCanary.Core.Places.PlacePaths.IsRootScope(i.Rel, i.Kind is DecoyKind.HeadDir or DecoyKind.TailDir)).ToList());

    /// <summary>Names directly under the guarded folder (the ones that decide the sort position).</summary>
    public IEnumerable<string> TopLevelNames =>
        Items.Where(i => !i.Rel.Contains('\\')).Select(i => i.Rel);

    public static DecoyPlan Create() => Create(HeadCount, Extensions);

    /// <summary>Tests only: the same shape with fewer head files and other kinds of files (the product always uses the one above).</summary>
    internal static DecoyPlan Create(int heads, IReadOnlyList<string> extensions)
    {
        var items = new List<PlannedDecoy>();
        void Folder(string folder, int count, Func<int, string> fileName, DecoyKind dir, DecoyKind desc, DecoyKind file)
        {
            // the folder comes before what is inside it (putting back walks the record forwards, removing walks it backwards)
            items.Add(new PlannedDecoy(folder, dir, ""));
            items.Add(new PlannedDecoy(folder + "\\" + folder, desc, ""));
            for (int i = 0; i < count; i++)
            {
                string ext = extensions[i % extensions.Count];
                items.Add(new PlannedDecoy(folder + "\\" + fileName(i) + "." + ext, file, ext));
            }
        }
        Folder(HeadName(0), heads, HeadName, DecoyKind.HeadDir, DecoyKind.HeadDesc, DecoyKind.HeadFile);
        Folder(TailName, extensions.Count, TailFileName, DecoyKind.TailDir, DecoyKind.TailDesc, DecoyKind.TailFile);
        items.Add(new PlannedDecoy(HeadTopFileName, DecoyKind.TopFile, "txt"));
        return new DecoyPlan(items);
    }

    /// <summary>
    /// Existing names that sort before the first decoy (1000c000). A deletion that goes in name order reaches these before any decoy,
    /// so the head decoys do not protect them. Report them when placing (design doc: names starting with . or $, other 1000c names, ...).
    /// </summary>
    public static IReadOnlyList<string> FindNamesBeforeFirstDecoy(IEnumerable<string> existingNames) =>
        existingNames.Where(n => NameOrder.Instance.Compare(n, HeadName(0)) < 0).ToList();

    /// <summary>True when no existing name sorts before the first decoy (the head decoys come first).</summary>
    public static bool FirstDecoyPrecedes(IEnumerable<string> existingNames) =>
        FindNamesBeforeFirstDecoy(existingNames).Count == 0;

    /// <summary>Existing names that sort after the tail decoy (the tail decoy does not come after them).</summary>
    public static IReadOnlyList<string> FindNamesAfterTail(IEnumerable<string> existingNames) =>
        existingNames.Where(n => NameOrder.Instance.Compare(n, TailName) > 0).ToList();

    /// <summary>Existing names that equal (ignoring case) a name this plan would create directly under the folder.</summary>
    public IReadOnlyList<string> FindConflicts(IEnumerable<string> existingNames)
    {
        var mine = new HashSet<string>(TopLevelNames, StringComparer.OrdinalIgnoreCase);
        return existingNames.Where(mine.Contains).ToList();
    }
}
