using System.Globalization;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

// 1.4: what the history screen says, decided away from the window (plan r3 section 6).
// Only what is in the records and the time the service judged it was watching. Never "0 件", "安全" or a judgement made from the two.

/// <summary>What the last reading came to. Unavailable: not ok, timed out, cut, or in another form.</summary>
public enum HistoryOutcomeKind { Reading, Ok, NotConnected, OldService, UnknownVersion, Unavailable }

/// <summary>What the screen holds: how the last reading went, and the last answer that could be read (kept while a later one fails).</summary>
public sealed record HistoryScreenState(HistoryOutcomeKind Outcome, HistoryResponse? Data = null)
{
    public static readonly HistoryScreenState Start = new(HistoryOutcomeKind.Reading);

    public HistoryScreenState Reading() => this with { Outcome = HistoryOutcomeKind.Reading };

    public HistoryScreenState After(HistoryReadResult result)
    {
        var kind = result.Kind switch
        {
            HistoryReadKind.Ok => Readable(result.Response) ? HistoryOutcomeKind.Ok : HistoryOutcomeKind.Unavailable,
            HistoryReadKind.NotConnected => HistoryOutcomeKind.NotConnected,
            HistoryReadKind.OldService => HistoryOutcomeKind.OldService,
            HistoryReadKind.UnknownVersion => HistoryOutcomeKind.UnknownVersion,
            _ => HistoryOutcomeKind.Unavailable,
        };
        // an older service has no history: what was read from another one is not kept
        return new(kind, kind == HistoryOutcomeKind.Ok ? result.Response : kind == HistoryOutcomeKind.OldService ? null : Data);
    }

    private static bool Readable(HistoryResponse? r) =>
        r is { Ok: true, Items: not null, NotShown: >= 0, Unreadable: >= 0, Unwritten: >= 0 } && r.Format == HistoryResponse.CurrentFormat && r.AnsweredAt != default
        && r.Items.All(i => i is { Places: not null, Verdicts: not null, Outcomes: not null } && i.Verdicts.All(v => v is not null));
}

/// <summary>One day. Count: the new records (0 = no bar). Main: under or instead of the bar. Extra: said beside it. Watched null = the watched time cannot be used (no band).</summary>
public sealed record HistoryDay(string Date, int Count, string Main, IReadOnlyList<string> Extra, string? Watched, double WatchedShare);

public sealed record HistoryRow(string When, string? Resumed, string Place, string Verdict, string End);

public sealed record HistoryViewModel(
    string? Status,
    string? LastDetection,
    IReadOnlyList<HistoryDay> Days,
    string? Range,
    string? WatchedProblem,
    IReadOnlyList<HistoryRow> Rows,
    string? Empty,
    string? NotShownLine,
    string? UnreadableLine,
    string? GapLine,
    string? ReadAt,
    string? UnwrittenLine = null,
    string? UnreachableLine = null)
{
    public const string ReadingLine = "読み込んでいます";
    public const string NotConnectedLine = "見張りのサービスに繋がりません";
    public const string OldServiceLine = "この版のサービスには履歴がありません";
    public const string UnavailableLine = "いまは読めません";
    public const string NoRecords = "検知の記録はありません";
    public const string NothingToShow = "出せる記録がありません";
    public const string CarriedDay = "前の検知の続き";
    public const string Unreachable = "いま見張りのサービスに繋がりません";
    public const string BeforeUnreachable = "（繋がらなくなる前の知らせです）";
    public const string Explanation = "ここに出るのは、版 1.4 以降で見つけた検知だけです。下の帯は、CC Canary が守る場所を全部見張れていると判断していた時間です。PC が切れていた時間・見張れていない場所があった時間は入りません。「続き」は、サービスが再起動した後も片付けが続いていた検知です。「前の検知の続き」は、前の日からの検知がまだ続いていた日です（件数には数えません）";

    public const int DaysShown = 14, DaysKept = 35, RowsShown = 50;
    /// <summary>How many days back the last of the 14 days shown is, per page (the newest first). The last page overlaps: 35 days are kept.</summary>
    public static readonly IReadOnlyList<int> DayPages = [0, DaysShown, DaysKept - DaysShown];
    private static readonly TimeSpan Slot = TimeSpan.FromMinutes(15);

    /// <summary>The answer is there to be drawn (chart and list).</summary>
    public bool HasData => Days.Count > 0;

    /// <param name="places">Of the last status answer that came.</param>
    /// <param name="unreachable">No status answer comes now: the places are the ones from before.</param>
    public static HistoryViewModel From(HistoryScreenState state, IReadOnlyList<PlaceStatus>? places, TimeZoneInfo tz, int dayPage = 0, bool unreachable = false)
    {
        var data = state.Data;
        DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, tz);
        string Hm(DateTimeOffset t) => Local(t).ToString("HH:mm", CultureInfo.InvariantCulture);
        string? status = state.Outcome switch
        {
            HistoryOutcomeKind.Reading => data is null ? ReadingLine : null,
            HistoryOutcomeKind.NotConnected => data is null ? NotConnectedLine : NotConnectedLine + "（" + Hm(data.AnsweredAt) + " に読んだ内容です）",
            HistoryOutcomeKind.OldService => OldServiceLine,
            HistoryOutcomeKind.UnknownVersion => UnavailableLine,
            HistoryOutcomeKind.Unavailable => data is null ? UnavailableLine : UnavailableLine + "（" + Hm(data.AnsweredAt) + " に読んだ内容です）",
            _ => null,
        };
        // (when the reading itself could not connect, its own line says it already)
        string? lost = unreachable && state.Outcome != HistoryOutcomeKind.NotConnected ? Unreachable : null;
        if (data is null) return new(status, null, [], null, null, [], null, null, null, null, null, null, lost);

        // "Today" and "this year" are those of the answer: a screen left open says nothing about days it did not read.
        var now = Local(data.AnsweredAt);
        var items = data.Items.OrderByDescending(i => i.At).ToList();
        DateTimeOffset? last = items.Select(LastRang).Max();
        var days = DaysOf(data, items, tz, Math.Clamp(dayPage, 0, DayPages.Count - 1));
        var rows = items.Select(i => Row(i, tz, now.Year)).ToList();
        string? notShown = data.NotShown > 0 ? "ほかに " + data.NotShown + " 件あります（ここには出していません）" : null;
        string? unreadable = data.Unreadable > 0 ? "読めなかった記録 " + data.Unreadable + " 件" : null;
        string? unwritten = data.Unwritten > 0 ? "記録に書けていない検知が " + data.Unwritten + " 件あります。ディスクの空きを確かめてください" : null;
        string? empty = rows.Count > 0 ? null : notShown is null && unreadable is null && unwritten is null ? NoRecords : NothingToShow;
        string? gap = Gap(places);
        if (unreachable && gap != null) gap += BeforeUnreachable;
        return new(
            status,
            last is { } rang ? (data.Unreadable > 0 || data.Unwritten > 0 ? "読めた中で最後に鳴った時刻 " : "最後に鳴った時刻 ") + When(Local(rang), now.Year) : null,
            days,
            days[0].Date + " から " + days[^1].Date,
            WatchedUsable(data) ? null : "見張りの時間は読めませんでした",
            rows, empty, notShown, unreadable,
            gap,
            Hm(data.AnsweredAt) + " に読みました",
            unwritten, lost);
    }

    /// <summary>
    /// The last time it rang. A record without it (older) says its start; one that went on after a restart and has not rung since says nothing (its start is the restart, not a detection).
    /// </summary>
    private static DateTimeOffset? LastRang(HistoryItem i) =>
        i.Resumed ? i.LastRungAt : i.LastRungAt is { } rang && rang > i.At ? rang : i.At;

    /// <summary>
    /// For each record (the newest first), the days after its own that belong to it: up to the day it last rang; while the clean-up is not done, up to today.
    /// A record with no end that a newer one followed is over, unless the newer one is the same detection going on after a restart: then it lasts up to that restart.
    /// </summary>
    private static List<(DateTime After, DateTime Until)> CarriedOf(List<HistoryItem> items, TimeZoneInfo tz, DateTime today)
    {
        DateTime Day(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, tz).Date;
        return items.Select((i, n) =>
        {
            var until = Day(LastRang(i) ?? i.At);
            if (i.EndedAt is null)
            {
                if (n == 0) until = today;
                else if (items[n - 1].Resumed && Day(items[n - 1].At) > until) until = Day(items[n - 1].At);
            }
            return (Day(i.At), until);
        }).ToList();
    }

    private static bool WatchedUsable(HistoryResponse data) => data.WatchedMinutes is { } m && (m.Length == 0 || data.WatchedFrom is not null);

    private static List<HistoryDay> DaysOf(HistoryResponse data, List<HistoryItem> items, TimeZoneInfo tz, int page)
    {
        var today = TimeZoneInfo.ConvertTime(data.AnsweredAt, tz).Date;
        DateTime? oldestShown = items.Count == 0 ? null : TimeZoneInfo.ConvertTime(items[^1].At, tz).Date;
        var carried = CarriedOf(items, tz, today);
        var made = new List<HistoryDay>(DaysShown);
        for (int back = DayPages[page] + DaysShown - 1; back >= DayPages[page]; back--)
        {
            var day = today.AddDays(-back);
            DateTimeOffset from = StartOf(day, tz), to = StartOf(day.AddDays(1), tz);
            int fresh = items.Count(i => !i.Resumed && i.At >= from && i.At < to);
            int resumed = items.Count(i => i.Resumed && i.At >= from && i.At < to);
            // the records left out are older than the ones shown: they may belong to the oldest day shown and to any before it
            bool more = data.NotShown > 0 && (oldestShown is null || day <= oldestShown);
            var extra = new List<string>();
            string main;
            if (fresh > 0)
            {
                main = fresh + "件";
                if (resumed > 0) extra.Add("＋続き");
                if (more) extra.Add("ほかにもあります");
            }
            else if (resumed > 0)
            {
                main = "続き";
                if (more) extra.Add("ほかにもあります");
            }
            else if (carried.Any(c => day > c.After && day <= c.Until)) main = CarriedDay;   // not counted: no bar
            else main = more ? "出していません" : "記録なし";

            string? watched = null;
            double share = 0;
            if (WatchedUsable(data))
            {
                int minutes = Minutes(data.WatchedFrom, data.WatchedMinutes!, from, to);
                var end = to < data.AnsweredAt ? to : data.AnsweredAt;   // today: up to now
                double length = (end - from).TotalMinutes;
                share = minutes == 0 ? 0 : length <= 0 ? 1 : Math.Min(1, minutes / length);
                // whole hours, cut off (the service's minutes are rounded up for each 15 minute slot)
                watched = minutes == 0 ? "見張りの記録なし" : minutes < 60 ? "1時間未満" : minutes / 60 + "時間";
            }
            made.Add(new HistoryDay(day.ToString("MM/dd", CultureInfo.InvariantCulture), fresh, main, extra, watched, share));
        }
        return made;
    }

    /// <summary>The moment the day begins there (the first one that exists, where the clock jumps over midnight).</summary>
    private static DateTimeOffset StartOf(DateTime day, TimeZoneInfo tz)
    {
        var t = DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
        while (tz.IsInvalidTime(t)) t = t.AddMinutes(15);
        var offset = tz.IsAmbiguousTime(t) ? tz.GetAmbiguousTimeOffsets(t).Max() : tz.GetUtcOffset(t);
        return new DateTimeOffset(t, offset).ToUniversalTime();
    }

    private static int Minutes(DateTimeOffset? first, byte[] slots, DateTimeOffset from, DateTimeOffset to)
    {
        if (first is not { } start) return 0;
        int sum = 0;
        for (int k = 0; k < slots.Length; k++)
        {
            var at = start + k * Slot;
            if (at >= from && at < to) sum += Math.Min((int)slots[k], 15);
        }
        return sum;
    }

    private static string When(DateTimeOffset local, int thisYear) =>
        local.ToString(local.Year == thisYear ? "MM/dd HH:mm" : "yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    private static HistoryRow Row(HistoryItem i, TimeZoneInfo tz, int thisYear)
    {
        var at = TimeZoneInfo.ConvertTime(i.At, tz);
        // the time of the same day is said without the date
        string Later(DateTimeOffset t)
        {
            var local = TimeZoneInfo.ConvertTime(t, tz);
            return local.Date == at.Date ? local.ToString("HH:mm", CultureInfo.InvariantCulture) : When(local, thisYear);
        }

        string place = i.Places.Count == 0 ? "場所の記録なし"
            : SafeText.Clean(i.Places[0]) + (i.PlacesTotal > 1 ? " ほか " + (i.PlacesTotal - 1) + " か所" : "");

        var verdicts = i.Verdicts.Select(v =>
        {
            string kind = v.Kind switch { "AI" => "AI エージェント", "Script" => "スクリプト", _ => "不明" };
            if (string.IsNullOrEmpty(v.Name)) return kind;
            // 1.4.1: a name with no kind = the one opponent is known, what it is (AI or a script) is not
            return (kind == "不明" ? "AI か台本か不明" : kind) + "（" + SafeText.Clean(v.Name) + "）";
        }).ToList();
        if (i.VerdictsTotal > verdicts.Count && verdicts.Count > 0) verdicts.Add("ほか " + (i.VerdictsTotal - verdicts.Count));
        string verdict = verdicts.Count == 0 ? "不明" : string.Join("・", verdicts);

        var o = i.Outcomes;
        var parts = new (int N, string Name, string After)[]
        {
            (o.Terminated, "終了", ""), (o.Unfrozen, "フリーズ解除", ""), (o.Gone, "もう居ない", ""), (o.LeftRunning, "フリーズしないまま承知", ""),
            (o.FrozenYet, "まだ", "（フリーズ中）"), (o.NotFrozenYet, "まだ", "（フリーズしていない）"), (o.NoBreakdown, "内訳なし", ""),
        }.Where(p => p.N > 0).Select(p => p.Name + " " + p.N + p.After).ToList();
        string how = parts.Count == 0 ? "フリーズの対象にした相手の記録なし" : string.Join("・", parts);

        string end = i.EndedAt is { } ended
            ? parts.Count == 0 ? how : how + "（" + Later(ended) + " に終わり）"
            : "終わりの記録なし。" + Later(i.SavedAt) + " の時点：" + how + (i.AwaitingAck ? "・承知待ち" : "");
        return new HistoryRow(When(at, thisYear), i.Resumed ? "再起動の後の続き" : null, place, verdict, end);
    }

    /// <summary>Said while some place is not watched now (from the status answer): that time is not counted.</summary>
    private static string? Gap(IReadOnlyList<PlaceStatus>? places)
    {
        var gaps = places?.Where(p => p.State is PlaceState.P3PartialGap or PlaceState.P4CannotPlace or PlaceState.P7Unknown).ToList();
        if (gaps is not { Count: > 0 }) return null;
        string names = string.Join("、", gaps.Take(3).Select(p => SafeText.Clean(p.Path))) + (gaps.Count > 3 ? " ほか " + (gaps.Count - 3) + " か所" : "");
        return "見張れていない場所があるため、今は見張りの時間に入っていません：" + names + "。数えるのは、全部の場所を見張れている間だけです。もう使わない場所は、一覧から外してください";
    }
}
