using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Confirm;

// The detail settings screen's decisions (input check, words, plan) and the confirmation exe's two new operations. Nothing here opens a window.
[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class AttributionConfirmTests
{
    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Said = new();
        public readonly List<string> Prompts = new();
        private readonly Queue<string?> _secrets;
        public FakeConsole(IEnumerable<string?>? secrets = null) => _secrets = new Queue<string?>(secrets ?? []);
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) { Prompts.Add(prompt); return null; }
        public string? ReadSecret(string prompt) { Prompts.Add(prompt); return _secrets.Count > 0 ? _secrets.Dequeue() : null; }
    }

    private static string UniqueName() => "CcCanaryConfirmAttrTest." + Guid.NewGuid().ToString("N");

    private static StatusResponse Status(AttributionSettings? w) =>
        new(default, ServiceCondition.Watching, TrayIcon.Watching, [], "test", DateTimeOffset.UtcNow, AttributionWindow: w);

    private static AttributionSettingsViewModel Vm(int before, int after, int deadline = 3000) => AttributionSettingsViewModel.From(Status(new AttributionSettings(before, after, deadline)));

    // ---- input check (the table: before text x after text) ----

    [Theory]
    [InlineData("2000", "250", "3000", 2000, 250, 3000, null)]
    [InlineData(" 100 ", "0", " 500 ", 100, 0, 500, null)]            // edges, spaces around
    [InlineData("10000", "2000", "10000", 10000, 2000, 10000, null)]   // upper edges
    [InlineData("２０００", "２５０", "３０００", 2000, 250, 3000, null)]   // full-width digits
    public void A_value_inside_the_ranges_is_read(string b, string a, string d, int eb, int ea, int ed, string? problem)
    {
        var r = AttributionSettingsViewModel.ReadInput(b, a, d);
        Assert.Equal((eb, ea, ed, problem), (r.Before, r.After, r.Deadline, r.Problem));
    }

    [Theory]
    [InlineData("99", "250", "3000", "前の幅は 100〜10000")]
    [InlineData("10001", "250", "3000", "前の幅は 100〜10000")]
    [InlineData("2000", "-1", "3000", "後の幅は 0〜2000")]
    [InlineData("2000", "2001", "3000", "後の幅は 0〜2000")]
    [InlineData("2000", "100", "499", "期限は 500〜10000")]
    [InlineData("2000", "100", "10001", "期限は 500〜10000")]
    [InlineData("2000", "700", "600", "期限は後の幅以上にしてください（後の幅 700 ミリ秒、期限 600 ミリ秒）")]
    public void A_number_outside_a_range_says_which_value_and_the_range(string b, string a, string d, string expected)
    {
        var r = AttributionSettingsViewModel.ReadInput(b, a, d);
        Assert.Contains(expected, r.Problem);
    }

    [Fact]
    public void All_wrong_values_are_all_said()
    {
        var r = AttributionSettingsViewModel.ReadInput("50", "5000", "100");
        Assert.Contains("前の幅", r.Problem);
        Assert.Contains("後の幅", r.Problem);
        Assert.Contains("期限", r.Problem);
    }

    [Theory]
    [InlineData("", "250", "3000", true, false, false)]
    [InlineData("abc", "250", "3000", true, false, false)]
    [InlineData("1.5", "250", "3000", true, false, false)]
    [InlineData("99999999999", "250", "3000", true, false, false)]      // does not fit a number at all
    [InlineData("2000", "", "3000", false, true, false)]
    [InlineData("2000", null, "3000", false, true, false)]
    [InlineData("2000", "250", "", false, false, true)]
    [InlineData("2000", "250", null, false, false, true)]
    [InlineData("2000", "250", "3.5", false, false, true)]
    [InlineData("", "", "", true, true, true)]
    public void A_value_that_is_not_a_whole_number_is_asked_for_again(string? b, string? a, string? d, bool badBefore, bool badAfter, bool badDeadline)
    {
        var r = AttributionSettingsViewModel.ReadInput(b, a, d);
        Assert.NotNull(r.Problem);
        Assert.Equal(badBefore, r.Problem!.Contains("前の幅は、ミリ秒の整数"));
        Assert.Equal(badAfter, r.Problem.Contains("後の幅は、ミリ秒の整数"));
        Assert.Equal(badDeadline, r.Problem.Contains("期限は、ミリ秒の整数"));
        Assert.Equal(!badBefore, r.Before is not null);
        Assert.Equal(!badAfter, r.After is not null);
        Assert.Equal(!badDeadline, r.Deadline is not null);
    }

    // ---- plan (the table: what is now in force x what is typed) ----

    [Fact]
    public void Without_a_readable_value_nothing_can_be_changed_and_the_reason_is_said()
    {
        var off = AttributionSettingsViewModel.From(null);
        var old = AttributionSettingsViewModel.From(Status(null));
        foreach (var vm in new[] { off, old })
        {
            Assert.False(vm.CanOperate);
            Assert.Contains("読めません", vm.CurrentLine);
            Assert.NotNull(vm.Warning);
            Assert.Equal(new AttributionPlan(null, vm.Warning), vm.PlanChange("2000", "300", "3000"));
            Assert.Equal(new AttributionPlan(null, vm.Warning), vm.PlanReset());
        }
        Assert.Contains("繋がらない", off.Warning);
        Assert.Contains("対応していません", old.Warning);
    }

    [Fact]
    public void The_current_line_says_the_value_and_whether_it_is_the_default()
    {
        var d = Vm(2000, 100);
        Assert.Equal("今の値: 前の幅 2000 ミリ秒、後の幅 100 ミリ秒、期限 3000 ミリ秒（既定です）", d.CurrentLine);
        var c = Vm(1500, 400);
        Assert.Equal("今の値: 前の幅 1500 ミリ秒、後の幅 400 ミリ秒、期限 3000 ミリ秒", c.CurrentLine);
        Assert.Equal("今の値: 前の幅 2000 ミリ秒、後の幅 100 ミリ秒、期限 5000 ミリ秒", Vm(2000, 100, 5000).CurrentLine);   // only the deadline differs: not the default
        Assert.Null(d.Warning);
        Assert.True(d.CanOperate);
    }

    [Fact]
    public void A_good_new_value_gives_the_command_line_a_wrong_one_or_the_same_one_starts_nothing()
    {
        var vm = Vm(2000, 250);
        Assert.Equal(new AttributionPlan("照合の幅を変える 2000 600 3000", null), vm.PlanChange("2000", "600", "3000"));
        Assert.Equal(new AttributionPlan("照合の幅を変える 2000 600 3000", null), vm.PlanChange("２０００", " 600 ", "３０００"));
        Assert.Equal(new AttributionPlan("照合の幅を変える 2000 250 4500", null), vm.PlanChange("2000", "250", "4500"));   // only the deadline changes
        Assert.Equal(new AttributionPlan(null, AttributionSettingsWording.NoChange), vm.PlanChange("2000", "250", "3000"));
        var bad = vm.PlanChange("50", "250", "3000");
        Assert.Null(bad.Arguments);
        Assert.Contains("前の幅は 100〜10000", bad.Problem);
        var badDeadline = vm.PlanChange("2000", "250", "499");
        Assert.Null(badDeadline.Arguments);
        Assert.Contains("期限は 500〜10000", badDeadline.Problem);
        Assert.Null(vm.PlanChange("x", "250", "3000").Arguments);
        Assert.Null(vm.PlanChange("2000", "250", "x").Arguments);
        Assert.Equal(new AttributionPlan("照合の幅を変える 2000 600 600", null), vm.PlanChange("2000", "600", "600"));   // deadline = after width
        var shorter = vm.PlanChange("2000", "600", "599");                                                              // deadline = after width - 1
        Assert.Null(shorter.Arguments);
        Assert.Contains("期限は後の幅以上にしてください", shorter.Problem);
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForAttribution(2000, 600, 599));
    }

    [Fact]
    public void Reset_starts_only_when_the_value_is_not_the_default()
    {
        Assert.Equal(new AttributionPlan(null, AttributionSettingsWording.AlreadyDefault), Vm(2000, 100).PlanReset());
        Assert.Equal(new AttributionPlan("照合の幅を戻す", null), Vm(2000, 300).PlanReset());
        Assert.Equal(new AttributionPlan("照合の幅を戻す", null), Vm(150, 100).PlanReset());
        Assert.Equal(new AttributionPlan("照合の幅を戻す", null), Vm(2000, 100, 3001).PlanReset());   // a deadline alone that differs is enough to offer the reset
    }

    [Fact]
    public void The_screen_words_carry_the_ranges_and_defaults_from_the_settings_constants()
    {
        Assert.Contains("100〜10000", AttributionSettingsWording.BeforeHint);
        Assert.Contains("2000", AttributionSettingsWording.BeforeHint);
        Assert.Contains("0〜2000", AttributionSettingsWording.AfterHint);
        Assert.Contains("既定 100", AttributionSettingsWording.AfterHint);
        Assert.Contains("500〜10000", AttributionSettingsWording.DeadlineHint);
        Assert.Contains("既定 3000", AttributionSettingsWording.DeadlineHint);
        Assert.Equal("既定: 前の幅 2000 ミリ秒、後の幅 100 ミリ秒、期限 3000 ミリ秒", AttributionSettingsWording.DefaultLine);
        // the explanation of the deadline says what it is, what a longer one gives and what it costs
        Assert.Contains("錠が鳴ってから、誰が消しに来たかを決めるまで待つ上限", AttributionSettingsWording.DeadlineWhat);
        Assert.Contains("長くすると", AttributionSettingsWording.DeadlineWhat);
        Assert.Contains("フリーズはその分遅れ", AttributionSettingsWording.DeadlineWhat);
        Assert.Contains("次に囮が鳴った時から効きます", AttributionSettingsWording.WhenEffective);
    }

    // ---- the tray's command line and the exe's reading of it ----

    [Fact]
    public void The_trays_command_line_for_attribution_is_words_and_numbers_only()
    {
        Assert.Equal("照合の幅を変える 100 0 500", ConfirmArgs.ForAttribution(100, 0, 500));
        Assert.Equal("照合の幅を変える 10000 2000 10000", ConfirmArgs.ForAttribution(10000, 2000, 10000));
        Assert.Equal("照合の幅を戻す", ConfirmArgs.ForAttributionReset());
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForAttribution(99, 250, 3000));
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForAttribution(2000, 2001, 3000));
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForAttribution(2000, 250, 499));
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForAttribution(2000, 250, 10001));
    }

    [Theory]
    [InlineData(2000, 100, 3000)]
    [InlineData(100, 0, 500)]
    [InlineData(10000, 2000, 10000)]
    public void The_tray_s_command_line_is_read_back_by_the_exe_as_the_same_three_numbers(int b, int a, int d)
    {
        var args = ConfirmArgs.ForAttribution(b, a, d).Split(' ');
        var o = ConfirmFlow.Parse(args);
        Assert.Null(o.Error);
        Assert.Equal(ConfirmMode.SetAttribution, o.Mode);
        Assert.Equal((b, a, d), (o.Before, o.After, o.Deadline));
        var r = ConfirmFlow.Parse(ConfirmArgs.ForAttributionReset().Split(' '));
        Assert.Null(r.Error);
        Assert.Equal(ConfirmMode.ResetAttribution, r.Mode);
    }

    [Theory]
    [InlineData("set-attribution")]
    [InlineData("SET-ATTRIBUTION")]
    [InlineData("照合の幅を変える")]
    public void The_set_word_takes_exactly_the_next_three_words_as_widths_and_deadline(string word)
    {
        var o = ConfirmFlow.Parse([word, "1500", "400", "4000", "--pipe-name", "p1"]);
        Assert.Null(o.Error);
        Assert.Equal((1500, 400, 4000, "p1"), (o.Before, o.After, o.Deadline, o.PipeName));
        Assert.Equal(ConfirmMode.SetAttribution, o.Mode);
    }

    [Theory]
    [InlineData("照合の幅を変える")]
    [InlineData("照合の幅を変える", "2000")]
    [InlineData("照合の幅を変える", "2000", "250")]                           // the old two-number form: the deadline is missing now
    [InlineData("照合の幅を変える", "2000", "250", "--pipe-name")]
    [InlineData("照合の幅を変える", "2000", "--pipe-name", "p", "3000")]
    [InlineData("照合の幅を変える", "--pipe-name", "p", "300", "3000")]
    [InlineData("照合の幅を変える", "abc", "250", "3000")]
    [InlineData("照合の幅を変える", "2000", "2.5", "3000")]
    [InlineData("照合の幅を変える", "99", "250", "3000")]
    [InlineData("照合の幅を変える", "2000", "2001", "3000")]
    [InlineData("照合の幅を変える", "2000", "250", "499")]
    [InlineData("照合の幅を変える", "2000", "250", "10001")]
    [InlineData("照合の幅を変える", "2000", "250", "x")]
    [InlineData("照合の幅を変える", "2000", "600", "599")]
    [InlineData("照合の幅を変える", "2000", "250", "3000", "終了")]
    [InlineData("終了", "照合の幅を変える", "2000", "250", "3000")]
    [InlineData("照合の幅を戻す", "解凍")]
    [InlineData("照合の幅を戻す", "照合の幅を変える", "2000", "250", "3000")]
    public void A_set_or_reset_word_with_missing_wrong_or_extra_words_is_not_understood(params string[] args)
    {
        Assert.NotNull(ConfirmFlow.Parse(args).Error);
    }

    [Fact]
    public async Task A_command_line_without_widths_never_asks_for_a_password()
    {
        var c = new FakeConsole(["pw"]);
        Assert.Equal(3, await ConfirmFlow.RunAsync(new ConfirmOptions(ConfirmMode.SetAttribution, UniqueName(), true, null), c));
        Assert.Equal(3, await ConfirmFlow.RunAsync(new ConfirmOptions(ConfirmMode.SetAttribution, UniqueName(), true, null, Before: 50, After: 250, Deadline: 3000), c));
        Assert.Equal(3, await ConfirmFlow.RunAsync(new ConfirmOptions(ConfirmMode.SetAttribution, UniqueName(), true, null, Before: 2000, After: 250), c));                   // the deadline is missing
        Assert.Equal(3, await ConfirmFlow.RunAsync(new ConfirmOptions(ConfirmMode.SetAttribution, UniqueName(), true, null, Before: 2000, After: 250, Deadline: 499), c));  // the deadline is out of range
        Assert.Equal(3, await ConfirmFlow.RunAsync(new ConfirmOptions(ConfirmMode.SetAttribution, UniqueName(), true, null, Before: 2000, After: 700, Deadline: 600), c));  // the deadline is shorter than the after width
        Assert.Empty(c.Prompts);
    }

    // ---- what the exe sends and says ----

    [Fact]
    public async Task The_widths_and_the_typed_password_go_to_the_service_and_the_answer_is_said()
    {
        var name = UniqueName();
        AdminRequest? seen = null;
        await using var server = new AdminPipeServer(name, r => { seen = r; return new AdminResponse(AdminResult.Done, "変えました。前の幅 1500 ミリ秒、後の幅 400 ミリ秒、期限 4000 ミリ秒。次に囮が鳴った時から効きます", Attribution: new AttributionSettings(1500, 400, 4000)); }, false);
        server.Start();
        var c = new FakeConsole(["typed-secret-for-attr-test"]);
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["照合の幅を変える", "1500", "400", "4000", "--pipe-name", name]), c));
        Assert.Equal(AdminProtocol.SetAttributionSettingsKind, seen!.Kind);
        Assert.Equal((1500, 400, 4000), (seen.WindowBeforeMs, seen.WindowAfterMs, seen.DeadlineMs));
        Assert.Equal("typed-secret-for-attr-test", seen.Password);
        Assert.Contains(c.Said, s => s.StartsWith("変えました"));
        Assert.Contains(c.Said, s => s.Contains("1500") && s.Contains("400") && s.Contains("4000"));   // the person sees which values are meant before typing the password
        Assert.DoesNotContain(c.Said.Concat(c.Prompts), s => s.Contains("typed-secret-for-attr-test"));
    }

    [Fact]
    public async Task Reset_sends_the_reset_kind_with_the_password_and_no_widths()
    {
        var name = UniqueName();
        AdminRequest? seen = null;
        await using var server = new AdminPipeServer(name, r => { seen = r; return new AdminResponse(AdminResult.Done, "既定に戻しました", Attribution: AttributionSettings.Default); }, false);
        server.Start();
        var c = new FakeConsole(["pw-for-attr-test"]);
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["照合の幅を戻す", "--pipe-name", name]), c));
        Assert.Equal(AdminProtocol.ResetAttributionSettingsKind, seen!.Kind);
        Assert.Equal("pw-for-attr-test", seen.Password);
        Assert.Null(seen.WindowBeforeMs);
        Assert.Null(seen.DeadlineMs);
        Assert.Contains(c.Said, s => s.Contains("2000") && s.Contains("100") && s.Contains("3000"));
        Assert.Contains("既定に戻しました", c.Said);
    }

    [Theory]
    [InlineData("照合の幅を変える 1500 400 4000")]
    [InlineData("照合の幅を戻す")]
    public async Task An_empty_or_cancelled_password_sends_nothing(string line)
    {
        var name = UniqueName();
        int calls = 0;
        await using var server = new AdminPipeServer(name, r => { calls++; return new AdminResponse(AdminResult.Done, "x"); }, false);
        server.Start();
        var args = line.Split(' ').Concat(["--pipe-name", name]).ToArray();
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(args), new FakeConsole([""])));
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(args), new FakeConsole([null])));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(AdminResult.WrongPassword, "パスワードが違います", "パスワードが違います（値は変わっていません）")]
    [InlineData(AdminResult.BadRequest, "前の幅は 100〜10000 ミリ秒（指定: 50） の整数で指定してください", "前の幅は 100〜10000 ミリ秒（指定: 50） の整数で指定してください（値は変わっていません）")]
    [InlineData(AdminResult.Failed, "設定を保存できませんでした", "設定を保存できませんでした（古い値のままです）")]
    [InlineData(AdminResult.Locked, "続けて違えたので、あと 30 秒待ってください", "続けて違えたので、あと 30 秒待ってください（値は変わっていません）")]
    [InlineData(AdminResult.PasswordNotSet, "パスワードがまだ決まっていません。先に決めてください", "パスワードがまだ決まっていません。先に決めてください（値は変わっていません）")]
    [InlineData(AdminResult.Refused, "", "できませんでした（値は変わっていません）")]
    [InlineData(AdminResult.WrongPassword, "", "パスワードが違います（値は変わっていません）")]
    [InlineData(AdminResult.Locked, " ", "続けて違えたので、あと 7 秒待ってください（値は変わっていません）")]
    [InlineData(AdminResult.PasswordNotSet, "", "パスワードがまだ決まっていません。先に決めてください（値は変わっていません）")]
    [InlineData(AdminResult.BadRequest, "", "値を受け付けられませんでした（値は変わっていません）")]
    [InlineData(AdminResult.Failed, "", "設定を保存できませんでした（古い値のままです）")]
    public void An_error_answer_is_said_in_japanese_and_says_the_value_did_not_change(AdminResult result, string message, string expected)
    {
        Assert.Equal(expected, AttributionReply.Line(new AdminResponse(result, message, WaitSeconds: result == AdminResult.Locked && message.Trim().Length == 0 ? 7 : 30)));
    }

    [Fact]
    public void A_done_answer_keeps_the_service_s_words_and_has_a_fallback()
    {
        Assert.Equal("変えました。x", AttributionReply.Line(new AdminResponse(AdminResult.Done, "変えました。x")));
        Assert.Contains("次に囮が鳴った時から効きます", AttributionReply.Line(new AdminResponse(AdminResult.Done, "")));
    }

    [Theory]
    [InlineData(AdminResult.WrongPassword, 1, "パスワードが違います")]
    [InlineData(AdminResult.BadRequest, 1, "値が範囲の外です")]
    [InlineData(AdminResult.Failed, 1, "保存できませんでした")]
    public async Task The_service_s_refusals_end_with_1_and_are_shown_with_the_unchanged_note(AdminResult result, int code, string message)
    {
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, r => new AdminResponse(result, message), false);
        server.Start();
        var c = new FakeConsole(["pw-for-attr-test"]);
        Assert.Equal(code, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["照合の幅を変える", "1500", "400", "4000", "--pipe-name", name]), c));
        Assert.Contains(c.Said, s => s.StartsWith(message) && (s.EndsWith("（値は変わっていません）") || s.EndsWith("（古い値のままです）")));
    }

    [Fact]
    public async Task No_service_ends_with_2_and_the_other_operations_still_say_the_service_s_message_unchanged()
    {
        var c = new FakeConsole(["pw-for-attr-test"]);
        Assert.Equal(2, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["照合の幅を戻す", "--pipe-name", UniqueName()]), c));
        // a place operation's answer is still printed as the service wrote it (no "unchanged" note added)
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, r => new AdminResponse(AdminResult.Refused, "ドライブの根は守る場所にできません"), false);
        server.Start();
        var p = new FakeConsole(["pw-for-attr-test"]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["場所を足す", @"C:\", "--pipe-name", name]), p));
        Assert.Contains("ドライブの根は守る場所にできません", p.Said);
    }
}
