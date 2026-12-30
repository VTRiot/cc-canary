using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Confirm;

// 1.5.1: end / unfreeze name the processes before the password and after the answer. Both pipes are stand-ins of the test.
[Collection("PipeTiming")]
public class NamedPartiesTests
{
    private sealed class Console_(string go = "y") : IConfirmConsole
    {
        public readonly List<string> Log = [];
        public int Passwords;
        public void WriteLine(string text) => Log.Add(text);
        public string? ReadLine(string prompt) { Log.Add("ASK " + prompt); return go; }
        public string? ReadSecret(string prompt) { Passwords++; Log.Add("PW"); return "test-pw-2468"; }
        public int At(string part) => Log.FindIndex(l => l.Contains(part));
    }

    private static readonly DateTimeOffset At = new(2026, 12, 28, 14, 7, 9, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 28, 14, 7, 9)));
    private static StoppedParty P(int pid, string name = "powershell.exe", string? resolution = null) => new(name, pid, At, "主", resolution is null, null, resolution);

    private static StatusResponse Status(ServiceCondition condition, StoppedParty[]? rows, StoppedTotals? totals = null, PlaceState place = PlaceState.P2Watching) =>
        new(default, condition, default, [new PlaceStatus("p", place)], "v", DateTimeOffset.UtcNow, rows, StoppedTotals: totals);

    private static async Task<(int Code, List<AdminRequest> Sent)> Run(Console_ c, string word, StatusResponse? status, params AdminResponse[] answers)
    {
        string admin = "CcCanaryNamedAdmin." + Guid.NewGuid().ToString("N"), state = "CcCanaryNamedState." + Guid.NewGuid().ToString("N");
        var sent = new List<AdminRequest>();
        await using var a = new AdminPipeServer(admin, r => { lock (sent) { sent.Add(r); return answers[Math.Min(sent.Count, answers.Length) - 1]; } }, false);
        a.Start();
        await using var s = new StatusPipeServer(state, () => status!, restrictToLogonUsers: false);
        if (status is not null) s.Start();   // not started: the state cannot be read
        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse([word, "--pipe-name", admin]), c, statusPipe: state);
        return (code, sent);
    }

    private static readonly AdminResponse Done = new(AdminResult.Done, "1 件のプロセスを終了しました。", 1);

    [Theory]
    [InlineData("終了", "次のプロセスを終了します")]
    [InlineData("解凍", "次のプロセスのフリーズを解除します")]
    public async Task The_processes_are_named_before_the_password_is_asked(string word, string head)
    {
        var c = new Console_();
        string hidden = "power" + (char)0x202E + "shell.exe";
        var (code, sent) = await Run(c, word, Status(ServiceCondition.Alert, [P(42232, hidden), P(5, "old.exe", StoppedParty.ResolvedGone)], new StoppedTotals(5, 4, 4, 3), PlaceState.P6RangCleaning), Done);
        Assert.Equal(0, code);
        Assert.True(c.At(head) >= 0 && c.At(head) < c.At("power▯shell.exe（PID 42232、12/28 14:07:09 開始）"), string.Join(" | ", c.Log));
        Assert.True(c.At("ほか 3 件") >= 0 && c.At("ほか 3 件") < c.At("PW"));
        Assert.Equal(-1, c.At("old.exe"));
        Assert.Null(Assert.Single(sent).Shown);   // rows were left out: nothing is claimed to have been shown
    }

    [Fact]
    public async Task What_was_shown_goes_with_the_request()
    {
        var (_, sent) = await Run(new Console_(), "終了", Status(ServiceCondition.Alert, [P(10), P(11)]), Done);
        Assert.Equal([new ShownParty(10, At), new ShownParty(11, At)], Assert.Single(sent).Shown!);
    }

    // Rows left out of the answer that are settled ones hide nobody: the list shown is whole, and it goes with the request.
    [Fact]
    public async Task Settled_rows_left_out_do_not_take_the_check_away()
    {
        var c = new Console_();
        var (_, sent) = await Run(c, "終了", Status(ServiceCondition.Alert, [P(10)], new StoppedTotals(9, 1, 1, 8)), Done);
        Assert.Equal(-1, c.At("ほか"));
        Assert.Equal([new ShownParty(10, At)], Assert.Single(sent).Shown!);
    }

    [Fact]
    public async Task An_unreadable_state_says_so_and_goes_on_as_before()
    {
        var c = new Console_();
        var (code, sent) = await Run(c, "終了", null, Done);
        Assert.Equal(0, code);
        Assert.True(c.At("一覧は読めませんでした") >= 0 && c.At("一覧は読めませんでした") < c.At("PW"));
        Assert.Null(Assert.Single(sent).Shown);
    }

    [Theory]
    [InlineData("終了")]
    [InlineData("解凍")]
    public async Task With_nothing_left_no_password_is_asked_and_nothing_is_sent(string word)
    {
        var c = new Console_();
        var (code, sent) = await Run(c, word, Status(ServiceCondition.Watching, [P(5, resolution: StoppedParty.ResolvedTerminated)]), Done);
        Assert.Equal(ConfirmFlow.NothingExitCode, code);
        Assert.Contains(ConfirmFlow.NothingWords, c.Log);
        Assert.Equal(0, c.Passwords);
        Assert.Empty(sent);
    }

    [Theory]
    [InlineData(ServiceCondition.Alert, PlaceState.P2Watching)]
    [InlineData(ServiceCondition.Confirming, PlaceState.P2Watching)]
    [InlineData(ServiceCondition.Cleaning, PlaceState.P2Watching)]
    [InlineData(ServiceCondition.Paused, PlaceState.P6RangCleaning)]
    public async Task With_no_process_but_something_to_clean_it_goes_on(ServiceCondition condition, PlaceState place)
    {
        var c = new Console_();
        var (code, sent) = await Run(c, "終了", Status(condition, null, place: place), new AdminResponse(AdminResult.Done, "守る場所 1 か所を点検し直しました"));
        Assert.Equal(0, code);
        Assert.Contains("終了するプロセスはありません。囮を置き直します。", c.Log);
        Assert.Empty(Assert.Single(sent).Shown!);
    }

    [Fact]
    public async Task The_answer_names_each_process_and_how_it_ended()
    {
        var c = new Console_();
        var settled = new[] { SettledHow.Terminated, SettledHow.Gone, SettledHow.LeftRunning, SettledHow.Unconfirmed }.Select((how, i) => new SettledParty("a.exe", 100 + i, At, how)).ToList();
        await Run(c, "終了", null, new AdminResponse(AdminResult.Done, "済み", Settled: settled, SettledMore: 7));
        foreach (var line in new[] { "a.exe（PID 100、12/28 14:07:09 開始）を終了しました", "a.exe（PID 101、12/28 14:07:09 開始）は、もう居ませんでした", "a.exe（PID 102、12/28 14:07:09 開始）は、フリーズしないまま進めました", "a.exe（PID 103、12/28 14:07:09 開始）の終了を確かめられませんでした", "ほか 7 件" })
            Assert.Contains("  " + line, c.Log);
        Assert.Contains("済み", c.Log);
    }

    [Fact]
    public async Task An_older_service_gets_its_own_words_alone()
    {
        var c = new Console_();
        await Run(c, "終了", null, Done);
        Assert.DoesNotContain(c.Log, l => l.Contains("PID"));
        Assert.Contains(Done.Message, c.Log);
    }

    private static readonly AdminResponse Grown = new(AdminResult.Refused, "確認した後に、対象のプロセスが増えました。まだ何もしていません",
        Current: [new UnstoppableParty("a.exe", 10, At), new UnstoppableParty("b.exe", 11, At)]);

    [Fact]
    public async Task A_refusal_shows_the_new_list_and_sends_it_with_the_same_password()
    {
        var c = new Console_();
        var (code, sent) = await Run(c, "終了", Status(ServiceCondition.Alert, [P(10, "a.exe")]), Grown, Done);
        Assert.Equal(0, code);
        Assert.Equal(1, c.Passwords);
        Assert.True(c.At("b.exe（PID 11、12/28 14:07:09 開始）") >= 0 && c.At("b.exe（PID 11、12/28 14:07:09 開始）") < c.At(ConfirmFlow.TerminateChangedQuestion));
        Assert.Equal([10, 11], sent[1].Shown!.Select(x => x.Pid));
    }

    [Fact]
    public async Task Saying_no_to_the_new_list_sends_nothing_more_and_is_not_done()
    {
        var (code, sent) = await Run(new Console_("n"), "終了", Status(ServiceCondition.Alert, [P(10, "a.exe")]), Grown, Done);
        Assert.Equal(ConfirmFlow.NothingExitCode, code);
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_list_that_keeps_growing_stops_at_the_limit()
    {
        var (code, sent) = await Run(new Console_(), "終了", null, Grown);
        Assert.Equal(1, code);
        Assert.Equal(ConfirmFlow.MaxListAsks + 1, sent.Count);
    }

    [Fact]
    public async Task An_answer_that_had_nothing_to_do_is_not_done()
    {
        var (code, _) = await Run(new Console_(), "終了", null, new AdminResponse(AdminResult.Done, "終了するプロセスはありませんでした。", Idle: true));
        Assert.Equal(ConfirmFlow.NothingExitCode, code);
    }
}
