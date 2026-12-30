using System.Diagnostics;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// 1.3.4: what the tray does from one poll to the next. U1 (B74: by a card): the person is told once for one detection. U2: its content stays while no answer comes.
internal static class Polls
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 26, 14, 12, 0, TimeSpan.Zero);

    public static StoppedParty Row(string name, int pid, string role = "主", bool frozen = true, string? resolution = null) => new(name, pid, T0, role, frozen, null, resolution);

    public static readonly StoppedParty Rm = Row("rm.exe", 100);
    public static readonly StoppedParty Bash = Row("bash.exe", 90, "元のエージェント");
    public static readonly StoppedParty Other = Row("powershell.exe", 200);

    public static StatusReadResult Answer(ServiceCondition condition, StoppedParty[]? rows = null, string? attribution = "Unique", StoppedTotals? totals = null, int minute = 0) =>
        new(StatusReadKind.Ok, new StatusResponse(OverallState.S5Alert, condition, TrayIcon.Alert, [], "t", T0.AddMinutes(minute), rows, attribution, StoppedTotals: totals), "");

    public static StatusReadResult Alert(params StoppedParty[] rows) => Answer(ServiceCondition.Alert, rows);
    public static StatusReadResult NoAnswer(StatusReadKind kind = StatusReadKind.Timeout) => new(kind, null, "no answer");
    public static StatusReadResult Quiet(ServiceCondition condition = ServiceCondition.Watching) => Answer(condition, [], null);
}

public class DetectionAutoShowTests
{
    private readonly DetectionAutoShow _show = new();

    private AutoShow Next(StatusReadResult? r) => _show.Next(r);

    // The answers in order, and how many times the person was told.
    private int Fronts(params StatusReadResult?[] answers) => answers.Count(a => Next(a) == AutoShow.Raise);

    [Fact]
    public void The_first_alert_tells_and_the_same_detection_does_not_again()
    {
        Next(Polls.Quiet());
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm)));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm)));
    }

    // B74: 確認中 is told at once, and the 警戒中 that follows is the same detection.
    [Fact]
    public void A_ring_being_judged_is_told_once_and_stays_one_detection()
    {
        Assert.Equal(AutoShow.Raise, Next(Polls.Answer(ServiceCondition.Confirming, [], null)));
        Assert.Equal(AutoShow.None, Next(Polls.Answer(ServiceCondition.Confirming, [], null)));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm)));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm, Polls.Other)));
    }

    [Fact]
    public void A_ring_judged_to_be_nothing_is_closed()
    {
        Next(Polls.Answer(ServiceCondition.Confirming, [], null));
        Assert.Equal(AutoShow.Close, Next(Polls.Quiet()));
        Assert.Equal(AutoShow.Raise, Next(Polls.Answer(ServiceCondition.Confirming, [], null)));
    }

    [Theory]
    [InlineData(ServiceCondition.Watching)]
    [InlineData(ServiceCondition.Partial)]
    [InlineData(ServiceCondition.Allowing)]
    [InlineData(ServiceCondition.Cleaning)]
    public void Nothing_else_tells_and_the_alert_after_that_does(ServiceCondition before)
    {
        Assert.NotEqual(AutoShow.Raise, Next(Polls.Answer(before, [], null)));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StatusReadKind.Timeout)]
    public void No_answer_neither_tells_nor_closes(StatusReadKind? kind)
    {
        Next(Polls.Alert(Polls.Rm));
        Assert.Equal(AutoShow.None, Next(kind is { } k ? Polls.NoAnswer(k) : null));
    }

    // Everybody answered by a person while the places are still being put back: nothing is left to tell, and the next ring is told.
    [Theory]
    [InlineData(ServiceCondition.Alert)]
    [InlineData(ServiceCondition.Confirming)]
    public void Once_everybody_is_answered_it_is_closed_and_the_next_one_is_told(ServiceCondition next)
    {
        Next(Polls.Alert(Polls.Rm));
        var ended = Polls.Row("rm.exe", 100, frozen: false, resolution: StoppedParty.ResolvedTerminated);
        Assert.Equal(AutoShow.Close, Next(Polls.Alert(ended)));
        Assert.Equal(AutoShow.Close, Next(Polls.Alert()));
        Assert.Equal(AutoShow.Raise, Next(next == ServiceCondition.Alert ? Polls.Alert(Polls.Other) : Polls.Answer(next, [], null)));
    }

    [Fact]
    public void One_that_an_empty_list_had_left_out_and_shows_again_is_told_again()
    {
        Next(Polls.Alert(Polls.Rm));
        Assert.Equal(AutoShow.Close, Next(Polls.Alert()));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm)));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm)));
    }

    [Theory]
    [InlineData(ServiceCondition.Watching)]
    [InlineData(ServiceCondition.Partial)]
    [InlineData(ServiceCondition.Allowing)]
    [InlineData(ServiceCondition.Paused)]
    public void U1_after_the_detection_is_over_the_next_one_is_told(ServiceCondition over)
    {
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm)));
        Assert.Equal(AutoShow.Close, Next(Polls.Quiet(over)));
        Assert.Equal(AutoShow.None, Next(Polls.NoAnswer()));
        // the same process and the same start time: still a new detection
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm)));
    }

    [Fact]
    public void U1_more_descendants_in_a_list_that_leaves_rows_out_do_not_bring_it_again()
    {
        StatusReadResult Cut(int all, params StoppedParty[] rows) => Polls.Answer(ServiceCondition.Alert, rows, totals: new StoppedTotals(all, all, all, all - rows.Length));
        var child = Polls.Row("node.exe", 900, CcCanary.Core.Attribution.StopResponder.DescendantRole);
        Assert.Equal(AutoShow.Raise, Next(Cut(300, Polls.Rm)));
        Assert.Equal(AutoShow.None, Next(Cut(340, Polls.Rm, child)));
        Assert.Equal(AutoShow.Raise, Next(Cut(341, Polls.Rm, child, Polls.Other)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StatusReadKind.Timeout)]
    [InlineData(StatusReadKind.NotConnected)]
    [InlineData(StatusReadKind.BadReply)]
    public void U1_no_answer_between_two_alerts_does_not_bring_it_again(StatusReadKind? kind) =>
        Assert.Equal(1, Fronts(Polls.Alert(Polls.Rm), kind is { } k ? Polls.NoAnswer(k) : null, Polls.Alert(Polls.Rm), Polls.NoAnswer(), Polls.NoAnswer(), Polls.Alert(Polls.Rm)));

    [Theory]
    [InlineData(ServiceCondition.Confirming)]
    [InlineData(ServiceCondition.Cleaning)]
    [InlineData(ServiceCondition.Disconnected)]
    public void U1_confirming_or_cleaning_between_two_alerts_does_not_bring_it_again(ServiceCondition between) =>
        Assert.Equal(1, Fronts(Polls.Alert(Polls.Rm), Polls.Answer(between, [Polls.Rm]), Polls.Alert(Polls.Rm), Polls.Answer(between, []), Polls.Alert(Polls.Rm)));

    [Fact]
    public void U1_a_new_opponent_brings_it_once_more()
    {
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm, Polls.Bash)));
        Assert.Equal(AutoShow.None, Next(Polls.NoAnswer()));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm, Polls.Bash, Polls.Other)));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm, Polls.Bash, Polls.Other)));
        Assert.Equal(AutoShow.None, Next(Polls.Answer(ServiceCondition.Confirming, [])));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm, Polls.Bash, Polls.Other)));
    }

    [Fact]
    public void U1_the_rows_of_one_deletion_that_come_in_three_answers_bring_it_at_most_once_more()
    {
        var child = Polls.Row("conhost.exe", 101, "子孫");
        var child2 = Polls.Row("sh.exe", 102, "子孫");
        var agent = Polls.Row("claude.exe", 7, "登録のエージェント");
        Assert.Equal(2, Fronts(Polls.Alert(Polls.Rm), Polls.Alert(Polls.Rm, child), Polls.Alert(Polls.Rm, child, child2, agent), Polls.Alert(Polls.Rm, child, child2, agent)));
    }

    [Fact]
    public void U1_descendants_of_a_listed_opponent_are_the_same_deletion() =>
        Assert.Equal(1, Fronts(Polls.Alert(Polls.Rm), Polls.Alert(Polls.Rm, Polls.Row("conhost.exe", 101, "子孫")), Polls.Alert(Polls.Rm, Polls.Row("sh.exe", 102, "子孫"))));

    [Fact]
    public void U1_the_first_opponents_after_an_answer_with_nobody_do_not_bring_it_again()
    {
        Assert.Equal(1, Fronts(Polls.Alert(), Polls.Alert(Polls.Rm, Polls.Bash), Polls.Alert(Polls.Rm, Polls.Bash)));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm, Polls.Bash, Polls.Other)));
    }

    [Fact]
    public void U1_stopped_watching_while_an_opponent_is_still_waiting_is_the_same_detection() =>
        Assert.Equal(1, Fronts(Polls.Alert(Polls.Rm), Polls.Answer(ServiceCondition.Paused, [Polls.Rm]), Polls.Alert(Polls.Rm)));

    [Fact]
    public void U1_one_that_was_answered_and_rings_again_is_new()
    {
        var unfrozen = Polls.Row("rm.exe", 100, frozen: false, resolution: StoppedParty.ResolvedUnfrozen);
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(Polls.Rm, Polls.Other)));
        Assert.Equal(AutoShow.None, Next(Polls.Alert(unfrozen, Polls.Other)));
        Assert.Equal(AutoShow.Raise, Next(Polls.Alert(unfrozen, Polls.Other, Polls.Rm)));
    }

    [Fact]
    public void U1_with_rows_left_out_one_not_seen_before_is_new_only_when_the_total_has_grown_too()
    {
        StatusReadResult Cut(StoppedParty row, int all) => Polls.Answer(ServiceCondition.Alert, [row], totals: new StoppedTotals(all, all, all, all - 1));
        Assert.Equal(AutoShow.Raise, Next(Cut(Polls.Rm, 300)));
        Assert.Equal(AutoShow.None, Next(Cut(Polls.Other, 300)));
        Assert.Equal(AutoShow.None, Next(Cut(Polls.Other, 301)));                    // grown, but by whom is not known (descendants are among them)
        Assert.Equal(AutoShow.Raise, Next(Cut(Polls.Row("b.exe", 7), 302)));
        // the list fits again and shows one that was left out before: not a new one
        Assert.Equal(AutoShow.None, Next(Polls.Alert(Polls.Rm, Polls.Other, Polls.Row("a.exe", 5))));
    }
}

public class DetectionMemoryTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private readonly DetectionMemory _memory = new();

    [Theory]
    [InlineData(null)]
    [InlineData(StatusReadKind.Timeout)]
    [InlineData(StatusReadKind.NotConnected)]
    [InlineData(StatusReadKind.BadReply)]
    public void U2_without_an_answer_the_names_and_the_buttons_stay_and_the_time_is_said(StatusReadKind? kind)
    {
        _memory.Take(Polls.Alert(Polls.Rm, Polls.Bash));
        var before = _memory.View(Utc);
        Assert.Null(before.StaleLine);

        _memory.Take(kind is { } k ? Polls.NoAnswer(k) : null);
        var vm = _memory.View(Utc);
        Assert.Equal(before.Scene, vm.Scene);
        Assert.Equal(before.StopLine, vm.StopLine);
        Assert.Equal(before.Opponents, vm.Opponents);
        Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, DetectionViewModel.ConfirmButton], vm.Buttons);
        Assert.Equal("見張りのサービスの答えを待っています（14:12 の時点の内容です）", vm.StaleLine);
        Assert.True(_memory.IsKeeping);

        _memory.Take(Polls.Answer(ServiceCondition.Alert, [Polls.Rm], minute: 3));
        Assert.Null(_memory.View(Utc).StaleLine);
        _memory.Take(Polls.NoAnswer());
        Assert.Equal("見張りのサービスの答えを待っています（14:15 の時点の内容です）", _memory.View(Utc).StaleLine);
    }

    [Fact]
    public void U2_an_answer_with_no_detection_takes_the_content_away()
    {
        _memory.Take(Polls.Alert(Polls.Rm));
        _memory.Take(Polls.Quiet());
        Assert.False(_memory.IsKeeping);
        Assert.Equal(DetectionScene.Investigating, _memory.View(Utc).Scene);
        _memory.Take(Polls.NoAnswer());
        var vm = _memory.View(Utc);
        Assert.Equal(DetectionViewModel.InvestigatingLine, vm.StopLine);
        Assert.Null(vm.StaleLine);
        Assert.Empty(vm.Buttons);
    }

    [Fact]
    public void U2_a_confirming_answer_that_lists_nobody_does_not_throw_away_the_ones_stopped_before()
    {
        _memory.Take(Polls.Alert(Polls.Rm));
        _memory.Take(Polls.Answer(ServiceCondition.Confirming, [], null));
        var vm = _memory.View(Utc);
        Assert.Contains("rm.exe", Assert.Single(vm.Opponents!));
        Assert.NotEmpty(vm.Buttons);
        Assert.Equal("見張りのサービスは確認中です（14:12 の時点の内容です）", vm.StaleLine);
    }

    [Fact]
    public void U2_a_confirming_answer_with_a_list_is_taken_as_it_is()
    {
        _memory.Take(Polls.Alert(Polls.Rm));
        _memory.Take(Polls.Answer(ServiceCondition.Confirming, [Polls.Rm, Polls.Other]));
        var vm = _memory.View(Utc);
        Assert.Equal(2, vm.Opponents!.Count);
        Assert.Null(vm.StaleLine);
    }

    [Fact]
    public void U2_a_confirming_answer_after_everything_was_answered_keeps_nothing_old()
    {
        _memory.Take(Polls.Alert(Polls.Row("rm.exe", 100, frozen: false, resolution: StoppedParty.ResolvedTerminated)));
        _memory.Take(Polls.Answer(ServiceCondition.Confirming, [], null));
        Assert.False(_memory.IsKeeping);
    }
}

public class DetectionCardContentTests
{
    private static DetectionCardContent Card(StatusReadResult r)
    {
        var memory = new DetectionMemory();
        memory.Take(r);
        return DetectionCardContent.From(r.Response!, memory.View(TimeZoneInfo.Utc));
    }

    [Fact]
    public void While_it_is_judged_only_that_is_said()
    {
        foreach (var r in new[] { Polls.Answer(ServiceCondition.Confirming, [], null), Polls.Answer(ServiceCondition.Alert, [], null), Polls.Answer(ServiceCondition.Confirming, [Polls.Rm]) })
        {
            var card = Card(r);
            Assert.Equal((CardEdge.Judging, DetectionCardContent.JudgingWords), (card.Edge, card.Words));
            Assert.Null(card.PlaceLine);
        }
    }

    [Fact]
    public void The_place_that_rang_is_named_only_when_the_answer_says_it()
    {
        var r = Polls.Answer(ServiceCondition.Alert, [], null);
        PlaceStatus[] places = [new(@"C:\Projects", PlaceState.P2Watching), new(@"D:\Data", PlaceState.P6RangCleaning)];
        var card = DetectionCardContent.From(r.Response! with { Places = places }, DetectionViewModel.From(null, TimeZoneInfo.Utc));
        Assert.Equal(@"鳴った場所　D:\Data", card.PlaceLine);
    }

    [Fact]
    public void All_frozen_part_frozen_and_unknown_are_the_windows_words()
    {
        var all = Card(Polls.Alert(Polls.Rm, Polls.Bash));
        Assert.Equal(CardEdge.Frozen, all.Edge);
        Assert.Equal("カナリアの削除を検知しました。対象プロセスはフリーズしております（2 件の全部。14:12 に確認）", all.Words);

        var part = Card(Polls.Alert(Polls.Rm, Polls.Row("x.exe", 5, frozen: false)));
        Assert.Equal(CardEdge.Caution, part.Edge);
        Assert.Contains("2 件中 1 件のプロセスをフリーズしております", part.Words);
        Assert.Contains("1 件はフリーズを確認できておりません", part.Words);

        var none = Card(Polls.Alert(Polls.Row("x.exe", 5, frozen: false)));
        Assert.DoesNotContain("フリーズしております", none.Words);

        // an unknown culprit with nobody listed is a final answer, not "being judged"
        var unknown = Card(Polls.Answer(ServiceCondition.Alert, [], "Unknown"));
        Assert.Equal((CardEdge.Caution, DetectionViewModel.UnknownCulprit), (unknown.Edge, unknown.Words));
    }

    [Fact]
    public void A_decoy_only_opened_is_said_so()
    {
        var r = Polls.Alert(Polls.Rm);
        var card = Card(new StatusReadResult(r.Kind, r.Response! with { OpenedOnly = true }, ""));
        Assert.StartsWith(DetectionViewModel.OpenedHead, card.Words);
        var unknown = Polls.Answer(ServiceCondition.Alert, [], "Unknown");
        Assert.Equal(DetectionViewModel.UnknownOpener, Card(new StatusReadResult(unknown.Kind, unknown.Response! with { OpenedOnly = true }, "")).Words);
    }
}
