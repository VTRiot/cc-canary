namespace CcCanary.Core.Places;

public enum PlaceRefusal
{
    None,
    /// <summary>Not a full local path (relative, UNC, device path, or empty).</summary>
    NotFullPath,
    /// <summary>A name with a short-name mark (~1): it could point into a folder this check refuses by its long name.</summary>
    ShortName,
    DriveRoot,
    /// <summary>Windows or Program Files (or anything under them).</summary>
    SystemFolder,
    /// <summary>The shared ProgramData folder itself (an app's own folder under it is fine).</summary>
    SharedRoot,
    /// <summary>The Users folder, or a user's profile folder itself (folders inside it are fine).</summary>
    UserProfileRoot,
    /// <summary>CC Canary's own settings place (or anything under it).</summary>
    OwnFolder,
    NotFound,
    ReparsePoint,
    /// <summary>Not a fixed local NTFS volume.</summary>
    NotNtfs,
    /// <summary>A decoy folder of a guarded place (or inside one).</summary>
    DecoyFolder,
}

/// <param name="WindowsDir">Windows folder.</param>
/// <param name="ProgramFilesDirs">Program Files (and the x86 one).</param>
/// <param name="ProgramDataDir">The shared ProgramData folder.</param>
/// <param name="UsersDir">The folder that holds the profiles (C:\Users).</param>
/// <param name="OwnDir">CC Canary's settings place.</param>
/// <param name="CheckVolume">Production: true. Tests that cannot know the volume's format may turn it off.</param>
public sealed record PlaceRuleContext(string WindowsDir, IReadOnlyList<string> ProgramFilesDirs, string ProgramDataDir, string UsersDir, string OwnDir, bool CheckVolume = true)
{
    // Tests only replace these four, so that a drive root (e.g. Q:) is never asked of the real disk.
    internal Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;
    internal Func<string, FileAttributes> AttributesOf { get; init; } = File.GetAttributes;
    internal Func<string, (DriveType Type, string Format)>? DriveOf { get; init; }
    /// <summary>A junction or a symbolic link (not the marks that a cloud storage puts on its folders).</summary>
    internal Func<string, bool> LeadsElsewhere { get; init; } = p => new DirectoryInfo(p).LinkTarget is not null;

    public static PlaceRuleContext ForThisMachine(string ownDir)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var pf = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(s => !string.IsNullOrEmpty(s)).ToList();
        string root = Path.GetPathRoot(win) ?? "C:\\";
        return new PlaceRuleContext(win, pf, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.Combine(root, "Users"), ownDir);
    }
}

/// <summary>
/// Which folders may be added as a guarded place (design doc "場所の追加の検め" and the task's list: Windows, Program Files, the shared ProgramData
/// folder itself, a user's profile folder itself, CC Canary's own place and the decoy folders of the guarded places are refused; a drive root is accepted only for
/// a fixed NTFS drive). The string checks come first and never touch the disk, so a folder refused by its name is never opened or listed. PROVISIONAL: "the requesting person can list and write" is not checked (the pipe is for administrators);
/// the reparse check looks at the folder itself only; 8.3 short names are refused instead of being expanded.
/// </summary>
public static class PlaceRules
{
    /// <param name="guarded">The places guarded now (their decoy folders cannot become places). Null = none.</param>
    public static PlaceRefusal Check(string? path, PlaceRuleContext ctx, IReadOnlyCollection<string>? guarded = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return PlaceRefusal.NotFullPath;
        string full;
        try
        {
            if (path.StartsWith("\\\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)) return PlaceRefusal.NotFullPath;
            full = PlaceStore.NormalizeKey(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return PlaceRefusal.NotFullPath; }
        if (full.StartsWith("\\\\", StringComparison.Ordinal) || full.Length < 3 || full[1] != ':') return PlaceRefusal.NotFullPath;
        foreach (var seg in full.Split('\\'))
        {
            int tilde = seg.IndexOf('~');
            if (tilde >= 0 && tilde + 1 < seg.Length && char.IsAsciiDigit(seg[tilde + 1])) return PlaceRefusal.ShortName;
        }

        string key = full;   // no separator at the end, except for a drive root ("C:\"): "C:" would be the current folder of that drive
        bool root = PlacePaths.IsRootPlace(key);
        if (Same(key, ctx.UsersDir) || Same(Path.GetDirectoryName(key), ctx.UsersDir)) return PlaceRefusal.UserProfileRoot;
        if (Same(key, ctx.ProgramDataDir)) return PlaceRefusal.SharedRoot;
        if (SameOrUnder(key, ctx.WindowsDir) || ctx.ProgramFilesDirs.Any(d => SameOrUnder(key, d))) return PlaceRefusal.SystemFolder;
        if (SameOrUnder(key, ctx.OwnDir)) return PlaceRefusal.OwnFolder;
        // whichever was listed first: neither this folder in a decoy folder of a place, nor a place in what would be a decoy folder of this one
        if (guarded is not null && (PlacePaths.IsInDecoyFolder(key, guarded) || guarded.Any(g => PlacePaths.IsInDecoyFolder(g, [key])))) return PlaceRefusal.DecoyFolder;

        // Only now the disk is looked at.
        try
        {
            // the kind of the drive is asked for a root whatever CheckVolume says, and before the drive is looked into
            if (root && !PlacePaths.MayHoldDecoysAtRoot(key, ctx.DriveOf)) return PlaceRefusal.DriveRoot;
            // a folder above that is a link: the same folder has another name, so the place could sit in decoys unseen, and the history (which tells the real path) would never match it
            for (string? up = Path.GetDirectoryName(key); up is not null && !PlacePaths.IsRootPlace(up); up = Path.GetDirectoryName(up))
                if (ctx.LeadsElsewhere(up)) return PlaceRefusal.ReparsePoint;
            if (!ctx.DirectoryExists(key)) return PlaceRefusal.NotFound;
            if ((ctx.AttributesOf(key) & FileAttributes.ReparsePoint) != 0) return PlaceRefusal.ReparsePoint;
            if (!root && ctx.CheckVolume)
            {
                var (type, format) = (ctx.DriveOf ?? PlacePaths.AskWindows)(key);
                if (type != DriveType.Fixed || !string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase)) return PlaceRefusal.NotNtfs;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return PlaceRefusal.NotFound; }
        return PlaceRefusal.None;
    }

    private static string Trim(string s) => s.TrimEnd('\\');

    private static bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

    private static bool SameOrUnder(string key, string? dir) =>
        !string.IsNullOrEmpty(dir) && (Same(key, dir) || key.StartsWith(Trim(dir) + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>The words the person sees, in the current language.</summary>
    public static string Words(PlaceRefusal r) => r switch
    {
        PlaceRefusal.NotFullPath => CcCanary.Core.Language.Words.T("フォルダの場所をドライブの文字から全部書いてください（ネットワークの場所は使えません）"),
        PlaceRefusal.ShortName => CcCanary.Core.Language.Words.T("短い名前（~1 のような名前）は使えません。ふつうの名前で指定してください"),
        PlaceRefusal.DriveRoot => CcCanary.Core.Language.Words.T("このドライブの直下は守れません（NTFS の内蔵ドライブの直下だけ守れます）"),
        PlaceRefusal.DecoyFolder => CcCanary.Core.Language.Words.T("ほかの守る場所の囮のフォルダ（とその中）は守る場所にできません"),
        PlaceRefusal.SystemFolder => CcCanary.Core.Language.Words.T("Windows と Program Files（とその中）は守る場所にできません"),
        PlaceRefusal.SharedRoot => CcCanary.Core.Language.Words.T("ProgramData そのものは守る場所にできません。アプリごとのフォルダを選んでください"),
        PlaceRefusal.UserProfileRoot => CcCanary.Core.Language.Words.T("ユーザーのフォルダそのもの（C:\\Users とその直下）は守る場所にできません。中のフォルダを選んでください"),
        PlaceRefusal.OwnFolder => CcCanary.Core.Language.Words.T("CC Canary 自身の置き場（とその中）は守る場所にできません"),
        PlaceRefusal.NotFound => CcCanary.Core.Language.Words.T("そのフォルダは見つかりません"),
        PlaceRefusal.ReparsePoint => CcCanary.Core.Language.Words.T("リンク（ジャンクションなど）のフォルダは守る場所にできません。実体のフォルダを選んでください"),
        PlaceRefusal.NotNtfs => CcCanary.Core.Language.Words.T("NTFS の内蔵ドライブのフォルダだけ守れます"),
        _ => "",
    };
}
