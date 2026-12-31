using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Confirm;

// 1.6.0 stage 1b: the confirmation flow says what each question is, and every request it sends carries the screen's language.
[Collection("PipeTiming")]
public class LanguageHandOverTests
{
    private sealed class Asked(string menu) : IConfirmConsole
    {
        public readonly List<FreshQuestion> Questions = new();
        public void WriteLine(string text) { }
        public string? ReadLine(string prompt) => null;
        public string? ReadSecret(string prompt) => "typed-secret-for-language-test";
        public string? ReadFreshLine(FreshQuestion question)
        {
            Questions.Add(question);
            return question.Kind == FreshKind.Menu ? menu : "y";
        }
    }

    // One end that goes through everything: a changed list, then an acknowledgement, then a list that cannot be stopped, then done.
    private static async Task<(List<AdminRequest> Sent, List<FreshQuestion> Questions)> Run(string[] words, UiLanguage language)
    {
        var name = "CcCanaryLangTest." + Guid.NewGuid().ToString("N");
        var sent = new List<AdminRequest>();
        var at = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var party = new UnstoppableParty("g.exe", 7, at);
        var waiting = new DetectionAckInfo(1, "m1", "主が分からない", 1);
        AdminResponse[] ends =
        [
            new(AdminResult.Refused, "changed", Current: [party]),
            new(AdminResult.Incomplete, "waits", Detections: [waiting]),
            new(AdminResult.Incomplete, "listed", Unstoppable: [party], UnstoppableMark: "u", UnstoppableCount: 1),
            new(AdminResult.Done, "done"),
        ];
        int next = 0;
        await using var server = new AdminPipeServer(name, r =>
        {
            sent.Add(r);
            return r.Kind == AdminProtocol.AcknowledgeKind ? new AdminResponse(AdminResult.Done, "acked") : ends[Math.Min(next++, ends.Length - 1)];
        }, false);
        server.Start();
        var console = new Asked("1");
        using var _ = Words.Use(language);
        await ConfirmFlow.RunAsync(ConfirmFlow.Parse([.. words, "--pipe-name", name]), console);
        return (sent, console.Questions);
    }

    [Theory]
    [InlineData("終了", UiLanguage.Japanese, "ja")]
    [InlineData("終了", UiLanguage.English, "en")]
    [InlineData("解凍", UiLanguage.English, "en")]
    public async Task Every_request_of_the_flow_carries_the_language(string word, UiLanguage language, string code)
    {
        var (sent, _) = await Run([word], language);
        Assert.Contains(sent, r => r.Kind == AdminProtocol.AcknowledgeKind);
        Assert.True(sent.Count(r => r.Kind != AdminProtocol.AcknowledgeKind) >= 4);   // first, again with the shown list, after the acknowledgement, with the mark
        Assert.All(sent, r => Assert.Equal(code, r.Lang));
    }

    [Fact]
    public async Task Each_question_says_its_kind_and_the_black_window_reads_as_before()
    {
        var (_, end) = await Run([], UiLanguage.Japanese);   // no word: the menu first, "1" = end
        var (_, unfreeze) = await Run(["解凍"], UiLanguage.Japanese);
        const string go = "（y・yes・はい = 進める / ほかのキー = 進めない）: ";
        Assert.Equal(
            [
                (FreshKind.Menu, "番号（ほかのキーでやめる）: "),
                (FreshKind.YesNo, ConfirmFlow.TerminateChangedQuestion),
                (FreshKind.YesNo, "検知 1 を承知して進めますか（y・yes・はい = 承知する / ほかのキー = 承知しない）: "),
                (FreshKind.YesNo, ConfirmFlow.GoOnQuestion),
            ], end.Select(q => (q.Kind, q.Prompt)));
        Assert.Equal((FreshKind.YesNo, ConfirmFlow.UnfreezeChangedQuestion), (unfreeze[0].Kind, unfreeze[0].Prompt));
        Assert.Equal("このプロセスをすべて終了しますか" + go, ConfirmFlow.TerminateChangedQuestion);
        Assert.Equal("このプロセスすべてのフリーズを解除しますか" + go, ConfirmFlow.UnfreezeChangedQuestion);
        Assert.Equal("このプロセスをフリーズしないまま進めますか" + go, ConfirmFlow.GoOnQuestion);
    }

    [Fact]
    public async Task The_acknowledgement_on_its_own_carries_the_language_too()
    {
        var (sent, _) = await Run(["残る危険を承知で進める"], UiLanguage.English);
        Assert.All(sent, r => Assert.Equal("en", r.Lang));
        Assert.NotEmpty(sent);
    }

    // The screen breaks the long sentences by their kind, so each line says which it is.
    [Fact]
    public void The_history_says_which_long_sentence_each_line_is()
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var item = new HistoryItem(now.AddDays(-2), false, now.AddDays(-2), now.AddDays(-2), ["E:\\Work"], 1, [new("Unknown", null)], 1, new(0, 0, 0, 0, 0, 0, 0), false);
        var data = new HistoryResponse(1, true, [item], 10, 0, now.AddDays(-13), [], now);
        var days = HistoryViewModel.From(new HistoryScreenState(HistoryOutcomeKind.Ok, data), null, TimeZoneInfo.Utc).Days;
        Assert.All(days, d =>
        {
            Assert.Equal(d.Main switch { "出していません" => DayWords.NotShown, "前の検知の続き" => DayWords.Carried, _ => DayWords.Other }, d.MainKind);
            Assert.Equal(d.Extra.Select(x => x == "ほかにもあります" ? DayWords.More : DayWords.Other), d.ExtraKinds);
            Assert.Equal(d.Watched == "見張りの記録なし" ? DayWords.NotWatched : DayWords.Other, d.WatchedKind);
        });
        Assert.Contains(days, d => d.MainKind == DayWords.NotShown);
        Assert.Contains(days, d => d.ExtraKinds.Contains(DayWords.More));
        Assert.Contains(days, d => d.WatchedKind == DayWords.NotWatched);
    }
}
