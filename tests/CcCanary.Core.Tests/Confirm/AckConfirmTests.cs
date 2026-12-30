using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

// B47: the confirmation exe's "残る危険を承知で進める" and the acknowledgement wait of an end / an unfreeze, against a stateful fake of the service (a real pipe, a fake answer function).
[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class AckConfirmTests
{
    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Said = new();
        public readonly List<string> Prompts = new();
        /// <summary>B47: what was said and asked, in the order it happened ("SAY " / "ASK ").</summary>
        public readonly List<string> Log = new();
        private readonly Queue<string?> _lines, _secrets;
        public FakeConsole(IEnumerable<string?>? lines = null, IEnumerable<string?>? secrets = null)
        {
            _lines = new Queue<string?>(lines ?? []);
            _secrets = new Queue<string?>(secrets ?? []);
        }
        public void WriteLine(string text) { Said.Add(text); Log.Add("SAY " + text); }
        public string? ReadLine(string prompt) { Prompts.Add(prompt); Log.Add("ASK " + prompt); return _lines.Count > 0 ? _lines.Dequeue() : null; }
        public string? ReadSecret(string prompt) { Prompts.Add(prompt); return _secrets.Count > 0 ? _secrets.Dequeue() : null; }
        public int SecretAsks => Prompts.Count(p => p.StartsWith("パスワード"));
    }

    private static string UniqueName() => "CcCanaryAckTest." + Guid.NewGuid().ToString("N");
    private const string Pw = "typed-secret-for-ack-test";

    /// <summary>A service that keeps a list of detections that wait. Marks are plain words so a test can see which one was sent.</summary>
    private sealed class Svc
    {
        public readonly List<DetectionAckInfo> Waiting = new();
        public readonly List<AdminRequest> Seen = new();
        /// <summary>Called when an acknowledgement arrives, before it is decided (a test moves a mark or removes a detection here).</summary>
        public Action<Svc, AdminRequest>? OnAck;
        /// <summary>When set, an end / an unfreeze that finds no detection waiting answers this instead of Done.</summary>
        public AdminResponse? SettleAnswer;
        public int SettleCalls;

        private IReadOnlyList<DetectionAckInfo>? List => Waiting.Count > 0 ? Waiting.ToList() : null;

        public AdminResponse Handle(AdminRequest r)
        {
            Seen.Add(r);
            if (r.Kind == AdminProtocol.AcknowledgeKind)
            {
                if (r.DetectionId is not { } id || string.IsNullOrEmpty(r.Mark)) return new AdminResponse(AdminResult.BadRequest, "承知する検知の番号と、確かめた時の印が要ります", Detections: List);
                OnAck?.Invoke(this, r);
                var d = Waiting.FirstOrDefault(x => x.Id == id);
                if (d is null) return new AdminResponse(AdminResult.Refused, "その番号の検知はありません（もう済んだか、番号が違います）", Detections: List);
                if (d.Mark != r.Mark) return new AdminResponse(AdminResult.Refused, "確かめた時から、検知の分類か相手の一覧が変わっています。印を確かめ直してから、もう一度", Detections: List);
                Waiting.Remove(d);
                return new AdminResponse(AdminResult.Done, "検知 " + id + " の承知を書きました", Detections: List);
            }
            SettleCalls++;
            if (Waiting.Count > 0) return new AdminResponse(AdminResult.Incomplete, Waiting.Count + " 件の検知は、承知が済むまで置き直しに進めません（理由: 承知が要る）", 0, 0, Detections: List);
            if (SettleAnswer is not null) return SettleAnswer;
            return new AdminResponse(AdminResult.Done, "settled-words", 1, 0);
        }
    }

    private static DetectionAckInfo Det(int id, string mark, string reasons = "主が分からない", int parties = 1) => new(id, mark, reasons, parties);

    private static async Task<(int Code, FakeConsole Console, Svc Svc)> Run(Svc svc, string[] args, IEnumerable<string?>? lines, IEnumerable<string?>? secrets = null)
    {
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, svc.Handle, false);
        server.Start();
        var c = new FakeConsole(lines, secrets ?? [Pw]);
        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse([.. args, "--pipe-name", name]), c);
        return (code, c, svc);
    }

    // ---- A1 -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("残る危険を承知で進める")]
    [InlineData("acknowledge")]
    [InlineData("ACKNOWLEDGE")]
    public void A1_the_command_line_can_name_the_acknowledgement(string word)
    {
        var o = ConfirmFlow.Parse([word]);
        Assert.Null(o.Error);
        Assert.Equal(ConfirmMode.Acknowledge, o.Mode);
        Assert.Equal(ConfirmFlow.AcknowledgeWord, "残る危険を承知で進める");
    }

    [Fact]
    public async Task A1_number_3_of_the_menu_is_the_acknowledgement_and_the_menu_says_so()
    {
        var svc = new Svc();
        var r = await Run(svc, [], ["3"]);
        Assert.Equal(0, r.Code);
        Assert.Contains(r.Console.Said, s => s.Contains("3 = 残る危険を承知で進める"));
        Assert.Equal(AdminProtocol.AcknowledgeKind, Assert.Single(svc.Seen).Kind);
    }

    // ---- the list: A3 and A2 ----------------------------------------------------------------------------------

    [Fact]
    public async Task A3_each_line_has_the_number_the_reason_words_and_the_count_of_frozen_opponents_zero_too_and_A2_the_mark_sent_is_the_service_s()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "MARK-ONE", "主が分からない", 0));
        svc.Waiting.Add(Det(2, "MARK-TWO", "主が終わっていて元も分からない", 3));
        svc.Waiting.Add(Det(3, "MARK-THREE", "主が分からない・見えていない通知がある", 1));
        var r = await Run(svc, ["acknowledge"], ["y", "y", "y"]);
        Assert.Equal(0, r.Code);
        Assert.Contains("  検知 1：囮に触ったプロセスが分かっていない（フリーズの対象にしたプロセス 0 件。フリーズを確かめられなかったプロセスも含む）", r.Console.Said);
        Assert.Contains("  検知 2：囮に触ったプロセスは分かっているが、その元が分かっていない（フリーズの対象にしたプロセス 3 件。フリーズを確かめられなかったプロセスも含む）", r.Console.Said);
        Assert.Contains("  検知 3：囮に触ったプロセスが分かっていないか、見えていない通知がある（フリーズの対象にしたプロセス 1 件。フリーズを確かめられなかったプロセスも含む）", r.Console.Said);
        var acks = svc.Seen.Where(x => x.DetectionId is not null).ToList();
        Assert.Equal([1, 2, 3], acks.Select(x => x.DetectionId!.Value));
        Assert.Equal(["MARK-ONE", "MARK-TWO", "MARK-THREE"], acks.Select(x => x.Mark));   // the service's marks, as shown, untouched
        Assert.Empty(svc.Waiting);
    }

    [Fact]
    public void A3_the_words_are_the_same_parts_the_service_answers_say()
    {
        Assert.Equal("囮に触ったプロセスが分かっていないため", AckWording.Because([Det(1, "m", "主が分からない")]));
        Assert.Equal("見えていない通知があるため", AckWording.Because([Det(1, "m", "見えていない通知がある")]));
        Assert.Equal("囮に触ったプロセスは分かっているが、その元が分かっていないため", AckWording.Because([Det(1, "m", "主が終わっていて元も分からない")]));
        Assert.Equal("囮に触ったプロセスが分かっていないか、囮に触ったプロセスは分かっているが、その元が分かっていないか、見えていない通知があるため",
            AckWording.Because([Det(1, "m", "主が分からない"), Det(2, "m", "主が終わっていて元も分からない、見えていない通知がある")]));
        Assert.Equal("囮に触ったプロセスが分かっていないため", AckWording.Because([Det(1, "m", "")]));   // nothing readable: the owner is not known
        Assert.Equal("見えていない通知がある", AckWording.Reasons(Det(1, "m", "見えていない通知がある")));
        Assert.Equal("検知 7：見えていない通知がある（フリーズの対象にしたプロセス 0 件。フリーズを確かめられなかったプロセスも含む）", AckWording.Line(Det(7, "m", "見えていない通知がある", 0)));
    }

    // ---- A4 --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A4_only_the_detections_the_person_accepts_are_sent()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        svc.Waiting.Add(Det(2, "M2"));
        var r = await Run(svc, ["acknowledge"], ["n", "y"]);
        Assert.Equal(1, r.Code);
        var acks = svc.Seen.Where(x => x.DetectionId is not null).ToList();
        Assert.Equal(2, Assert.Single(acks).DetectionId);
        Assert.Equal(1, Assert.Single(svc.Waiting).Id);
        Assert.Contains(r.Console.Said, s => s.Contains("承知が済むまで置き直しに進めません"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("n")]
    [InlineData(null)]
    public async Task A4_anything_but_a_yes_is_not_an_acknowledgement(string? answer)
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        var r = await Run(svc, ["acknowledge"], [answer]);
        Assert.Equal(1, r.Code);
        Assert.DoesNotContain(svc.Seen, x => x.DetectionId is not null);
    }

    [Theory]
    [InlineData("y")]
    [InlineData("YES")]
    [InlineData("はい")]
    public async Task A4_the_words_for_yes(string answer)
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        var r = await Run(svc, ["acknowledge"], [answer]);
        Assert.Equal(0, r.Code);
        Assert.Empty(svc.Waiting);
    }

    // ---- A5 --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A5_a_mark_that_moved_is_shown_again_with_the_new_mark_and_asked_again()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "OLD", "主が分からない", 1));
        bool moved = false;
        svc.OnAck = (s, _) =>
        {
            if (moved) return;
            moved = true;
            s.Waiting[0] = Det(1, "NEW", "主が分からない・見えていない通知がある", 2);
        };
        var r = await Run(svc, ["acknowledge"], ["y", "y"]);
        Assert.Equal(0, r.Code);
        var acks = svc.Seen.Where(x => x.DetectionId is not null).ToList();
        Assert.Equal(["OLD", "NEW"], acks.Select(x => x.Mark));
        Assert.Contains(r.Console.Said, s => s.Contains("確かめた時から変わっています") && s.Contains("フリーズの対象にしたプロセス 2 件") && s.Contains("見えていない通知がある"));
        Assert.Empty(svc.Waiting);
    }

    [Fact]
    public async Task A5_a_mark_that_keeps_moving_is_asked_again_only_a_limited_number_of_times()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M0"));
        int n = 0;
        svc.OnAck = (s, _) => s.Waiting[0] = Det(1, "M" + (++n));
        var r = await Run(svc, ["acknowledge"], Enumerable.Repeat<string?>("y", 20));
        Assert.Equal(1, r.Code);
        Assert.Equal(ConfirmFlow.MaxReask + 1, svc.Seen.Count(x => x.DetectionId is not null));
        Assert.Contains(r.Console.Said, s => s.Contains("確かめるたびに変わっています"));
    }

    [Fact]
    public async Task A5_a_detection_that_is_gone_or_already_acknowledged_says_so_with_the_services_words_and_is_not_asked_again()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        svc.OnAck = (s, _) => s.Waiting.Clear();   // it was settled in the meantime
        var r = await Run(svc, ["acknowledge"], ["y", "y"]);
        Assert.Equal(0, r.Code);
        Assert.Contains("その番号の検知はありません（もう済んだか、番号が違います）", r.Console.Said);
        Assert.Single(svc.Seen, x => x.DetectionId is not null);
    }

    [Fact]
    public async Task A5_a_detection_that_came_in_during_the_loop_is_asked_too()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        bool added = false;
        svc.OnAck = (s, _) => { if (!added) { added = true; s.Waiting.Add(Det(2, "M2")); } };
        var r = await Run(svc, ["acknowledge"], ["y", "y"]);
        Assert.Equal(0, r.Code);
        Assert.Equal([1, 2], svc.Seen.Where(x => x.DetectionId is not null).Select(x => x.DetectionId!.Value));
    }

    // ---- A6 --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("終了", "Terminate")]
    [InlineData("解凍", "Unfreeze")]
    public async Task A6_an_end_or_an_unfreeze_that_waits_for_an_acknowledgement_asks_in_the_same_window_and_then_sends_the_same_request_once_more(string word, string kind)
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        var r = await Run(svc, [word], ["y"]);
        Assert.Equal(0, r.Code);
        Assert.Equal([kind, AdminProtocol.AcknowledgeKind, kind], svc.Seen.Select(x => x.Kind));
        Assert.Equal("M1", svc.Seen[1].Mark);
        Assert.Contains("settled-words", r.Console.Said);
        Assert.Equal(1, r.Console.SecretAsks);                                  // A7: one password for the whole run
        Assert.All(svc.Seen, x => Assert.Equal(Pw, x.Password));
    }

    [Fact]
    public async Task A6_when_the_person_does_not_acknowledge_nothing_is_sent_again()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        var r = await Run(svc, ["終了"], ["n"]);
        Assert.Equal(1, r.Code);
        Assert.Equal([AdminProtocol.TerminateKind], svc.Seen.Select(x => x.Kind));
        Assert.Contains("承知が済むまで置き直しに進めません。", r.Console.Said);
    }

    [Fact]
    public async Task A6_with_some_accepted_and_some_not_nothing_is_sent_again()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        svc.Waiting.Add(Det(2, "M2"));
        var r = await Run(svc, ["終了"], ["y", "n"]);
        Assert.Equal(1, r.Code);
        Assert.Equal([AdminProtocol.TerminateKind, AdminProtocol.AcknowledgeKind], svc.Seen.Select(x => x.Kind));
    }

    [Fact]
    public async Task A6_a_detection_that_comes_in_during_the_acknowledgement_is_asked_too_before_the_request_is_sent_again()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        bool came = false;
        svc.OnAck = (s, _) => { if (!came) { came = true; s.Waiting.Add(Det(9, "M9")); } };   // a second one comes in at the first acknowledgement
        var r = await Run(svc, ["終了"], ["y", "y", "y", "y"]);
        // the loop asks the second one too (it is in the list the answer carried); then the end is sent once more
        var kinds = svc.Seen.Select(x => x.Kind).ToList();
        Assert.Equal(AdminProtocol.TerminateKind, kinds[0]);
        Assert.Equal(AdminProtocol.TerminateKind, kinds[^1]);
        Assert.Equal(2, kinds.Count(k => k == AdminProtocol.TerminateKind));
        Assert.Equal(2, svc.SettleCalls);
    }

    [Fact]
    public async Task A6_after_the_second_end_still_waits_no_new_loop_is_started()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        // the acknowledgement is taken, then another detection comes in before the end is sent again (the answer of the acknowledgement did not carry it)
        svc.OnAck = (s, _) => { };
        int settle = 0;
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, req =>
        {
            var a = svc.Handle(req);
            if (req.Kind == AdminProtocol.AcknowledgeKind && a.Result == AdminResult.Done) svc.Waiting.Add(Det(5, "M5"));   // after the answer was made
            if (req.Kind == AdminProtocol.TerminateKind) settle++;
            return a;
        }, false);
        server.Start();
        var c = new FakeConsole(["y", "y", "y"], [Pw]);
        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", name]), c);
        Assert.Equal(1, code);
        Assert.Equal(2, settle);   // the first and the one repeat; no third
        Assert.Equal(1, svc.Seen.Count(x => x.DetectionId is not null));
    }

    [Fact]
    public async Task A6_an_end_that_is_done_or_stopped_for_another_reason_asks_nothing()
    {
        var done = await Run(new Svc(), ["終了"], []);
        Assert.Equal(0, done.Code);
        Assert.Single(done.Console.Prompts);   // only the password
        var svc = new Svc { SettleAnswer = new AdminResponse(AdminResult.Incomplete, "1 件のプロセスを終了と確かめられませんでした", 0, 1) };
        var other = await Run(svc, ["終了"], []);
        Assert.Equal(1, other.Code);
        Assert.Equal([AdminProtocol.TerminateKind], svc.Seen.Select(x => x.Kind));
        Assert.DoesNotContain(other.Console.Prompts, p => p.StartsWith("検知"));
    }

    // ---- A7 and the failures ---------------------------------------------------------------------------------

    [Fact]
    public async Task A7_the_password_is_asked_without_echo_used_for_every_request_and_never_said()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        svc.Waiting.Add(Det(2, "M2"));
        var r = await Run(svc, ["acknowledge"], ["y", "y"]);
        Assert.Equal(0, r.Code);
        Assert.Equal(1, r.Console.SecretAsks);
        Assert.Equal(3, svc.Seen.Count);
        Assert.All(svc.Seen, x => Assert.Equal(Pw, x.Password));
        Assert.DoesNotContain(r.Console.Said.Concat(r.Console.Prompts), s => s.Contains(Pw));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task A7_an_empty_password_sends_nothing(string? secret)
    {
        var svc = new Svc();
        var r = await Run(svc, ["acknowledge"], [], [secret]);
        Assert.Equal(1, r.Code);
        Assert.Empty(svc.Seen);
    }

    [Fact]
    public async Task No_detection_waits_says_so_and_asks_nothing_more()
    {
        var svc = new Svc();
        var r = await Run(svc, ["acknowledge"], []);
        Assert.Equal(0, r.Code);
        Assert.Contains("承知が要る検知は、今ありません。", r.Console.Said);
        var only = Assert.Single(svc.Seen);
        Assert.Null(only.DetectionId);
        Assert.Null(only.Mark);
    }

    [Theory]
    [InlineData(AdminResult.WrongPassword)]
    [InlineData(AdminResult.Locked)]
    [InlineData(AdminResult.PasswordNotSet)]
    [InlineData(AdminResult.Failed)]
    public async Task A_password_that_is_not_accepted_says_the_services_words_and_goes_no_further(AdminResult result)
    {
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, _ => new AdminResponse(result, "words-from-service", Detections: [Det(1, "M1")]), false);
        server.Start();
        var c = new FakeConsole([ "y" ], [Pw]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["acknowledge", "--pipe-name", name]), c));
        Assert.Contains("words-from-service", c.Said);
        Assert.DoesNotContain(c.Prompts, p => p.StartsWith("検知"));
    }

    [Fact]
    public async Task A_password_refused_in_the_middle_stops_the_loop()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "M1"));
        svc.Waiting.Add(Det(2, "M2"));
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, r => r.DetectionId is null ? svc.Handle(r) : new AdminResponse(AdminResult.Locked, "locked-words"), false);
        server.Start();
        var c = new FakeConsole(["y", "y"], [Pw]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["acknowledge", "--pipe-name", name]), c));
        Assert.Contains("locked-words", c.Said);
        Assert.Equal(1, c.Prompts.Count(p => p.StartsWith("検知")));
    }

    [Fact]
    public async Task No_service_is_exit_code_2_for_the_acknowledgement_too()
    {
        var c = new FakeConsole([], [Pw]);
        Assert.Equal(2, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["acknowledge", "--pipe-name", UniqueName()]), c));
    }
// ---- the line of the detection asked is said right before its question ---------------------

    /// <summary>The entry just before the question about this detection (what the person read last).</summary>
    private static string BeforeAsk(FakeConsole c, int id)
    {
        int i = c.Log.FindIndex(l => l.StartsWith("ASK 検知 " + id + " を承知"));
        Assert.True(i > 0, "no question about detection " + id);
        return c.Log[i - 1];
    }

    [Fact]
    public async Task Review1_1_a_detection_that_comes_in_a_later_answer_is_shown_with_its_reasons_and_count_before_it_is_asked()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "m1"));
        bool added = false;
        svc.OnAck = (s, r) => { if (!added) { added = true; s.Waiting.Add(Det(2, "m2", "見えていない通知がある", 4)); } };
        var r = await Run(svc, ["acknowledge"], ["y", "y"]);
        Assert.Equal(0, r.Code);
        Assert.Equal("SAY   " + AckWording.Line(Det(1, "m1")), BeforeAsk(r.Console, 1));
        Assert.Equal("SAY   " + AckWording.Line(Det(2, "m2", "見えていない通知がある", 4)), BeforeAsk(r.Console, 2));
        Assert.Contains(svc.Seen, q => q.DetectionId == 2 && q.Mark == "m2");
    }

    [Fact]
    public async Task Review1_1_a_moved_mark_asks_the_refused_detection_again_even_when_another_line_comes_first_in_the_new_list()
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "m1"));
        svc.Waiting.Add(Det(2, "m2"));
        bool moved = false;
        svc.OnAck = (s, r) =>
        {
            if (moved || r.DetectionId != 1) return;
            moved = true;
            s.Waiting.RemoveAll(x => x.Id == 1);
            s.Waiting.Add(Det(1, "m1b", "主が分からない", 2));   // the new list is [2, 1']: the other line comes first
        };
        var r = await Run(svc, ["acknowledge"], ["y", "y", "y"]);
        Assert.Equal(0, r.Code);
        var acks = svc.Seen.Where(q => q.DetectionId is not null).Select(q => q.DetectionId + ":" + q.Mark).ToList();
        Assert.Equal(new[] { "1:m1", "1:m1b", "2:m2" }, acks);
        Assert.Equal("SAY 確かめた時から変わっています。新しい内容: " + AckWording.Line(Det(1, "m1b", "主が分からない", 2)), BeforeAsk2(r.Console, 1));
    }

    /// <summary>The entry before the second question about this detection.</summary>
    private static string BeforeAsk2(FakeConsole c, int id)
    {
        var idx = c.Log.Select((l, i) => (l, i)).Where(x => x.l.StartsWith("ASK 検知 " + id + " を承知")).Select(x => x.i).ToList();
        Assert.True(idx.Count >= 2, "detection " + id + " was not asked twice");
        return c.Log[idx[1] - 1];
    }

    // ---- the question names every answer that sends the acknowledgement, and nothing else sends it -------------

    [Theory]
    [InlineData("y", true)]
    [InlineData("YES", true)]
    [InlineData(" はい ", true)]
    [InlineData("n", false)]
    [InlineData("ok", false)]
    [InlineData("", false)]
    public async Task Review2_1_the_words_of_the_question_are_the_rule_that_decides(string answer, bool sends)
    {
        var svc = new Svc();
        svc.Waiting.Add(Det(1, "m1"));
        var r = await Run(svc, ["acknowledge"], [answer]);
        var ask = r.Console.Prompts.Single(p => p.StartsWith("検知 1 を承知"));
        foreach (var w in new[] { "y", "yes", "はい" }) Assert.Contains(w, ask);
        Assert.Contains("ほかのキー = 承知しない", ask);
        Assert.Equal(sends, svc.Seen.Any(q => q.DetectionId == 1));
    }

    [Fact]
    public async Task Review2_2_the_menu_heading_does_not_say_the_opponents_were_frozen()
    {
        var r = await Run(new Svc(), [], ["x"]);
        Assert.Contains(r.Console.Said, s => s.StartsWith("検知の後の片付けをどうしますか"));
        Assert.DoesNotContain(r.Console.Said, s => s.Contains("フリーズした相手"));
    }
}
