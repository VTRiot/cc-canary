using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

public class DetectionViewModelTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset T1241 = new(2026, 12, 9, 12, 41, 0, TimeSpan.Zero);
    private static readonly IReadOnlyList<UnstoppableSubject> None = [];

    private static DetectionFacts Facts(int found, int frozen, CountRecord? count = null, IReadOnlyList<UnstoppableSubject>? un = null,
        int? max = 611, string? cls = "AI エージェント（Claude Code）が起動したスクリプト") =>
        new(found, frozen, T1241, count ?? new CountRecord(true, true, 3500, 88, null), T1241, max, cls, un ?? None);

    [Fact]
    public void NoFactsYet_SaysTheOpponentIsBeingChecked()
    {
        var vm = DetectionViewModel.From(null, Utc);
        Assert.Equal(DetectionScene.Investigating, vm.Scene);
        Assert.Equal("相手を調べています", vm.StopLine);
        Assert.Null(vm.ChangeLine);
        Assert.Null(vm.RecommendLine);
        Assert.Empty(vm.Buttons);
        Assert.Empty(vm.Subjects);
        Assert.Equal(DetectionViewModel.FootnoteText, vm.Footnote);
    }

    [Theory]
    [InlineData(0, 0, "カナリアの削除を検知しました。フリーズできた相手はおりません")]
    [InlineData(3, 0, "カナリアの削除を検知しました。3 件の相手のどれもフリーズを確認できておりません")]
    [InlineData(6, 3, "カナリアの削除を検知しました。6 件中 3 件のプロセスをフリーズしております（12:41 に確認）。3 件はフリーズを確認できておりません")]
    [InlineData(3, 2, "カナリアの削除を検知しました。3 件中 2 件のプロセスをフリーズしております（12:41 に確認）。1 件はフリーズを確認できておりません")]
    [InlineData(1, 1, "カナリアの削除を検知しました。対象プロセスはフリーズしております（1 件の全部。12:41 に確認）")]
    [InlineData(3, 3, "カナリアの削除を検知しました。対象プロセスはフリーズしております（3 件の全部。12:41 に確認）")]
    public void StopLine_FollowsTheFourRowTable(int n, int m, string expected)
    {
        Assert.Equal(expected, DetectionViewModel.From(Facts(n, m), Utc).StopLine);
    }

    [Fact]
    public void Scene06_AllFrozen_ShowsChangeMaxClassificationAndRecommendation()
    {
        var vm = DetectionViewModel.From(Facts(3, 3, new CountRecord(true, true, 3500, 88, null)), Utc);
        Assert.Equal(DetectionScene.AllFrozen, vm.Scene);
        Assert.Equal("12:41 までに、囮のほかに 3,412 件の削除・移動・書き換えを記録しました（試み 3,500 件のうち失敗した 88 件は含めません）", vm.ChangeLine);
        Assert.Equal("成功 3412 件（試み 3500 件のうち失敗 88 件）", vm.CountLine);
        Assert.Equal("最大で毎秒 611 件", vm.MaxLine);
        Assert.Equal("AI エージェント（Claude Code）が起動したスクリプトとみられます", vm.ClassificationLine);
        Assert.Equal("プロセスの終了を推奨します", vm.RecommendLine);
        Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, "ほかの選び方"], vm.Buttons);
    }

    [Fact]
    public void CountWording_AttemptsOnly()
    {
        var vm = DetectionViewModel.From(Facts(3, 3, new CountRecord(true, false, 120, 0, null)), Utc);
        Assert.Equal("試み 120 件", vm.CountLine);
        Assert.Equal("12:41 までに、囮のほかに 120 件の削除などの試みを記録しました。成否は分かりません", vm.ChangeLine);
    }

    [Fact]
    public void CountWording_EtwGap_WithNotifications_IsNeverAddedOrCalledALowerBound()
    {
        var vm = DetectionViewModel.From(Facts(3, 3, new CountRecord(false, false, 999, 0, 40)), Utc);
        Assert.Equal("件数不明（通知は 40 件）", vm.CountLine);
        Assert.Equal("囮のほかの削除などの件数は分かりません", vm.ChangeLine);
        Assert.DoesNotContain("以上", vm.CountLine);
        Assert.DoesNotContain("999", vm.ChangeLine);
    }

    [Fact]
    public void CountWording_BothMissing()
    {
        var vm = DetectionViewModel.From(Facts(3, 3, new CountRecord(false, false, 0, 0, null)), Utc);
        Assert.Equal("件数不明", vm.CountLine);
        Assert.Equal("囮のほかの削除などの件数は分かりません", vm.ChangeLine);
    }

    [Fact]
    public void Scene07_NotAllStopped_EveryUnstoppableSubjectHasAtLeastOneWay()
    {
        var all = Enum.GetValues<UnstoppableReason>().Select(r => new UnstoppableSubject("x-" + r, r)).ToList();
        var vm = DetectionViewModel.From(Facts(all.Count, 0, un: all), Utc);
        Assert.Equal(DetectionScene.NotAllStopped, vm.Scene);
        Assert.Equal(all.Count, vm.Subjects.Count);
        Assert.All(vm.Subjects, s => Assert.NotEmpty(s.Actions));
        Assert.Null(vm.RecommendLine); // nothing was frozen: no "終了を推奨"
        Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, "ほかの選び方"], vm.Buttons);   // B48: 07 also leads to 10 until 09 (詳細 → 人の確認へ) is built
    }

    [Theory]
    [InlineData(UnstoppableReason.Share, "共有（SMB）　対象プロセスはフリーズできません", "共有を切るには、管理者のターミナルで fsmgmt.msc と打ち、「セッション」でその接続を閉じます")]
    [InlineData(UnstoppableReason.Defender, "Windows Defender　カナリアが削除されました", "検出の記録は、Windows セキュリティの「保護の履歴」で見られます")]
    [InlineData(UnstoppableReason.Privilege, "権限が足りません", "管理者として開いたタスクマネージャーで、この相手を終了します")]
    [InlineData(UnstoppableReason.Wsl, "WSL　対象プロセスはフリーズできません", "WSL を閉じるには、管理者でないターミナルで wsl --shutdown と打ちます")]
    public void Scene07_SubjectWordsAndWays(UnstoppableReason reason, string text, string action)
    {
        var s = DetectionViewModel.Subject(new UnstoppableSubject("p", reason));
        Assert.Equal(text, s.Text);
        Assert.Contains(action, s.Actions);
    }

    [Fact]
    public void UnknownReason_OffersNetworkCutAndTaskManager()
    {
        var s = DetectionViewModel.Subject(new UnstoppableSubject("p", UnstoppableReason.Unknown));
        Assert.Contains("ネットワークを切るには、LAN の線を抜くか、Wi-Fi をオフにします", s.Actions);
        Assert.Contains("Ctrl＋Shift＋Esc でタスクマネージャーを開き、「詳細」でこの相手を探します", s.Actions);
    }

    [Fact]
    public void Classification_IsAlwaysHedged_AndMissingOneSaysItIsBeingJudged()
    {
        Assert.EndsWith("とみられます", DetectionViewModel.From(Facts(1, 1), Utc).ClassificationLine);
        Assert.Equal("分類を判定しています", DetectionViewModel.From(Facts(1, 1, cls: null), Utc).ClassificationLine);
        Assert.Null(DetectionViewModel.From(Facts(1, 1, max: null), Utc).MaxLine);
    }

    [Fact]
    public void Footnote_IsAlwaysThere()
    {
        Assert.EndsWith(DetectionViewModel.FootnoteText, DetectionViewModel.From(Facts(2, 1), Utc).Footnote);
        Assert.Equal(DetectionViewModel.FootnoteText, DetectionViewModel.From(Facts(2, 0), Utc).Footnote);
        Assert.Equal(DetectionViewModel.FootnoteText, DetectionViewModel.From(Facts(2, 1), Utc).Footnote);
    }

    [Fact]
    public void The_way_to_delete_on_purpose_is_said_when_everybody_was_frozen_and_not_when_a_decoy_was_only_opened()
    {
        Assert.StartsWith(DetectionViewModel.DeleteOnPurpose, DetectionViewModel.From(Facts(2, 2), Utc).Footnote);
        Assert.Equal(DetectionViewModel.FootnoteText, DetectionViewModel.From(Facts(2, 2) with { OpenedOnly = true }, Utc).Footnote);
    }

    [Fact]
    public void NeverSaysProtectedOrStoppedInFront_AcrossAllInputs()
    {
        var counts = new[]
        {
            new CountRecord(true, true, 10, 2, null), new CountRecord(true, false, 10, 0, null),
            new CountRecord(false, false, 0, 0, 5), new CountRecord(false, false, 0, 0, null),
        };
        var un = Enum.GetValues<UnstoppableReason>().Select(r => new UnstoppableSubject("p", r)).ToList();
        foreach (var (n, m) in new[] { (0, 0), (3, 0), (6, 3), (3, 3) })
        foreach (var c in counts)
        foreach (var cls in new string?[] { null, "スクリプト" })
        {
            var vm = DetectionViewModel.From(Facts(n, m, c, un, cls: cls), Utc);
            var all = new List<string?> { vm.StopLine, vm.ChangeLine, vm.CountLine, vm.MaxLine, vm.ClassificationLine, vm.RecommendLine, vm.Footnote };
            all.AddRange(vm.Subjects.SelectMany(s => s.Actions.Append(s.Text)));
            all.AddRange(vm.Buttons);
            foreach (var t in all.Where(t => t != null))
            {
                Assert.DoesNotContain("守った", t);
                Assert.DoesNotContain("手前で止めた", t);
            }
            // "フリーズしております" without "できておりません"/"停止できておりません" is only said when something is confirmed frozen.
            if (m == 0) Assert.DoesNotContain("フリーズしております", vm.StopLine);
        }
    }

    [Fact]
    public void BadFacts_AreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DetectionViewModel.From(Facts(2, 3), Utc));
        Assert.Throws<ArgumentOutOfRangeException>(() => DetectionViewModel.From(Facts(-1, 0), Utc));
    }

    // B49 ④: the words of who was matched say when the live registered agents were frozen too (read from the roles of the parties).
    [Theory]
    [InlineData("Multiple", false, "削除の主は 1 つに絞れておりません。候補の全部を対象にしております")]
    [InlineData("Multiple", true, "削除の主は 1 つに絞れておりません。候補の全部を対象にしております。登録の AI エージェントも対象にしております")]
    [InlineData("Unique", false, null)]
    [InlineData("Unique", true, "記録に見えていない所があるため、登録の AI エージェントも対象にしております")]
    public void B49_4_the_attribution_words_say_when_the_registered_agents_were_frozen_too(string kind, bool registered, string? expected)
    {
        var parties = new List<CcCanary.Core.Ipc.StoppedParty> { new("python.exe", 10, T1241, kind == "Unique" ? "主" : "候補", true, null) };
        if (registered) parties.Add(new("claude.exe", 11, T1241, "登録のエージェント", true, null));
        Assert.Equal(expected, DetectionViewModel.AttributionWording(kind, parties));
    }

    // B61: "not decided" names only the opponents that are in the list (nobody / registered agents only / candidates too / candidates only).
    [Theory]
    [InlineData("", "削除の主は特定できておりません。ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください")]
    [InlineData("登録のエージェント", "削除の主は特定できておりません。相手は登録の AI エージェントです。ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください")]
    [InlineData("候補,登録のエージェント", "削除の主は特定できておりません。相手は分かっている候補と、登録の AI エージェントです。ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください")]
    [InlineData("候補", "削除の主は特定できておりません。相手は分かっている候補です。ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください")]
    public void B61_the_words_of_an_undecided_culprit_name_only_the_opponents_in_the_list(string roles, string expected)
    {
        var parties = roles.Split(',', StringSplitOptions.RemoveEmptyEntries).Select((r, i) => new CcCanary.Core.Ipc.StoppedParty("p" + i, 10 + i, T1241, r, true, null)).ToList();
        Assert.Equal(expected, DetectionViewModel.AttributionWording("Unknown", parties));
        if (parties.Count == 0) Assert.Equal(expected, DetectionViewModel.AttributionWording("Unknown", null));
    }

    // B48: every scene with facts (06 and 07, whatever n and m are: nobody found, none frozen, some, all) offers the way to the person's confirmation (10). Only "investigating" has no button.
    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(3, 3)]
    public void B48_every_scene_with_facts_leads_to_the_persons_confirmation(int n, int m)
    {
        var vm = DetectionViewModel.From(Facts(n, m), Utc);
        Assert.Contains(DetectionViewModel.ConfirmButton, vm.Buttons);
    }

}
