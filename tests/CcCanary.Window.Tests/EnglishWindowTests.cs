using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CcCanary.Core.Confirm;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Ui;

namespace CcCanary.Setup.Tests;

// 1.6.0 stage 5: the guide and the confirmation window in English. Nothing is shown; every pipe is made for the test.
// A picture goes to CCC_UI_SHOTS (or %TEMP%\ccc-ui-shots) as "en_name.png", beside the Japanese ones.
public class EnglishWindowTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Pw = "english-pw-1357";

    private static string Shots => Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots");

    // Every word of a screen: texts, what a button says, hover texts and the names a screen reader says.
    private static List<string> Said(DependencyObject root)
    {
        var found = new List<string>();
        void Take(object? said) { if (said is string { Length: > 0 } s) found.Add(s); }
        foreach (var o in Ui.All<DependencyObject>(root))
        {
            if (o is TextBlock text) Take(text.Text);
            if (o is ContentControl control) Take(control.Content);
            if (o is FrameworkElement element) Take(element.ToolTip);
            Take(AutomationProperties.GetName(o));
        }
        return found;
    }

    private static bool IsJapanese(char c) =>
        ((int)c) is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF;

    // The one exception is the name of a decoy, which has a full width letter in every language.
    private static string Check(CanaryShell shell, string name)
    {
        Ui.Pump();
        Offscreen.SaveShell(shell, Path.Combine(Shots, "en_" + name + ".png"));
        var said = Said(shell);
        var japanese = said.Where(w => w.Replace(DecoyPlan.TailName, "").Any(IsJapanese)).ToList();
        Assert.True(japanese.Count == 0, name + ": " + string.Join(" | ", japanese));
        return string.Join("\n", said);
    }

    [Fact]
    public void The_sentences_built_from_parts_are_as_they_were_in_japanese_and_whole_in_english()
    {
        string head = DecoyPlan.HeadName(0);
        Assert.Equal("選んだフォルダに、フォルダ 2 つ（" + head + " と " + DecoyPlan.TailName + "）とファイル 1 つ（" + DecoyPlan.HeadTopFileName + "）を置きます。\n"
            + head + " の中に、囮のファイルが " + DecoyPlan.HeadCount + " 個入ります。\nドライブの直下には、フォルダ 2 つだけを置きます。", GuideView.PlacedWords);
        using var english = Words.Use(UiLanguage.English);
        Assert.Equal($"The folder you choose gets 2 folders ({head} and {DecoyPlan.TailName}) and 1 file ({DecoyPlan.HeadTopFileName}).\n"
            + $"{head} holds {DecoyPlan.HeadCount} decoy files.\nAt the top level of a drive, only 2 folders are placed.", GuideView.PlacedWords);
        var mine = GuideView.UsualFolders().Skip(1).Select(f => f.Name).ToList();   // none when elevated with another account
        if (mine.Count > 0) Assert.Equal(["Documents", "Pictures", "Desktop", "Downloads"], mine);
    }

    private static void Do(GuideModel m, Task work)
    {
        Ui.Until(() => work.IsCompleted, "the guide", 90);
        work.GetAwaiter().GetResult();
    }

    [Fact]
    public void Every_step_of_the_tutorial_is_in_english_with_the_service_s_answers() => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        using var r = new Resident();
        var m = r.ModelAsShipped();
        var shell = new CanaryShell();
        var folder = r.T.Sub("guarded");
        var view = new GuideView(shell, m, () => folder, [("Drive Q root", @"Q:\"), ("Documents", @"C:\Users\user\Documents")], TimeSpan.Zero);
        Assert.Contains("Welcome to CC Canary", Check(shell, "guide_1_welcome"));

        Ui.Click(shell.Footer!, "Get started");
        Ui.Until(() => m.Step == GuideStep.Password && !m.Busy, "the password step");
        Check(shell, "guide_2_new_empty");
        view.First!.Password = Pw;
        view.Second!.Password = Pw + "x";
        Assert.Contains("The two passwords don't match", Check(shell, "guide_2_mismatch"));
        view.Second!.Password = Pw;
        Assert.Contains("The passwords match.", Check(shell, "guide_2_match"));
        Ui.Click(shell.Footer!, "Next");
        Ui.Until(() => m.Step == GuideStep.Places && !m.Busy, "the places step");
        Assert.Contains("None yet", Check(shell, "guide_3_empty"));

        Ui.Click(shell.Body!, "Add folder");
        Assert.Contains("Placing decoys", Check(shell, "guide_3_placing"));
        Ui.Until(() => !m.Busy, "placing", 90);
        Assert.Contains(folder + ": ", m.Message);
        Check(shell, "guide_3_added");
        Do(m, m.AddPlaceAsync(folder));   // the service's refusal, in the language the request carried
        Assert.True(m.Failed);
        Check(shell, "guide_3_refused");
        Assert.All(r.Seen, q => Assert.Equal("en", q.Lang));

        Ui.Click(shell.Footer!, "Next");
        Ui.Until(() => m.Step == GuideStep.Done && !m.Busy, "the last step");
        Assert.Contains("This face at the lower right is CC Canary", Check(shell, "guide_4_done"));

        // the next time: the present password is asked
        var again = r.ModelAsShipped();
        var second = new CanaryShell();
        var secondView = new GuideView(second, again, () => null, [], TimeSpan.Zero);
        Do(again, again.BeginAsync());
        Check(second, "guide_2_current");
        Do(again, again.EnterPasswordAsync("wrong-password"));
        Assert.True(again.Failed);
        Check(second, "guide_2_current_wrong");
        Do(again, again.EnterPasswordAsync(""));
        Assert.Equal("Enter a password", again.Message);
    });

    [Fact]
    public void The_tutorial_s_failures_are_in_english() => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        StatusResponse Status(bool? set) => new(default, default, TrayIcon.Caution, [], "t", DateTimeOffset.Now, PasswordSet: set);
        void Scene(string name, string words, Func<StatusResponse?> status, AdminCallResult? answer, bool enter = false)
        {
            var m = new GuideModel(() => Task.FromResult(status()), _ => answer is null ? throw new InvalidOperationException() : Task.FromResult(answer));
            var shell = new CanaryShell();
            _ = new GuideView(shell, m, () => null, [], TimeSpan.Zero);
            Do(m, m.BeginAsync());
            if (status() is not null) Do(m, enter ? m.EnterPasswordAsync(Pw) : m.SetPasswordAsync(Pw, Pw));
            Assert.Contains(words, m.Message);
            Check(shell, name);
        }
        var fresh = Status(false);
        Scene("guide_1_not_connected", "Can't connect", () => null, null);
        Scene("guide_2_timeout", "didn't answer in time", () => fresh, new(AdminCallKind.Timeout, null, ""));
        Scene("guide_2_unreadable", "Couldn't read the service's reply", () => fresh, new(AdminCallKind.BadReply, null, ""));
        Scene("guide_2_untrusted", "may not be the real CC Canary", () => fresh, new(AdminCallKind.Untrusted, null, ""));
        Scene("guide_2_failed", "Something went wrong (InvalidOperationException)", () => fresh, null);
        Scene("guide_2_already_set", "A password is already set", () => fresh, new(AdminCallKind.Ok, new(AdminResult.WrongPassword, "Wrong password"), ""));
        int reads = 0;
        Scene("guide_2_maybe_set", "but your password was set", () => Status(reads++ > 1), new(AdminCallKind.Timeout, null, ""));

        // the list could not be read again
        StatusResponse? now = Status(true);
        var lost = new GuideModel(() => Task.FromResult<StatusResponse?>(now), _ => throw new InvalidOperationException());
        var gone = new CanaryShell();
        _ = new GuideView(gone, lost, () => null, [], TimeSpan.Zero);
        Do(lost, lost.BeginAsync());
        now = null;
        Do(lost, lost.FinishAsync());
        Assert.Contains("Couldn't read the current list", Check(gone, "guide_4_unknown"));

        now = Status(true);
        var none = new GuideModel(() => Task.FromResult<StatusResponse?>(now), _ => throw new InvalidOperationException());
        var empty = new CanaryShell();
        _ = new GuideView(empty, none, () => null, [], TimeSpan.Zero);
        Do(none, none.FinishAsync());
        Assert.Contains("No protected folders yet", Check(empty, "guide_4_no_place"));
    });

    private static DetectionAckInfo Det(int id, string mark) => new(id, mark, "主が分からない", 1);
    private static readonly UnstoppableParty Party = new("ping.exe", 4321, new DateTimeOffset(2026, 12, 25, 1, 2, 3, TimeSpan.Zero));

    private static AdminResponse[] Service(string name) => name switch
    {
        "wrong" => [new(AdminResult.WrongPassword, "Wrong password")],
        "ack-then-done" => [new(AdminResult.Incomplete, "Acknowledgment needed", Detections: [Det(1, "M1")]), new(AdminResult.Done, "Acknowledged"), new(AdminResult.Done, "Finished")],
        "unstoppable" => [new(AdminResult.Incomplete, "Some are left", Unstoppable: [Party], UnstoppableMark: "U1", UnstoppableCount: 1), new(AdminResult.Done, "Finished")],
        "ack-list" => [new(AdminResult.BadRequest, "A number is needed", Detections: [Det(1, "M1")]), new(AdminResult.Done, "Acknowledged", Detections: [])],
        "ack-changed" => [new(AdminResult.BadRequest, "A number is needed", Detections: [Det(1, "M1")]), new(AdminResult.Refused, "The details changed", Detections: [Det(1, "M2")]), new(AdminResult.Done, "Acknowledged", Detections: [])],
        _ => [new(AdminResult.Done, "Finished")],
    };

    public static TheoryData<string, string, string[], string[], string[]> Confirmations() => new()
    {
        { "end", "done", ["終了"], [Pw], [AdminProtocol.TerminateKind] },
        { "unfreeze", "done", ["解凍"], [Pw], [AdminProtocol.UnfreezeKind] },
        { "menu_end", "done", [], ["End process", Pw], [AdminProtocol.TerminateKind] },
        { "menu_unfreeze", "done", [], ["False alarm: unfreeze", Pw], [AdminProtocol.UnfreezeKind] },
        { "wrong_password", "wrong", ["解凍"], [Pw], [AdminProtocol.UnfreezeKind] },
        { "ack_then_end", "ack-then-done", ["終了"], [Pw, "Continue"], [AdminProtocol.TerminateKind, AdminProtocol.AcknowledgeKind, AdminProtocol.TerminateKind] },
        { "ack_declined", "ack-then-done", ["解凍"], [Pw, "Don't continue"], [AdminProtocol.UnfreezeKind] },
        { "unfreezable", "unstoppable", ["終了"], [Pw, "Continue"], [AdminProtocol.TerminateKind, AdminProtocol.TerminateKind] },
        { "unfreezable_declined", "unstoppable", ["解凍"], [Pw, "Don't continue"], [AdminProtocol.UnfreezeKind] },
        { "acknowledge", "ack-list", ["残る危険を承知で進める"], [Pw, "Continue"], [AdminProtocol.AcknowledgeKind, AdminProtocol.AcknowledgeKind] },
        { "acknowledge_asked_again", "ack-changed", ["残る危険を承知で進める"], [Pw, "Continue", "Continue"], [AdminProtocol.AcknowledgeKind, AdminProtocol.AcknowledgeKind, AdminProtocol.AcknowledgeKind] },
        { "menu_acknowledge", "ack-list", [], ["Continue despite the remaining risk", Pw, "Don't continue"], [AdminProtocol.AcknowledgeKind] },
        { "add_folder", "done", ["場所を足す", @"C:\not\real"], [Pw], [AdminProtocol.AddPlaceKind] },
        { "remove_folder", "done", ["場所を外す", @"C:\not\real"], [Pw], [AdminProtocol.RemovePlaceKind] },
        { "set_password", "done", ["パスワード"], ["old-pw-0000", Pw, Pw], [AdminProtocol.SetPasswordKind] },
        { "set_password_mismatch", "done", ["パスワード"], ["old-pw-0000", Pw, "different-pw"], [] },
        { "window_reset", "done", ["照合の幅を戻す"], [Pw], [AdminProtocol.ResetAttributionSettingsKind] },
        { "window_change", "done", ["照合の幅を変える", "500", "500", "3000"], [Pw], [AdminProtocol.SetAttributionSettingsKind] },
        { "bad_words", "done", ["nonsense"], [], [] },
    };

    // The real flow through the window: every question, every button, the end.
    [Theory]
    [MemberData(nameof(Confirmations))]
    public void Every_confirmation_is_in_english_and_sends_what_the_button_says(string name, string service, string[] words, string[] answers, string[] sent) => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        var pipe = Names.Pipe();
        var seen = new List<AdminRequest>();
        var replies = Service(service);
        var server = new AdminPipeServer(pipe, r => { lock (seen) { seen.Add(r); return replies[Math.Min(seen.Count, replies.Length) - 1]; } }, false);
        server.Start();
        var options = ConfirmFlow.Parse([.. words, "--pipe-name", pipe]);
        var shell = new CanaryShell(ConfirmView.IsWarning(options) ? CanaryTone.Alert : CanaryTone.Normal);
        var view = new ConfirmView(shell, options, c => ConfirmFlow.RunAsync(options, c), TimeSpan.Zero);
        view.Start();
        for (int i = 0; i < answers.Length; i++)
        {
            Ui.Until(() => view.Current is not null || view.ExitCode is not null, "a question");
            Assert.Null(view.ExitCode);
            var ask = view.Current!;
            // the title and the button of the password say which of the two it is: a swap of end and unfreeze fails here
            if (Heads(options.Mode) is { } head && i == (words.Length == 0 ? 1 : 0)) Assert.Contains(head, Said(shell));
            if (ask.Kind == AskKind.Secret && sent.FirstOrDefault() is AdminProtocol.TerminateKind or AdminProtocol.UnfreezeKind)
                Assert.Equal(sent[0] == AdminProtocol.TerminateKind ? "End process" : "Unfreeze", ask.Action);
            Assert.False(ask.Text.TrimEnd().EndsWith(':'), ask.Text);
            var shown = Check(shell, $"confirm_{name}_{i + 1}");
            Assert.DoesNotContain("1 = ", shown);   // the numbered lines of the black window are the buttons here
            // no button leaves the picture (the four choices have long English words)
            Assert.All(Ui.All<Button>(shell.Footer), b => Assert.True(b.TransformToAncestor(shell).TransformBounds(new Rect(b.RenderSize)).Right <= shell.ActualWidth, Ui.NameOf(b)));
            if (view.Secret is { } field)
            {
                field.Password = answers[i];
                Ui.Click(shell.Footer!, ask.Action ?? "Next");
            }
            else Ui.Click(shell.Footer!, answers[i]);
        }
        Ui.Until(() => view.ExitCode is not null, "the end");
        Check(shell, $"confirm_{name}_end");
        Assert.Equal(sent, seen.Select(r => r.Kind));
        Assert.All(seen, r => Assert.Equal("en", r.Lang));
    });

    private static string? Heads(ConfirmMode? mode) => mode switch
    {
        ConfirmMode.Terminate => "Check the processes that will be ended",
        ConfirmMode.Unfreeze => "If it's a false alarm, unfreeze to let them run",
        ConfirmMode.Acknowledge => "Review the remaining risk, then answer",
        _ => null,
    };

    // The alert itself: who it is done to (from a status pipe of the test), then a list that changed meanwhile.
    [Theory]
    [InlineData("end", "終了", "Check the processes that will be ended", "End process", AdminProtocol.TerminateKind, "End all of these processes?", "Continue")]
    [InlineData("unfreeze", "解凍", "If it's a false alarm, unfreeze to let them run", "Unfreeze", AdminProtocol.UnfreezeKind, "Unfreeze all of these processes?", "Continue")]
    [InlineData("end_declined", "終了", "Check the processes that will be ended", "End process", AdminProtocol.TerminateKind, "End all of these processes?", "Don't continue")]
    [InlineData("unfreeze_declined", "解凍", "If it's a false alarm, unfreeze to let them run", "Unfreeze", AdminProtocol.UnfreezeKind, "Unfreeze all of these processes?", "Don't continue")]
    public void The_list_and_a_changed_list_are_in_english(string name, string word, string head, string action, string kind, string question, string answer) => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        var at = new DateTimeOffset(2026, 12, 28, 14, 7, 9, TimeSpan.Zero);
        StoppedParty P(int pid, bool only) => new("node.exe", pid, at, "主", true, null, null) { TerminateOnly = only };
        var status = new StatusResponse(default, ServiceCondition.Alert, default, [new PlaceStatus("p", PlaceState.P2Watching)], "t", at, [P(10, false), P(11, true)], StoppedTotals: new StoppedTotals(5, 5, 4, 3), PasswordSet: true);
        var seen = new List<AdminRequest>();
        var admin = Names.Pipe();
        var state = Names.Pipe();
        var server = new AdminPipeServer(admin, r =>
        {
            lock (seen) seen.Add(r);
            return seen.Count == 1
                ? new AdminResponse(AdminResult.Refused, "The list has changed") { Current = [new UnstoppableParty("g.exe", 7, at)], CurrentMore = 3 }
                : new AdminResponse(AdminResult.Done, "Finished");
        }, false);
        var states = new StatusPipeServer(state, () => status, restrictToLogonUsers: false);
        server.Start();
        states.Start();
        var options = ConfirmFlow.Parse([word, "--pipe-name", admin]);
        var shell = new CanaryShell(CanaryTone.Alert);
        var view = new ConfirmView(shell, options, c => ConfirmFlow.RunAsync(options, c, statusPipe: state), TimeSpan.Zero);
        view.Start();
        Ui.Until(() => view.Current is not null, "the password");
        var listed = Check(shell, "list_" + name);
        Assert.Contains(head, listed);
        Assert.Contains("node.exe", listed);
        Assert.Equal(action, view.Current!.Action);
        view.Secret!.Password = Pw;
        Ui.Click(shell.Footer!, action);
        Ui.Until(() => view.Current?.Kind == AskKind.YesNo, "the changed list");
        Assert.Contains(question, Check(shell, "list_" + name + "_changed"));
        Ui.Click(shell.Footer!, answer);
        Ui.Until(() => view.ExitCode is not null, "the end");
        Check(shell, "list_" + name + "_end");
        Assert.Equal(answer == "Continue" ? [kind, kind] : new[] { kind }, seen.Select(r => r.Kind));
        Assert.All(seen, r => Assert.Equal("en", r.Lang));
    });

    // The four choices: one row in Japanese (as before), two in English.
    [Theory]
    [InlineData(UiLanguage.Japanese, 2)]
    [InlineData(UiLanguage.English, 2)]
    public void The_four_choices_take_as_many_rows_as_their_words_need(UiLanguage language, int rows) => Ui.Sta(() =>
    {
        using var scope = Words.Use(language);
        var shell = new CanaryShell(CanaryTone.Alert);
        var view = new ConfirmView(shell, ConfirmFlow.Parse([]), c => Task.FromResult(c.ReadFreshLine(new FreshQuestion(FreshKind.Menu, "?")) is null ? 1 : 0), TimeSpan.Zero);
        view.Start();
        Ui.Until(() => view.Current is not null, "the menu");
        Offscreen.SaveShell(shell, Path.Combine(Shots, (language == UiLanguage.English ? "en_" : "") + "menu_rows.png"));
        var buttons = Ui.All<Button>(shell.Footer).ToList();
        output.WriteLine(language + " width: " + (buttons.Sum(b => b.ActualWidth) + 3 * Metrics.ButtonGap));
        Assert.Equal(rows, buttons.Select(b => b.TransformToAncestor(shell).Transform(new Point()).Y).Distinct().Count());
        view.Abandon();
        Ui.Until(() => view.ExitCode is not null, "the end");
    });

    // The ends the flow above does not reach here, giving up, and the two notices.
    [Theory]
    [InlineData("nothing_to_do", ConfirmFlow.NothingExitCode, "Nothing was done")]
    [InlineData("held", ConfirmFlow.HeldExitCode, "targeted for freezing")]
    [InlineData("could_not", 2, "Restart your PC")]
    [InlineData("done", 0, "Cleanup finished")]
    public void Every_end_is_in_english(string name, int code, string words) => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        var shell = new CanaryShell(CanaryTone.Alert);
        var view = new ConfirmView(shell, ConfirmFlow.Parse(["終了"]), _ => Task.FromResult(code), TimeSpan.Zero);
        view.Start();
        Ui.Until(() => view.ExitCode is not null, "the end");
        Assert.Contains(words, Check(shell, "confirm_end_" + name));
    });

    [Fact]
    public void Giving_up_a_failure_and_the_two_notices_are_in_english() => Ui.Sta(() =>
    {
        using var english = Words.Use(UiLanguage.English);
        var shell = new CanaryShell(CanaryTone.Alert);
        var view = new ConfirmView(shell, ConfirmFlow.Parse(["解凍"]), c => Task.FromResult(c.ReadSecret(Words.T("パスワード: ")) is null ? 1 : 0), TimeSpan.Zero);
        view.Start();
        Ui.Until(() => view.Current is not null, "a question");
        Ui.Click(shell.Footer!, "Cancel");
        Ui.Until(() => view.ExitCode is not null, "giving up");
        Assert.Contains("Canceled. Nothing was changed", Check(shell, "confirm_gave_up"));

        var broken = new CanaryShell(CanaryTone.Alert);
        var failed = new ConfirmView(broken, ConfirmFlow.Parse(["終了"]), _ => throw new InvalidOperationException(), TimeSpan.Zero);
        failed.Start();
        Ui.Until(() => failed.ExitCode is not null, "the failure");
        Assert.Contains("Something went wrong partway (InvalidOperationException)", Check(broken, "confirm_failed"));

        var plain = new CanaryShell();
        NotElevatedView.Fill(plain, () => { });
        Assert.Contains("Administrator permission required", Check(plain, "not_elevated"));

        var setup = new CanaryShell();
        NotElevatedView.Fill(setup, Glyph.Gear, SetupRunning.Title, SetupRunning.Words, () => { });
        Assert.Contains("The installer is running", Check(setup, "installer_running"));
    });
}
