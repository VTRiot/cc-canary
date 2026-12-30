using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

// B63-2 stage C (plan 3-4): what the confirmation exe does with each answer to an end / an unfreeze, against a scripted fake of the service (a real pipe).
[Collection("PipeTiming")]
public class GoOnConfirmTests
{
    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Log = new();
        public readonly Queue<string?> Answers = new();
        public string? Default = "y";
        public void WriteLine(string text) => Log.Add("SAY " + text);
        public string? ReadSecret(string prompt) { Log.Add("PW " + prompt); return Pw; }
        public string? ReadLine(string prompt)
        {
            Log.Add("ASK " + prompt);
            if (prompt.Contains("承知して進めますか")) return AckAnswer;
            return Answers.Count > 0 ? Answers.Dequeue() : Default;
        }
        public string? ReadFreshLine(string prompt) { Fresh++; return ReadLine(prompt); }
        public int Fresh;
        public string AckAnswer = "y";
        public int Lists => Log.Count(l => l == "ASK " + ConfirmFlow.GoOnQuestion);
        public bool Said(string part) => Log.Any(l => l.StartsWith("SAY ") && l.Contains(part));
        public int At(string part) => Log.FindIndex(l => l.Contains(part));
    }

    private const string Pw = "typed-secret-for-go-on-test";
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static UnstoppableParty Party(int pid, string name = "explorer.exe") => new(name, pid, T0);
    private static DetectionAckInfo Waiting(int id) => new(id, "m" + id, "見えていない通知", 0);

    private static AdminResponse Listed(string mark, params UnstoppableParty[] list) =>
        new(AdminResult.Incomplete, "words " + mark, Unstoppable: list, UnstoppableMark: mark, UnstoppableCount: list.Length);
    private static readonly AdminResponse Done = new(AdminResult.Done, "done-words");

    // The end / unfreeze requests get the scripted answers in order (the last one repeats); an acknowledgement is always taken.
    private static async Task<(int Code, FakeConsole Console, List<AdminRequest> Sent)> Run(string word, FakeConsole? console, params AdminResponse[] answers)
    {
        var name = "CcCanaryGoOnTest." + Guid.NewGuid().ToString("N");
        var sent = new List<AdminRequest>();
        int next = 0;
        await using var server = new AdminPipeServer(name, r =>
        {
            sent.Add(r);
            return r.Kind == AdminProtocol.AcknowledgeKind ? new AdminResponse(AdminResult.Done, "acked") : answers[Math.Min(next++, answers.Length - 1)];
        }, false);
        server.Start();
        console ??= new FakeConsole();
        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse([word, "--pipe-name", name]), console);
        return (code, console, sent);
    }

    [Fact]
    public async Task Done_asks_nothing()
    {
        var (code, c, sent) = await Run("終了", null, Done);
        Assert.Equal((0, 0, 1), (code, c.Lists, sent.Count));
    }

    [Theory]
    [InlineData("終了", AdminProtocol.TerminateKind)]
    [InlineData("解凍", AdminProtocol.UnfreezeKind)]
    public async Task The_list_is_shown_then_asked_and_the_same_request_goes_again_with_its_mark(string word, string kind)
    {
        var (code, c, sent) = await Run(word, null, Listed("mark-1", Party(11), Party(12, "pid 12")) with { UnstoppableCount = 120 }, Done);
        Assert.Equal((0, 1, 2), (code, c.Lists, sent.Count));
        Assert.Null(sent[0].GoOnMark);
        Assert.Equal((kind, Pw, "mark-1"), (sent[1].Kind, sent[1].Password, sent[1].GoOnMark));
        string when = T0.ToLocalTime().ToString("M/d HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(new[]
        {
            "SAY words mark-1",
            "SAY 次のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません（全部で 120 件）。",
            "SAY   explorer.exe（PID 11、開始 " + when + "）",
            "SAY   pid 12（PID 12、開始 " + when + "）",
            "SAY 進めると、このプロセスをそのままにして片付けを続けます。",
            "ASK このプロセスをフリーズしないまま進めますか（y・yes・はい = 進める / ほかのキー = 進めない）: ",
            "SAY done-words",
        }, c.Log.SkipWhile(l => l != "SAY words mark-1"));
        Assert.DoesNotContain(c.Log, l => l.Contains(Pw));
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData(" YES ", true)]
    [InlineData("はい", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("n", false)]
    [InlineData("ye", false)]
    [InlineData("yy", false)]
    [InlineData("1", false)]
    public async Task Only_a_yes_sends_the_mark(string? answer, bool sends)
    {
        var c = new FakeConsole { Default = answer };
        var (code, _, sent) = await Run("解凍", c, Listed("m", Party(1)), Done);
        Assert.Equal(sends ? 2 : 1, sent.Count);
        Assert.Equal(sends ? 0 : 1, code);
        Assert.Equal(!sends, c.Said(ConfirmFlow.GoOnDeclinedWords));
    }

    [Fact]
    public async Task Each_later_list_is_announced_and_only_the_mark_of_the_newest_one_is_sent()
    {
        var (code, c, sent) = await Run("終了", null, Listed("m1", Party(1)), Listed("m2", Party(2)), Done);
        Assert.Equal((0, 2), (code, c.Lists));
        Assert.Equal(new[] { null, "m1", "m2" }, sent.Select(r => r.GoOnMark).ToArray());
        Assert.Equal(1, c.Log.Count(l => l == "SAY " + ConfirmFlow.ListChangedWords));
        Assert.True(c.At("PID 1、") < c.At(ConfirmFlow.ListChangedWords) && c.At(ConfirmFlow.ListChangedWords) < c.At("PID 2、"));
    }

    [Fact]
    public async Task Every_row_of_a_later_list_is_shown_before_its_question()
    {
        var (code, c, sent) = await Run("終了", null, Listed("m1", Party(1), Party(2)), Listed("m2", Party(3), Party(4), Party(5)), Done);
        Assert.Equal((0, 2, 2), (code, c.Lists, c.Fresh));
        Assert.Equal(new[] { null, "m1", "m2" }, sent.Select(r => r.GoOnMark).ToArray());
        var later = c.Log.SkipWhile(l => l != "SAY words m2").ToList();
        Assert.Equal(9, later.Count);
        Assert.Equal("SAY " + ConfirmFlow.ListChangedWords, later[1]);
        Assert.StartsWith("SAY " + ConfirmFlow.UnstoppableHead, later[2]);
        Assert.Contains("PID 3、", later[3]); Assert.Contains("PID 4、", later[4]); Assert.Contains("PID 5、", later[5]);
        Assert.Equal(new[] { "SAY " + ConfirmFlow.UnstoppableTail, "ASK " + ConfirmFlow.GoOnQuestion, "SAY done-words" }, later.Skip(6));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_answer_is_read_only_after_the_question_was_shown_and_what_was_typed_before_was_thrown_away(bool thrown)
    {
        var order = new List<string>();
        var answer = ConfirmFlow.ReadFresh("q", t => order.Add("show " + t), () => { order.Add("discard"); return thrown; }, () => { order.Add("read"); return "y"; }, t => order.Add("say " + t));
        Assert.Equal(thrown ? "y" : null, answer);
        Assert.Equal(thrown ? new[] { "show q", "discard", "read" } : new[] { "show q", "discard", "say ", "say " + ConfirmFlow.CannotDiscardWords }, order);
    }

    [Fact]
    public async Task Declining_the_second_list_sends_nothing_more()
    {
        var c = new FakeConsole();
        c.Answers.Enqueue("y");
        c.Answers.Enqueue("n");
        var (code, _, sent) = await Run("終了", c, Listed("m1", Party(1)), Listed("m2", Party(2)), Done);
        Assert.Equal((1, 2), (code, sent.Count));
    }

    // No list to look at = nothing to answer: whatever else the answer carries.
    [Theory]
    [InlineData("neither")]
    [InlineData("a number but no list")]
    [InlineData("an empty list")]
    [InlineData("a list without a mark")]
    [InlineData("a mark without a list")]
    [InlineData("a result that did not run the settlement")]
    public async Task An_answer_without_a_list_to_answer_ends_with_its_words(string what)
    {
        var none = new AdminResponse(AdminResult.Incomplete, "why-words");
        var answer = what switch
        {
            "neither" => none,
            "a number but no list" => none with { UnstoppableCount = 3 },
            "an empty list" => Listed("m") with { Message = "why-words" },
            "a list without a mark" => Listed("", Party(1)) with { Message = "why-words" },
            "a mark without a list" => none with { UnstoppableMark = "m" },
            _ => Listed("m", Party(1)) with { Result = AdminResult.Failed, Message = "why-words" },
        };
        var (code, c, sent) = await Run("解凍", null, answer, Done);
        Assert.Equal((1, 0, 1), (code, c.Lists, sent.Count));
        Assert.True(c.Said("why-words"));
        Assert.False(c.Said(ConfirmFlow.UnstoppableHead));
    }

    [Fact]
    public async Task The_acknowledgement_comes_before_a_list_of_the_same_answer_and_the_request_after_it_has_no_mark()
    {
        var both = Listed("m1", Party(1)) with { Detections = [Waiting(7)] };
        var (code, c, sent) = await Run("終了", null, both, Listed("m2", Party(2)), Done);
        Assert.Equal((0, 1), (code, c.Lists));
        Assert.Equal(new[] { AdminProtocol.TerminateKind, AdminProtocol.AcknowledgeKind, AdminProtocol.TerminateKind, AdminProtocol.TerminateKind }, sent.Select(r => r.Kind).ToArray());
        Assert.Equal(new[] { null, null, null, "m2" }, sent.Select(r => r.GoOnMark).ToArray());
        Assert.True(c.At("検知 7 を承知して") < c.At(ConfirmFlow.UnstoppableHead));
        Assert.False(c.Said("PID 1、"));
    }

    [Fact]
    public async Task A_detection_that_waits_again_after_it_was_asked_ends_even_with_a_list()
    {
        var both = Listed("m2", Party(2)) with { Detections = [Waiting(8)] };
        var (code, c, sent) = await Run("解凍", null, new AdminResponse(AdminResult.Incomplete, "w", Detections: [Waiting(7)]), both, Done);
        Assert.Equal((1, 0, 3), (code, c.Lists, sent.Count));
    }

    [Fact]
    public async Task A_detection_that_appears_after_a_list_was_answered_is_asked_about()
    {
        var waiting = new AdminResponse(AdminResult.Incomplete, "w", Detections: [Waiting(7)]);
        var (code, c, sent) = await Run("解凍", null, Listed("m1", Party(1)), waiting, Done);
        Assert.Equal((0, 1), (code, c.Lists));
        Assert.Equal(new[] { null, "m1", null, null }, sent.Select(r => r.GoOnMark).ToArray());   // end, end with the mark, acknowledgement, end without a mark
    }

    [Fact]
    public async Task An_acknowledgement_that_comes_with_a_later_list_still_goes_first()
    {
        var both = Listed("m2", Party(2)) with { Detections = [Waiting(7)] };
        var (code, c, sent) = await Run("解凍", null, Listed("m1", Party(1)), both, Listed("m3", Party(3)), Done);
        Assert.Equal((0, 2), (code, c.Lists));
        Assert.Equal(new[] { null, "m1", null, null, "m3" }, sent.Select(r => r.GoOnMark).ToArray());
        Assert.False(c.Said("PID 2、"));
    }

    [Fact]
    public async Task An_acknowledgement_that_waits_again_with_a_later_list_ends()
    {
        var both = Listed("m2", Party(2)) with { Detections = [Waiting(8)] };
        var (code, c, sent) = await Run("解凍", null, new AdminResponse(AdminResult.Incomplete, "w", Detections: [Waiting(7)]), Listed("m1", Party(1)), both, Done);
        Assert.Equal((1, 1), (code, c.Lists));
        Assert.Equal(new[] { null, null, null, "m1" }, sent.Select(r => r.GoOnMark).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Declining_an_acknowledgement_that_comes_after_a_list_sends_nothing_more(bool withList)
    {
        var second = (withList ? Listed("m2", Party(2)) : new AdminResponse(AdminResult.Incomplete, "w")) with { Detections = [Waiting(7)] };
        var (code, c, sent) = await Run("解凍", new FakeConsole { AckAnswer = "n" }, Listed("m1", Party(1)), second, Done);
        Assert.Equal((1, 1), (code, c.Lists));
        Assert.Equal(new[] { null, "m1" }, sent.Select(r => r.GoOnMark).ToArray());
    }

    [Fact]
    public async Task An_acknowledgement_that_waits_again_after_a_list_ends_also_without_a_list()
    {
        var w = new AdminResponse(AdminResult.Incomplete, "w", Detections: [Waiting(7)]);
        var (code, c, sent) = await Run("解凍", null, w, Listed("m1", Party(1)), w with { Detections = [Waiting(8)] }, Done);
        Assert.Equal((1, 1, 4), (code, c.Lists, sent.Count));
        Assert.Equal(1, c.Log.Count(l => l.StartsWith("ASK 検知")));
    }

    [Fact]
    public async Task Fifty_rows_are_all_shown_and_each_of_three_lists_sends_its_own_mark()
    {
        var fifty = Enumerable.Range(1001, 50).Select(i => Party(i)).ToArray();
        var others = Enumerable.Range(1001, 50).Select(i => Party(i, "other" + i + ".exe") with { StartedAt = T0.AddSeconds(i) }).ToArray();
        var (code, c, sent) = await Run("終了", null, Listed("m1", fifty), Listed("m2", Party(2)), Listed("m3", others), Done);
        Assert.Equal((0, 3), (code, c.Lists));
        Assert.Equal(new[] { null, "m1", "m2", "m3" }, sent.Select(r => r.GoOnMark).ToArray());
        foreach (var (words, rows) in new[] { ("SAY words m1", fifty), ("SAY words m3", others) })
        {
            var shown = c.Log.SkipWhile(l => l != words).TakeWhile(l => !l.StartsWith("ASK")).ToList();
            Assert.All(rows, p => Assert.Contains("SAY   " + p.Name + "（PID " + p.Pid + "、開始 " + p.StartedAt.ToLocalTime().ToString("M/d HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "）", shown));
        }
    }

    [Fact]
    public async Task After_the_thirtieth_list_an_acknowledgement_is_still_asked()
    {
        var answers = Enumerable.Range(1, 30).Select(i => Listed("m" + i, Party(i))).Append(Listed("m31", Party(31)) with { Detections = [Waiting(7)] }).Append(Listed("m32", Party(32))).ToArray();
        var (code, c, sent) = await Run("終了", null, answers);
        Assert.Equal((1, 30, 33), (code, c.Lists, sent.Count));
        Assert.Equal(AdminProtocol.AcknowledgeKind, sent[^2].Kind);
        Assert.Equal(Enumerable.Range(1, 30).Select(i => (string?)("m" + i)), sent.Skip(1).Take(30).Select(r => r.GoOnMark));
        Assert.Equal("SAY " + ConfirmFlow.TooManyListsWords, c.Log[^1]);
    }

    [Fact]
    public async Task The_lists_of_one_run_are_asked_only_thirty_times()
    {
        var (code, c, sent) = await Run("終了", null, Listed("m", Party(1)));
        Assert.Equal(30, ConfirmFlow.MaxListAsks);
        Assert.Equal((1, 30, 31), (code, c.Lists, sent.Count));
        Assert.Equal("SAY " + ConfirmFlow.TooManyListsWords, c.Log[^1]);
    }
}
