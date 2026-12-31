using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

// One line of the places list (design D3 scene 01 / 14): the state's name (P-name), usable decoys "n／256", last checked time.
public sealed record PlaceRow(
    string Name,
    string Path,
    PlaceState State,
    string StateName,
    string DecoyText,
    string CheckedText,
    string? GapReason,
    int Usable = 0,     // the two numbers behind DecoyText (the ring is drawn from them, not from the words)
    int Total = 0);

// Counts by state name (scene 01: 見張れている x・一部欠け y・見張れていない z). Other = 不明・許し中・片付け中 and the like.
public readonly record struct StateCounts(int Watching, int Partial, int NotWatching, int Other);

// What the status window shows, decided away from the window (nothing here touches WPF), so it can be tested.
// Words: design doc "状態と画面" (place table / whole-state table) and D3 scenes 01, 14.
public sealed record StatusViewModel(
    ServiceCondition Condition,
    bool Connected,
    string Headline,
    string LastCheckedLine,
    string? Note,
    StateCounts Counts,
    IReadOnlyList<PlaceRow> Rows,
    IReadOnlyList<PlaceRow> Gaps,
    string ServiceLine,
    string? ElevationNotice = null,
    bool PasswordNeeded = false,
    string? Guide = null,
    bool AddPlaceProminent = false)
{
    public static string PasswordButton => Words.T("パスワードを変更");
    public static string PasswordGuide => Words.T("はじめに、パスワードを決めてください");
    public static string NoPlaceHeadline => Words.T("まだ見張っていません");
    public static string PlaceGuide => Words.T("守るフォルダを足してください");
    /// <summary>Said on the screens that add a place, before it is added.</summary>
    public static string RenameNote => Words.T("見張り中のフォルダと、その上のフォルダは、名前を変えたり移したりできません。\n変えるときは、先に見張りを外してください。");

    public static StatusViewModel FromResult(StatusReadResult? r, TimeZoneInfo tz, ElevationReading? elevation = null) =>
        FromResponse(r is { IsOk: true } ? r.Response : null, tz, elevation);

    // null = the screen cannot reach the service (S7 止まっている).
    // The elevation notice (B57) is read by the screen itself, so it is the same whether the service answers or not.
    public static StatusViewModel FromResponse(StatusResponse? s, TimeZoneInfo tz, ElevationReading? elevation = null) =>
        FromService(s, tz) with
        {
            ElevationNotice = ElevationWording.Headline(elevation?.Verdict),
        };

    private static StatusViewModel FromService(StatusResponse? s, TimeZoneInfo tz)
    {
        if (s == null)
        {
            return new StatusViewModel(
                ServiceCondition.Disconnected, false,
                TrayWording.ForLostConnection,
                Words.T("最後に確かめた時刻: 確かめられていません"),
                Words.T("見張りのサービスに繋がりません"),
                default, [], [], "");
        }

        var rows = s.Places.Select(p => ToRow(p, tz)).ToList();
        var gaps = rows.Where(r => IsGap(r.State)).ToList();
        var counts = new StateCounts(
            rows.Count(r => r.State == PlaceState.P2Watching),
            rows.Count(r => r.State == PlaceState.P3PartialGap),
            rows.Count(r => r.State == PlaceState.P4CannotPlace),
            rows.Count(r => r.State is not (PlaceState.P2Watching or PlaceState.P3PartialGap or PlaceState.P4CannotPlace)));

        var checkedAt = s.Places.Where(p => p.LastChecked != null).Select(p => p.LastChecked!.Value).DefaultIfEmpty().Max();
        var anyChecked = s.Places.Any(p => p.LastChecked != null);
        var last = anyChecked ? Words.T("最後に確かめた時刻: {0}", Hm(checkedAt, tz)) : Words.T("最後に確かめた時刻: まだ確かめていません");

        string? note = s.Places.Count == 0 ? Words.T("守る場所がまだありません") : null;
        // The first steps of a new user, in this order: the password, then a place. An older service does not say whether the password is set (null): nothing is said about it then.
        bool passwordNeeded = s.PasswordSet == false;
        bool noPlace = s.Places.Count == 0;
        string? guide = passwordNeeded ? PasswordGuide : noPlace ? PlaceGuide : null;
        return new StatusViewModel(
            s.Condition, true,
            noPlace && s.Condition is ServiceCondition.Partial or ServiceCondition.Watching ? NoPlaceHeadline : TrayWording.For(s.Condition), last, note, counts, rows, gaps,
            Words.T("サービスの版 {0}（{1} の答え）", s.ServiceVersion, TimeZoneInfo.ConvertTime(s.AnsweredAt, tz).ToString("HH:mm:ss")),
            PasswordNeeded: passwordNeeded, Guide: guide, AddPlaceProminent: noPlace && !passwordNeeded);
    }

    public static string StateName(PlaceState st) => st switch
    {
        PlaceState.P2Watching => Words.T("見張れている"),
        PlaceState.P3PartialGap => Words.T("一部欠け"),
        PlaceState.P4CannotPlace => Words.T("見張れていない"),
        PlaceState.P5Allowing => Words.T("許し中"),
        PlaceState.P6RangCleaning => Words.T("片付け中"),
        _ => Words.T("不明"), // P0, P1 (not yet inspected), P7
    };

    // ---- drive roots: the screens' own words. Text only, the disk is never asked. ----

    /// <summary>True for the root of a drive letter written with its separator ("Q:\"). "Q:" alone is not one: it means the current folder of that drive.</summary>
    public static bool IsDriveRoot(string path) => path.Length == 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    /// <summary>The root of the drive Windows is on.</summary>
    public static string SystemDriveRoot() => System.IO.Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : "C:\\";

    /// <summary>What a place is called on the screens: the folder's name, or "Q ドライブの直下" for a drive root.</summary>
    public static string PlaceName(string path)
    {
        if (IsDriveRoot(path)) return Words.T("{0} ドライブの直下", char.ToUpperInvariant(path[0]));
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        return name.Length == 0 ? path : name;
    }

    /// <summary>The one line said where a drive root is offered: what it catches and what it does not.</summary>
    public static string DriveRootReason(string root) =>
        Words.T("{0} ドライブを丸ごと消そうとする動きに、先頭に置いた囮で気づきます。中のフォルダだけを狙った削除には気づきません", char.ToUpperInvariant(root[0]));

    // Places that are not fully watched and not on purpose (allowing / cleaning are not gaps).
    private static bool IsGap(PlaceState st) =>
        st is PlaceState.P3PartialGap or PlaceState.P4CannotPlace or PlaceState.P7Unknown or PlaceState.P1Inspecting or PlaceState.P0NotListed;

    private static PlaceRow ToRow(PlaceStatus p, TimeZoneInfo tz)
    {
        var name = PlaceName(p.Path);

        // Provisional: the service does not say why a place has a gap yet, so only what its numbers show is said.
        string? reason = p.State switch
        {
            PlaceState.P3PartialGap when p.TotalDecoys > 0 && p.UsableDecoys < p.TotalDecoys =>
                Words.T("使える囮が {0}／{1} です", p.UsableDecoys, p.TotalDecoys),
            PlaceState.P3PartialGap => Words.T("通知か ETW（誰が消したかの記録）のどちらかが使えていません"),
            PlaceState.P4CannotPlace => Words.T("囮を置けていません"),
            PlaceState.P7Unknown or PlaceState.P1Inspecting or PlaceState.P0NotListed =>
                Words.T("点検が終わっていないか、ドライブが見えません"),
            _ => null,
        };

        var decoys = p.TotalDecoys > 0 ? Words.T("{0}／{1}", p.UsableDecoys, p.TotalDecoys) : Words.T("未確認");
        var checkedText = p.LastChecked is { } t ? Hm(t, tz) : Words.T("未確認");
        return new PlaceRow(name, p.Path, p.State, StateName(p.State), decoys, checkedText, reason, p.UsableDecoys, p.TotalDecoys);
    }

    private static string Hm(DateTimeOffset t, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(t, tz).ToString("HH:mm");
}
