using System.Text.RegularExpressions;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// 1.4 B: T7 (the day boxes), T8 (the outcomes of a reading and the words of a row), T9 (days and time zones), T10 (SafeText).
// The words of the plan are written here as they are, not taken from the view model.
public class HistoryViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    private static DateTimeOffset Utc(int month, int day, int hour = 0, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    private static HistoryOutcomes Outcomes(int ended = 0, int unfrozen = 0, int gone = 0, int left = 0, int frozen = 0, int notFrozen = 0, int other = 0) =>
        new(ended, unfrozen, gone, left, frozen, notFrozen, other);

    private static HistoryItem Item(DateTimeOffset at, bool resumed = false, DateTimeOffset? endedAt = null, string[]? places = null,
        HistoryVerdictInfo[]? verdicts = null, HistoryOutcomes? outcomes = null, bool awaiting = false, int? placesTotal = null, int? verdictsTotal = null, DateTimeOffset? savedAt = null)
    {
        places ??= ["E:\\Work"];
        verdicts ??= [new("Unknown", null)];
        return new(at, resumed, savedAt ?? at.AddMinutes(3), endedAt, places, placesTotal ?? places.Length, verdicts, verdictsTotal ?? verdicts.Length, outcomes ?? Outcomes(), awaiting);
    }

    private static HistoryResponse Answer(HistoryItem[]? items = null, int notShown = 0, int unreadable = 0, DateTimeOffset? from = null, byte[]? minutes = null, DateTimeOffset? now = null, bool noWatched = false) =>
        new(1, true, items ?? [], notShown, unreadable, from, noWatched ? null : minutes ?? [], now ?? Now);

    private static HistoryViewModel Vm(HistoryResponse data, TimeZoneInfo? tz = null, int page = 0, IReadOnlyList<PlaceStatus>? places = null) =>
        HistoryViewModel.From(new HistoryScreenState(HistoryOutcomeKind.Ok, data), places, tz ?? TimeZoneInfo.Utc, page);

    private static IEnumerable<string> AllWords(HistoryViewModel vm) =>
        new[] { vm.Status, vm.LastDetection, vm.Range, vm.WatchedProblem, vm.Empty, vm.NotShownLine, vm.UnreadableLine, vm.GapLine, vm.ReadAt, vm.UnwrittenLine, vm.UnreachableLine }
            .Concat(vm.Days.SelectMany(d => new[] { d.Date, d.Main, d.Watched }.Concat(d.Extra)))
            .Concat(vm.Rows.SelectMany(r => new[] { r.When, r.Resumed, r.Place, r.Verdict, r.End }))
            .Where(s => s != null).Select(s => s!);

    // "10 件" is a count; "0 件" is what must never be said.
    private static readonly Regex Forbidden = new("(?<![0-9])0 ?件|安全");

    private static void NoZeroNoSafe(HistoryViewModel vm) => Assert.DoesNotContain(AllWords(vm), s => Forbidden.IsMatch(s));

    // ---- T7 ----

    public static IEnumerable<object[]> DayBoxes() =>
        from record in new[] { "new", "resumed", "none" }
        from watched in new[] { "all", "part", "under", "none", "unreadable" }
        from more in new[] { false, true }
        select new object[] { record, watched, more };

    [Theory]
    [MemberData(nameof(DayBoxes))]
    public void T7_each_combination_of_a_day_says_exactly_this(string record, string watched, bool more)
    {
        var day = Utc(12, 25);
        var items = new List<HistoryItem>();
        if (record == "new") items.Add(Item(day.AddHours(10)));
        if (record == "resumed") items.Add(Item(day.AddHours(11), resumed: true));
        if (record == "none") items.Add(Item(Utc(12, 26, 1)));   // a newer one elsewhere: the day itself has nothing
        int slots = watched switch { "all" => 96, "part" => 36, "under" => 2, _ => 0 };
        var minutes = Enumerable.Repeat((byte)15, slots).ToArray();
        var vm = Vm(Answer([.. items], notShown: more ? 10 : 0, from: slots > 0 ? day : null, minutes: minutes, noWatched: watched == "unreadable"));

        var box = Assert.Single(vm.Days, d => d.Date == "12/25");
        Assert.Equal(record == "new" ? 1 : 0, box.Count);
        Assert.Equal(record switch { "new" => "1件", "resumed" => "続き", _ => more ? "出していません" : "記録なし" }, box.Main);
        Assert.Equal(more && record != "none" ? ["ほかにもあります"] : Array.Empty<string>(), box.Extra);
        Assert.Equal(watched switch { "all" => "24時間", "part" => "9時間", "under" => "1時間未満", "none" => "見張りの記録なし", _ => null }, box.Watched);
        Assert.Equal(watched switch { "all" => 1.0, "part" => 9.0 / 24, "under" => 0.5 / 24, _ => 0.0 }, box.WatchedShare, 6);
        Assert.Equal(watched == "unreadable" ? "見張りの時間は読めませんでした" : null, vm.WatchedProblem);
        Assert.Equal(more ? "ほかに 10 件あります（ここには出していません）" : null, vm.NotShownLine);
        Assert.Equal(14, vm.Days.Count);
        NoZeroNoSafe(vm);
    }

    [Fact]
    public void T7_new_and_resumed_on_one_day_and_what_is_left_out_marks_the_older_days_only()
    {
        // all three ended that day (an open one would carry on to today)
        var vm = Vm(Answer([Item(Utc(12, 24, 9), endedAt: Utc(12, 24, 9, 30)), Item(Utc(12, 24, 10), endedAt: Utc(12, 24, 10, 30)), Item(Utc(12, 24, 11), resumed: true, endedAt: Utc(12, 24, 12))], notShown: 3));
        var box = vm.Days.Single(d => d.Date == "12/24");
        Assert.Equal("2件", box.Main);
        Assert.Equal(["＋続き", "ほかにもあります"], box.Extra);
        Assert.Equal("出していません", vm.Days.Single(d => d.Date == "12/23").Main);
        Assert.Equal("記録なし", vm.Days.Single(d => d.Date == "12/25").Main);
        Assert.Equal("記録なし", vm.Days.Single(d => d.Date == "12/26").Main);
        NoZeroNoSafe(vm);
    }

    [Fact]
    public void T7_with_nothing_shown_but_some_left_out_every_day_says_so_and_unreadable_marks_no_day()
    {
        var vm = Vm(Answer(notShown: 4));
        Assert.All(vm.Days, d => Assert.Equal("出していません", d.Main));
        var other = Vm(Answer(unreadable: 2));
        Assert.All(other.Days, d => { Assert.Equal("記録なし", d.Main); Assert.Empty(d.Extra); });
        Assert.Equal("読めなかった記録 2 件", other.UnreadableLine);
        NoZeroNoSafe(vm);
        NoZeroNoSafe(other);
    }

    [Fact]
    public void T7_fourteen_days_to_a_page_and_thirty_five_in_all()
    {
        var data = Answer();
        Assert.Equal(("12/13", "12/26"), (Vm(data).Days[0].Date, Vm(data).Days[^1].Date));
        Assert.Equal(("11/29", "12/12"), (Vm(data, page: 1).Days[0].Date, Vm(data, page: 1).Days[^1].Date));
        Assert.Equal(("11/22", "12/05"), (Vm(data, page: 2).Days[0].Date, Vm(data, page: 2).Days[^1].Date));
        Assert.Equal("12/13 から 12/26", Vm(data).Range);
    }

    [Fact]
    public void T7_today_is_measured_up_to_the_time_of_the_answer()
    {
        var box = Vm(Answer(from: Utc(12, 26), minutes: Enumerable.Repeat((byte)15, 24).ToArray())).Days[^1];
        Assert.Equal("6時間", box.Watched);
        Assert.Equal(0.5, box.WatchedShare, 6);
    }

    // ---- T8: how a reading went ----

    private static readonly HistoryResponse Good = new(1, true, [Item(Utc(12, 25, 10))], 0, 0, null, [], Utc(12, 26, 8, 5));

    public static IEnumerable<object?[]> Outcome()
    {
        object?[] Row(HistoryReadKind kind, HistoryResponse? answer, string? without, string? with, bool keeps) => [kind, answer, without, with, keeps];
        yield return Row(HistoryReadKind.NotConnected, null, "見張りのサービスに繋がりません", "見張りのサービスに繋がりません（08:05 に読んだ内容です）", true);
        yield return Row(HistoryReadKind.OldService, null, "この版のサービスには履歴がありません", "この版のサービスには履歴がありません", false);
        yield return Row(HistoryReadKind.UnknownVersion, null, "いまは読めません", "いまは読めません", true);
        yield return Row(HistoryReadKind.Timeout, null, "いまは読めません", "いまは読めません（08:05 に読んだ内容です）", true);
        yield return Row(HistoryReadKind.BadReply, null, "いまは読めません", "いまは読めません（08:05 に読んだ内容です）", true);
        yield return Row(HistoryReadKind.Ok, HistoryResponse.Failed(Now), "いまは読めません", "いまは読めません（08:05 に読んだ内容です）", true);
        yield return Row(HistoryReadKind.Ok, Good with { Format = 2 }, "いまは読めません", "いまは読めません（08:05 に読んだ内容です）", true);
        yield return Row(HistoryReadKind.Ok, Good with { Items = [Item(Utc(12, 25)) with { Places = null! }] }, "いまは読めません", "いまは読めません（08:05 に読んだ内容です）", true);
    }

    [Theory]
    [MemberData(nameof(Outcome))]
    public void T8_each_outcome_with_and_without_something_read_before(HistoryReadKind kind, HistoryResponse? answer, string? without, string? with, bool keeps)
    {
        var result = new HistoryReadResult(kind, answer, "");
        var first = HistoryViewModel.From(HistoryScreenState.Start.After(result), null, TimeZoneInfo.Utc);
        Assert.Equal(without, first.Status);
        Assert.False(first.HasData);
        Assert.Empty(first.Rows);
        Assert.Null(first.ReadAt);

        var read = HistoryScreenState.Start.After(new(HistoryReadKind.Ok, Good, ""));
        var later = HistoryViewModel.From(read.Reading().After(result), null, TimeZoneInfo.Utc);
        Assert.Equal(with, later.Status);
        Assert.Equal(keeps, later.HasData);
        Assert.Equal(keeps ? 1 : 0, later.Rows.Count);
        Assert.Equal(keeps ? "08:05 に読みました" : null, later.ReadAt);
        NoZeroNoSafe(first);
        NoZeroNoSafe(later);
    }

    [Fact]
    public void T8_while_reading_and_after_a_good_read()
    {
        var reading = HistoryViewModel.From(HistoryScreenState.Start, null, TimeZoneInfo.Utc);
        Assert.Equal("読み込んでいます", reading.Status);
        Assert.False(reading.HasData);

        var read = HistoryScreenState.Start.After(new(HistoryReadKind.Ok, Good, ""));
        Assert.Null(HistoryViewModel.From(read, null, TimeZoneInfo.Utc).Status);
        var again = HistoryViewModel.From(read.Reading(), null, TimeZoneInfo.Utc);
        Assert.Null(again.Status);
        Assert.Single(again.Rows);
        Assert.Equal("08:05 に読みました", again.ReadAt);
    }

    [Theory]
    [InlineData(0, 0, "検知の記録はありません", null, null)]
    [InlineData(3, 0, "出せる記録がありません", "ほかに 3 件あります（ここには出していません）", null)]
    [InlineData(0, 2, "出せる記録がありません", null, "読めなかった記録 2 件")]
    public void T8_no_items(int notShown, int unreadable, string empty, string? notShownLine, string? unreadableLine)
    {
        var vm = Vm(Answer(notShown: notShown, unreadable: unreadable));
        Assert.Equal((empty, notShownLine, unreadableLine), (vm.Empty, vm.NotShownLine, vm.UnreadableLine));
        Assert.Null(vm.LastDetection);
        NoZeroNoSafe(vm);
    }

    // ---- T8: the words of a row ----

    [Fact]
    public void T8_when_where_and_the_last_detection()
    {
        var vm = Vm(Answer(
        [
            Item(Utc(12, 26, 9), resumed: true, places: ["E:\\Work", "F:\\x"], placesTotal: 4),
            Item(Utc(12, 25, 14, 32), places: []),
            Item(new(2025, 1, 26, 14, 32, 0, TimeSpan.Zero)),
        ]));
        Assert.Equal(("12/26 09:00", "再起動の後の続き", "E:\\Work ほか 3 か所"), (vm.Rows[0].When, vm.Rows[0].Resumed, vm.Rows[0].Place));
        Assert.Equal(("12/25 14:32", (string?)null, "場所の記録なし"), (vm.Rows[1].When, vm.Rows[1].Resumed, vm.Rows[1].Place));
        Assert.Equal("2025/01/26 14:32", vm.Rows[2].When);
        Assert.Equal("最後に鳴った時刻 12/25 14:32", vm.LastDetection);   // a resumed one is not a new detection
        Assert.Null(Vm(Answer([Item(Utc(12, 26), resumed: true)])).LastDetection);
        // a record that could not be read may be a later one
        Assert.Equal("読めた中で最後に鳴った時刻 12/25 14:32", Vm(Answer([Item(Utc(12, 25, 14, 32))], unreadable: 1)).LastDetection);
    }

    [Fact]
    public void T8_verdicts()
    {
        string Said(HistoryVerdictInfo[] v, int? total = null) => Vm(Answer([Item(Utc(12, 25), verdicts: v, verdictsTotal: total)])).Rows[0].Verdict;
        Assert.Equal("AI エージェント（claude.exe）", Said([new("AI", "claude.exe")]));
        Assert.Equal("スクリプト（python.exe）", Said([new("Script", "python.exe")]));
        Assert.Equal("不明", Said([new("Unknown", null)]));
        Assert.Equal("AI か台本か不明（powershell.exe）", Said([new("Unknown", "powershell.exe")]));
        Assert.Equal("不明", Said([new("SomethingNew", null)]));
        Assert.Equal("不明", Said([]));
        Assert.Equal("AI エージェント・スクリプト（a.exe）・ほか 2", Said([new("AI", null), new("Script", "a.exe")], total: 4));
    }

    [Fact]
    public void T8_how_it_ended_each_of_the_seven_counts()
    {
        var at = Utc(12, 25, 14, 30);
        string End(HistoryOutcomes o, DateTimeOffset? ended = null, bool awaiting = false) =>
            Vm(Answer([Item(at, outcomes: o, endedAt: ended, awaiting: awaiting, savedAt: at.AddMinutes(5))])).Rows[0].End;
        var later = at.AddMinutes(10);
        Assert.Equal("終了 2・フリーズ解除 1（14:40 に終わり）", End(Outcomes(ended: 2, unfrozen: 1), later));
        Assert.Equal("もう居ない 1（14:40 に終わり）", End(Outcomes(gone: 1), later));
        Assert.Equal("フリーズしないまま承知 1（14:40 に終わり）", End(Outcomes(left: 1), later));
        Assert.Equal("まだ 1（フリーズ中）（14:40 に終わり）", End(Outcomes(frozen: 1), later));
        Assert.Equal("まだ 2（フリーズしていない）（14:40 に終わり）", End(Outcomes(notFrozen: 2), later));
        Assert.Equal("内訳なし 3（14:40 に終わり）", End(Outcomes(other: 3), later));
        Assert.Equal("終了 1（12/26 01:00 に終わり）", End(Outcomes(ended: 1), Utc(12, 26, 1)));
        Assert.Equal("フリーズの対象にした相手の記録なし", End(Outcomes(), later));
        Assert.Equal("終わりの記録なし。14:35 の時点：終了 1・まだ 1（フリーズ中）", End(Outcomes(ended: 1, frozen: 1)));
        Assert.Equal("終わりの記録なし。14:35 の時点：まだ 1（フリーズ中）・承知待ち", End(Outcomes(frozen: 1), awaiting: true));
        Assert.Equal("終わりの記録なし。14:35 の時点：フリーズの対象にした相手の記録なし", End(Outcomes()));
    }

    [Fact]
    public void T8_the_places_not_watched_now_are_said()
    {
        PlaceStatus P(string path, PlaceState s) => new(path, s);
        Assert.Null(Vm(Answer(), places: [P("C:\\a", PlaceState.P2Watching), P("C:\\b", PlaceState.P6RangCleaning)]).GapLine);
        Assert.Equal("見張れていない場所があるため、今は見張りの時間に入っていません：E:\\a、E:\\b、E:\\c。数えるのは、全部の場所を見張れている間だけです。もう使わない場所は、一覧から外してください",
            Vm(Answer(), places: [P("E:\\a", PlaceState.P3PartialGap), P("E:\\b", PlaceState.P4CannotPlace), P("E:\\c", PlaceState.P7Unknown)]).GapLine);
    }

    // ---- C1: records that could not be written ----

    [Fact]
    public void C1_what_could_not_be_written_is_said_and_the_list_does_not_say_there_is_none()
    {
        var vm = Vm(Answer() with { Unwritten = 2 });
        Assert.Equal("記録に書けていない検知が 2 件あります。ディスクの空きを確かめてください", vm.UnwrittenLine);
        Assert.Equal("出せる記録がありません", vm.Empty);
        NoZeroNoSafe(vm);
        // with records shown: the newest one may be among those not written
        var some = Vm(Answer([Item(Utc(12, 25, 14, 32))]) with { Unwritten = 1 });
        Assert.Equal("読めた中で最後に鳴った時刻 12/25 14:32", some.LastDetection);
        Assert.Null(some.Empty);
        // none: as before
        Assert.Equal((null, "検知の記録はありません"), (Vm(Answer()).UnwrittenLine, Vm(Answer()).Empty));
        Assert.False(HistoryScreenState.Start.After(new(HistoryReadKind.Ok, Answer() with { Unwritten = -1 }, "")).Outcome == HistoryOutcomeKind.Ok);
    }

    // The day boxes cannot say which day was not written: whenever something was not written, the notice comes with them.
    [Fact]
    public void C1_days_that_say_no_record_never_come_without_the_notice_of_what_was_not_written()
    {
        var data = Answer([Item(Utc(12, 25, 10), endedAt: Utc(12, 25, 11))]) with { Unwritten = 1 };
        foreach (var outcome in Enum.GetValues<HistoryOutcomeKind>())
            foreach (var lost in new[] { false, true })
                for (int page = 0; page < HistoryViewModel.DayPages.Count; page++)
                {
                    var vm = HistoryViewModel.From(new HistoryScreenState(outcome, data), null, TimeZoneInfo.Utc, page, lost);
                    Assert.Contains(vm.Days, d => d.Main == "記録なし");
                    Assert.Equal("記録に書けていない検知が 1 件あります。ディスクの空きを確かめてください", vm.UnwrittenLine);
                }
    }

    // ---- C2: a detection that goes on for days ----

    private static HistoryItem Rang(DateTimeOffset at, DateTimeOffset? lastRung, DateTimeOffset? endedAt = null, bool resumed = false) =>
        Item(at, resumed: resumed, endedAt: endedAt) with { LastRungAt = lastRung };

    private static string[] Mains(HistoryViewModel vm, int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(d => vm.Days.Single(x => x.Date == "12/" + d.ToString("00")).Main).ToArray();

    private const string Carried = "前の検知の続き";

    [Fact]
    public void C2_an_ended_one_covers_the_days_up_to_the_last_time_it_rang_and_that_is_the_last_detection()
    {
        var vm = Vm(Answer([Rang(Utc(12, 22, 10), Utc(12, 24, 9), endedAt: Utc(12, 25, 12))]));
        Assert.Equal(["記録なし", "1件", Carried, Carried, "記録なし", "記録なし"], Mains(vm, 21, 26));
        Assert.All(vm.Days.Where(d => d.Main == Carried), d => { Assert.Equal(0, d.Count); Assert.Empty(d.Extra); });
        Assert.Equal("最後に鳴った時刻 12/24 09:00", vm.LastDetection);
        Assert.Equal("12/22 10:00", vm.Rows[0].When);   // one detection, listed once
        NoZeroNoSafe(vm);
    }

    [Fact]
    public void C2_while_the_clean_up_is_not_done_it_covers_the_days_up_to_today()
    {
        var vm = Vm(Answer([Rang(Utc(12, 23, 10), Utc(12, 23, 11))]));
        Assert.Equal(["記録なし", "1件", Carried, Carried, Carried], Mains(vm, 22, 26));
        Assert.Equal("最後に鳴った時刻 12/23 11:00", vm.LastDetection);
    }

    [Fact]
    public void C2_an_older_record_without_the_field_counts_from_its_start()
    {
        var vm = Vm(Answer([Rang(Utc(12, 23, 10), null, endedAt: Utc(12, 25))]));
        Assert.Equal(["1件", "記録なし", "記録なし", "記録なし"], Mains(vm, 23, 26));
        Assert.Equal("最後に鳴った時刻 12/23 10:00", vm.LastDetection);
        var open = Vm(Answer([Rang(Utc(12, 24, 10), null)]));
        Assert.Equal(["1件", Carried, Carried], Mains(open, 24, 26));
    }

    [Fact]
    public void C2_a_record_with_no_end_that_another_followed_does_not_reach_today()
    {
        // followed by a new detection: it was over, only its end was not written
        var other = Vm(Answer([Rang(Utc(12, 24, 10), Utc(12, 24, 10), endedAt: Utc(12, 24, 11)), Rang(Utc(12, 20, 10), Utc(12, 21, 10))]));
        Assert.Equal(["1件", Carried, "記録なし", "記録なし", "1件", "記録なし", "記録なし"], Mains(other, 20, 26));
        // followed by the same one going on after a restart: up to the restart, and the newer one carries on from there
        var again = Vm(Answer([Rang(Utc(12, 23, 10), Utc(12, 24, 10), endedAt: Utc(12, 25, 9), resumed: true), Rang(Utc(12, 20, 10), Utc(12, 20, 10))]));
        Assert.Equal(["1件", Carried, Carried, "続き", Carried, "記録なし", "記録なし"], Mains(again, 20, 26));
        Assert.Equal("最後に鳴った時刻 12/24 10:00", again.LastDetection);   // a ring after the restart counts
    }

    [Fact]
    public void C2_one_that_went_on_after_a_restart_and_has_not_rung_is_not_the_last_detection()
    {
        var vm = Vm(Answer([Rang(Utc(12, 25, 10), null, resumed: true), Rang(Utc(12, 20, 10), Utc(12, 21, 10))]));
        Assert.Equal("最後に鳴った時刻 12/21 10:00", vm.LastDetection);
        Assert.Equal(["1件", Carried, Carried, Carried, Carried, "続き", Carried], Mains(vm, 20, 26));
    }

    // ---- C3, C4 ----

    [Fact]
    public void C3_the_words_under_the_chart_say_from_which_version_detections_are_shown()
    {
        Assert.StartsWith("ここに出るのは、版 1.4 以降で見つけた検知だけです。", HistoryViewModel.Explanation);
    }

    [Fact]
    public void C4_when_the_service_is_not_reached_the_notice_stays_and_this_is_said()
    {
        PlaceStatus[] gap = [new("E:\a", PlaceState.P7Unknown)];
        HistoryViewModel Of(IReadOnlyList<PlaceStatus>? places, bool lost, HistoryOutcomeKind outcome = HistoryOutcomeKind.Ok) =>
            HistoryViewModel.From(new HistoryScreenState(outcome, Answer()), places, TimeZoneInfo.Utc, unreachable: lost);
        var before = Of(gap, false);
        Assert.Null(before.UnreachableLine);
        var lost = Of(gap, true);
        Assert.Equal("いま見張りのサービスに繋がりません", lost.UnreachableLine);
        Assert.Equal(before.GapLine + "（繋がらなくなる前の知らせです）", lost.GapLine);
        Assert.Equal("いま見張りのサービスに繋がりません", Of(null, true).UnreachableLine);   // said also with no notice before
        Assert.Null(Of(gap, true, HistoryOutcomeKind.NotConnected).UnreachableLine);       // the reading's own line says it
    }

    // ---- an older service or screen ----

    [Fact]
    public void An_answer_without_the_new_fields_reads_as_before()
    {
        var full = Answer([Item(Utc(12, 25, 10), endedAt: Utc(12, 25, 11)) with { LastRungAt = Utc(12, 25, 10) }]) with { Unwritten = 1 };
        var node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(full, IpcProtocol.HistoryJson))!.AsObject();
        Assert.True(node.Remove("Unwritten"));
        Assert.True(node["Items"]![0]!.AsObject().Remove("LastRungAt"));
        var old = System.Text.Json.JsonSerializer.Deserialize<HistoryResponse>(node.ToJsonString(), IpcProtocol.HistoryJson)!;
        Assert.Equal(0, old.Unwritten);
        Assert.Null(old.Items[0].LastRungAt);
        Assert.Equal("最後に鳴った時刻 12/25 10:00", Vm(old).LastDetection);
        Assert.Null(Vm(old).UnwrittenLine);
        // the other way round: an older screen is given fields it does not know
        node["ALaterField"] = 1;
        node["Items"]![0]!.AsObject()["ALaterField"] = "x";
        Assert.NotNull(System.Text.Json.JsonSerializer.Deserialize<HistoryResponse>(node.ToJsonString(), IpcProtocol.HistoryJson));
    }

    // ---- T9 ----

    private static int Box(HistoryViewModel vm, string date) => vm.Days.Single(d => d.Date == date).Count;

    [Theory]
    [InlineData(3, 29, 23)]
    [InlineData(10, 25, 25)]
    public void T9_a_day_of_twenty_three_or_twenty_five_hours(int month, int day, int hours)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");
        var from = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, month, day), tz), TimeSpan.Zero);
        var full = Enumerable.Repeat((byte)15, hours * 4).ToArray();
        var vm = Vm(Answer(
            [Item(from.AddMinutes(-1)), Item(from), Item(from.AddHours(hours).AddMinutes(-1)), Item(from.AddHours(hours))],
            from: from, minutes: full, now: from.AddDays(3)), tz);
        var date = month.ToString("00") + "/" + day.ToString("00");
        Assert.Equal(2, Box(vm, date));
        var box = vm.Days.Single(d => d.Date == date);
        Assert.Equal(hours + "時間", box.Watched);
        Assert.Equal(1.0, box.WatchedShare, 6);

        var half = Vm(Answer(from: from, minutes: full.Take(12 * 4).ToArray(), now: from.AddDays(3)), tz).Days.Single(d => d.Date == date);
        Assert.Equal(12.0 / hours, half.WatchedShare, 6);
    }

    [Fact]
    public void T9_a_zone_of_five_hours_and_three_quarters_and_a_day_boundary()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromMinutes(345), "t", "t");
        var midnight = Utc(12, 24, 18, 15);   // 12/25 00:00 there
        var vm = Vm(Answer([Item(midnight.AddMinutes(-1)), Item(midnight)], from: midnight - 2 * Quarter, minutes: [15, 15, 15, 15, 15, 15]), tz);
        Assert.Equal(1, Box(vm, "12/24"));
        Assert.Equal(1, Box(vm, "12/25"));
        Assert.Equal("12/25 00:00", vm.Rows[0].When);
        Assert.Equal("1時間", vm.Days.Single(d => d.Date == "12/25").Watched);      // four slots
        Assert.Equal("1時間未満", vm.Days.Single(d => d.Date == "12/24").Watched);  // two
    }

    [Fact]
    public void T9_the_same_millisecond_twice_and_the_order_is_that_of_the_time_in_the_record()
    {
        var vm = Vm(Answer([Item(Utc(12, 20)), Item(Utc(12, 25)), Item(Utc(12, 25)), Item(Utc(12, 22))]));
        Assert.Equal(["12/25 00:00", "12/25 00:00", "12/22 00:00", "12/20 00:00"], vm.Rows.Select(r => r.When));
        Assert.Equal(2, Box(vm, "12/25"));
        Assert.Equal("最後に鳴った時刻 12/25 00:00", vm.LastDetection);
    }

    // ---- T10 ----

    [Theory]
    [InlineData(0x000A)]
    [InlineData(0x000D)]
    [InlineData(0x0009)]
    [InlineData(0x0000)]
    [InlineData(0x007F)]
    [InlineData(0x0085)]
    [InlineData(0x200B)]
    [InlineData(0x200F)]
    [InlineData(0x2028)]
    [InlineData(0x2029)]
    [InlineData(0x202A)]
    [InlineData(0x202E)]
    [InlineData(0x2066)]
    [InlineData(0x2069)]
    [InlineData(0xFEFF)]
    public void T10_what_could_break_or_turn_the_line_is_shown_as_a_box(int code)
    {
        Assert.Equal("a▯b", SafeText.Clean("a" + (char)code + "b"));
    }

    [Fact]
    public void T10_surrogates_and_ordinary_text()
    {
        char high = (char)0xD83D, low = (char)0xDE00;
        string pair = new([high, low]);
        Assert.Equal("a" + pair + "b", SafeText.Clean("a" + pair + "b"));
        Assert.Equal("a▯b", SafeText.Clean("a" + high + "b"));
        Assert.Equal("▯x", SafeText.Clean(low + "x"));
        Assert.Equal("x▯", SafeText.Clean("x" + high));
        Assert.Equal("D:\\作業 1\\ｚ…é", SafeText.Clean("D:\\作業 1\\ｚ…é"));
        Assert.Equal("", SafeText.Clean(null));
    }

    [Fact]
    public void T10_places_and_names_go_through_it()
    {
        string bad = ((char)0x202E).ToString();
        var vm = Vm(Answer([Item(Utc(12, 25), places: ["E:\\a" + bad + "b"], verdicts: [new("AI", "c" + bad + ".exe")])]),
            places: [new("E:\\g" + bad, PlaceState.P4CannotPlace)]);
        Assert.Equal("E:\\a▯b", vm.Rows[0].Place);
        Assert.Equal("AI エージェント（c▯.exe）", vm.Rows[0].Verdict);
        Assert.Contains("E:\\g▯", vm.GapLine);
    }
}
