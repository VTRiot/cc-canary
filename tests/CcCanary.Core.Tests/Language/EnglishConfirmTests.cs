using System.Text.RegularExpressions;
using CcCanary.Core.Confirm;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Language;

// 1.6.0 stage 3a: the last check before "end" / "unfreeze" / "acknowledge", in English. Both pipes are stand-ins of the test.
[Collection("PipeTiming")]
public class EnglishConfirmTests
{
    private sealed class Screen(string? menu, string?[] answers, string?[]? secrets) : IConfirmConsole
    {
        public readonly List<string> Log = [];
        private int _asked, _typed;
        public void WriteLine(string text) => Log.Add(text);
        public string? ReadLine(string prompt) => null;
        public string? ReadSecret(string prompt) => ReadSecret(prompt, "");
        public string? ReadSecret(string prompt, string action)
        {
            Log.Add("SECRET " + prompt + "|" + action);
            return secrets is null ? "typed-secret-for-english-test" : secrets[_typed++];
        }
        public string? ReadFreshLine(FreshQuestion question)
        {
            Log.Add("ASK " + question.Prompt);
            if (question.Kind == FreshKind.Menu) return menu;
            return answers.Length == 0 ? "y" : answers[Math.Min(_asked++, answers.Length - 1)];
        }
    }

    private static readonly DateTimeOffset At = new(2026, 12, 28, 14, 7, 9, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 28, 14, 7, 9)));
    private static StoppedParty P(int pid, bool only = false, string? resolution = null) => new("p.exe", pid, At, "主", true, null, resolution) { TerminateOnly = only };
    private static StatusResponse Status(ServiceCondition condition, StoppedParty[]? rows = null, StoppedTotals? totals = null, bool passwordSet = true) =>
        new(default, condition, default, [new PlaceStatus("p", PlaceState.P2Watching)], "v", At, rows, StoppedTotals: totals, PasswordSet: passwordSet);

    private static AdminResponse Answer(AdminResult result) => new(result, "msg");
    private static DetectionAckInfo Det(int id, string reasons = "主が分からない", int parties = 1, int notStopped = 0) => new(id, "m" + id, reasons, parties, notStopped);

    private sealed record Case(string[] Words)
    {
        public string? Menu { get; init; }
        public string?[] Lines { get; init; } = [];
        public string?[]? Secrets { get; init; }
        public StatusResponse? Status { get; init; }
        public Func<AdminRequest, int, AdminResponse>? Serve { get; init; }
        public string? Pipe { get; init; }
        public ElevationVerdict? Elevation { get; init; }
        public ConfirmOptions? Options { get; init; }
    }

    private static Case Served(string[] words, params AdminResponse[] answers) => new(words) { Serve = (_, n) => answers[Math.Min(n, answers.Length) - 1] };

    // The caller opens the language: Parse and the flow both run inside it.
    private static async Task<(int Code, List<string> Log)> Run(Case c)
    {
        string id = Guid.NewGuid().ToString("N"), admin = c.Pipe ?? "CcCanaryEnglishAdmin." + id, state = "CcCanaryEnglishState." + id;
        int n = 0;
        await using var a = new AdminPipeServer(admin, r => c.Serve!(r, Interlocked.Increment(ref n)), false);
        if (c.Serve is not null) a.Start();
        await using var s = new StatusPipeServer(state, () => c.Status!, restrictToLogonUsers: false);
        if (c.Status is not null) s.Start();
        var screen = new Screen(c.Menu, c.Lines, c.Secrets);
        var options = c.Options ?? ConfirmFlow.Parse([.. c.Words, "--pipe-name", admin]);
        int code = await ConfirmFlow.RunAsync(options, screen, readElevation: c.Elevation is { } v ? () => v : null, statusPipe: state);
        return (code, screen.Log);
    }

    private static Case Named(string word, params string?[] lines) => new([word])
    {
        // an end never reports "unfrozen" and the other way round
        Status = Status(ServiceCondition.Alert, [P(10), P(11, only: true)], new StoppedTotals(5, 5, 4, 3)),
        Lines = lines,
        Serve = (r, _) => r.Kind == AdminProtocol.AcknowledgeKind ? Answer(AdminResult.Done) : Answer(AdminResult.Done) with
        {
            Settled = [.. new[] { r.Kind == AdminProtocol.TerminateKind ? SettledHow.Terminated : SettledHow.Unfrozen, SettledHow.Gone, SettledHow.LeftRunning, SettledHow.Unconfirmed }.Select((how, i) => new SettledParty("p.exe", 20 + i, At, how))],
            SettledMore = 2,
        },
    };

    // A changed list (asked), then an acknowledgement, then a list that cannot be stopped, then done.
    private static Case Chain(string word, params string?[] lines)
    {
        var party = new UnstoppableParty("g.exe", 7, At);
        AdminResponse[] ends =
        [
            Answer(AdminResult.Refused) with { Current = [party], CurrentMore = 3 },
            Answer(AdminResult.Incomplete) with { Detections = [Det(1)] },
            Answer(AdminResult.Incomplete) with { Unstoppable = [party], UnstoppableMark = "u", UnstoppableCount = 1 },
            Answer(AdminResult.Done),
        ];
        int next = 0;
        return new([word]) { Lines = lines, Status = Status(ServiceCondition.Alert, [P(10)]), Serve = (r, _) => r.Kind == AdminProtocol.AcknowledgeKind ? Answer(AdminResult.Done) : ends[Math.Min(next++, ends.Length - 1)] };
    }

    private static List<Case> Cases()
    {
        var refused = new AdminResponse(AdminResult.Refused, "msg") { Current = [new UnstoppableParty("g.exe", 7, At)] };
        var listed = new AdminResponse(AdminResult.Incomplete, "msg") { Unstoppable = [new UnstoppableParty("g.exe", 7, At)], UnstoppableMark = "u", UnstoppableCount = 1 };
        var all = new List<Case>
        {
            new([]) { Menu = "9" },
            new([]) { Menu = "3", Secrets = [""] },
            new(["状態"]),
            new(["状態"]) { Status = Status(ServiceCondition.Alert, [P(1)]) },
            new(["状態"]) { Status = Status(ServiceCondition.Watching) },
            new(["x"]),
            new(["場所を足す"]),
            new(["照合の幅を変える", "1"]),
            new(["場所を足す"]) { Options = new(ConfirmMode.AddPlace, "unused", true, null) },
            new(["照合の幅を変える"]) { Options = new(ConfirmMode.SetAttribution, "unused", true, null, Before: 1, After: 1, Deadline: 1) },
            Chain("終了"), Chain("解凍"), Chain("終了", "n"), Chain("解凍", "n"),
            Chain("終了", "y", "n"), Chain("終了", "y", "y", "n"),
            Served(["パスワード"], Answer(AdminResult.Done)) with { Status = Status(ServiceCondition.Watching, passwordSet: false), Elevation = ElevationVerdict.NoPrompt },
            Served(["パスワード"], Answer(AdminResult.Done)) with { Status = Status(ServiceCondition.Watching) },
            new(["パスワード"]) { Status = Status(ServiceCondition.Watching), Secrets = ["a", "b", "c"] },
            Served(["照合の幅を戻す"], Answer(AdminResult.Done)),
            new(["照合の幅を戻す"]) { Secrets = [""] },
            Served(["照合の幅を変える", "1000", "200", "3000"], Answer(AdminResult.Done)),
            new(["照合の幅を変える", "1000", "200", "3000"]) { Secrets = [""] },
            new(["残る危険を承知で進める"]) { Pipe = "CcCanaryUntrusted." + Guid.NewGuid().ToString("N"), Serve = (_, _) => Answer(AdminResult.Done) },
            new(["残る危険を承知で進める"]),   // no service
            Served(["残る危険を承知で進める"], Answer(AdminResult.WrongPassword)),
            Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest)),
            Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1), Det(2, "主が分からない、主が終わっていて元も分からない、見えていない通知がある、止めきれなかった相手が居る", 4, 2)] }, Answer(AdminResult.Done)),
            Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1)] }) with { Lines = ["n"] },
            // the mark moves every time
            Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1)] }, Answer(AdminResult.Refused) with { Detections = [Det(1)] }),
            // never ends
            Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1)] }, Answer(AdminResult.Done) with { Detections = [Det(1)] }),
            Served(["終了"], refused),
            Served(["解凍"], listed),
        };
        foreach (var word in new[] { "終了", "解凍" })
        {
            all.Add(Named(word));
            all.Add(Served([word], Answer(AdminResult.Done)));   // the state cannot be read
            all.Add(new([word]) { Status = Status(ServiceCondition.Watching, [P(5, resolution: StoppedParty.ResolvedTerminated)]) });
            all.Add(new([word]) { Status = Status(ServiceCondition.Alert, []), Secrets = [""] });
        }
        return all;
    }

    [Fact]
    public async Task End_every_sentence_says_end()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("終了"));
        Assert.Equal(0, code);
        Assert.Equal([
            "The following processes will be ended",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "msg",
            "The following processes will be ended",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK End all of these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
            "Before the decoys can be placed again, some detections need your acknowledgment.",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "Acknowledged. Sending the same operation again.",
            "msg",
            "CC Canary can't freeze the following processes, and can't confirm that they are gone (total: 1).",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "If you continue, these processes are left as they are and cleanup goes on.",
            "ASK Continue without freezing these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "unfr(eeze|ozen)", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Unfreeze_every_sentence_says_unfreeze()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("解凍"));
        Assert.Equal(0, code);
        Assert.Equal([
            "The following processes will be unfrozen",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |Unfreeze",
            "msg",
            "The following processes will be unfrozen",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK Unfreeze all of these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
            "Before the decoys can be placed again, some detections need your acknowledgment.",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "Acknowledged. Sending the same operation again.",
            "msg",
            "CC Canary can't freeze the following processes, and can't confirm that they are gone (total: 1).",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "If you continue, these processes are left as they are and cleanup goes on.",
            "ASK Continue without freezing these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\bend(ed)?\b", RegexOptions.IgnoreCase) && !l.Contains("you can still end it"));
    }

    [Fact]
    public async Task End_names_what_it_ended()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Named("終了"));
        Assert.Equal(0, code);
        Assert.Equal([
            "The following processes will be ended",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "  p.exe (PID 11, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "  p.exe (PID 20, started 12/28 14:07:09): ended",
            "  p.exe (PID 21, started 12/28 14:07:09): already gone",
            "  p.exe (PID 22, started 12/28 14:07:09): continued without freezing",
            "  p.exe (PID 23, started 12/28 14:07:09): could not confirm that it ended",
            "  2 more",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "unfr(eeze|ozen)", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Unfreeze_names_what_it_unfroze()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Named("解凍"));
        Assert.Equal(0, code);
        Assert.Equal([
            "The following processes will be unfrozen",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "  p.exe (PID 11, started 12/28 14:07:09) - can't unfreeze because the service restarted (you can still end it)",
            "  3 more (processes not shown here are included too)",
            "Enter your password to continue.",
            "SECRET Password: |Unfreeze",
            "  p.exe (PID 20, started 12/28 14:07:09): unfrozen",
            "  p.exe (PID 21, started 12/28 14:07:09): already gone",
            "  p.exe (PID 22, started 12/28 14:07:09): continued without freezing",
            "  p.exe (PID 23, started 12/28 14:07:09): could not confirm that it was unfrozen",
            "  2 more",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\bend(ed)?\b", RegexOptions.IgnoreCase) && !l.Contains("you can still end it"));
    }

    [Fact]
    public async Task End_stopped_at_the_changed_list()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("終了", "n"));
        Assert.Equal(6, code);
        Assert.Equal([
            "The following processes will be ended",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "msg",
            "The following processes will be ended",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK End all of these processes? (y or yes = continue, any other key = don't continue): ",
            "Nothing was ended here.",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "unfr(eeze|ozen)", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Unfreeze_stopped_at_the_changed_list()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("解凍", "n"));
        Assert.Equal(6, code);
        Assert.Equal([
            "The following processes will be unfrozen",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |Unfreeze",
            "msg",
            "The following processes will be unfrozen",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK Unfreeze all of these processes? (y or yes = continue, any other key = don't continue): ",
            "Nothing was unfrozen here.",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\bend(ed)?\b", RegexOptions.IgnoreCase) && !l.Contains("you can still end it"));
    }

    [Fact]
    public async Task End_with_the_state_unreadable()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["終了"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Couldn't read the list of processes. If you continue, every targeted process will be ended.",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "unfr(eeze|ozen)", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Unfreeze_with_the_state_unreadable()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["解凍"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Couldn't read the list of processes. If you continue, every targeted process will be unfrozen.",
            "Enter your password to continue.",
            "SECRET Password: |Unfreeze",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\bend(ed)?\b", RegexOptions.IgnoreCase) && !l.Contains("you can still end it"));
    }

    [Fact]
    public async Task End_with_nothing_listed()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["終了"]) { Status = Status(ServiceCondition.Alert, []), Secrets = [""] });
        Assert.Equal(1, code);
        Assert.Equal([
            "There are no processes to end. The decoys will be placed again.",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "The password is empty. Nothing was done.",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "unfr(eeze|ozen)", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Unfreeze_with_nothing_listed()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["解凍"]) { Status = Status(ServiceCondition.Alert, []), Secrets = [""] });
        Assert.Equal(1, code);
        Assert.Equal([
            "There are no processes to unfreeze. The decoys will be placed again.",
            "Enter your password to continue.",
            "SECRET Password: |Unfreeze",
            "The password is empty. Nothing was done.",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\bend(ed)?\b", RegexOptions.IgnoreCase) && !l.Contains("you can still end it"));
    }

    [Fact]
    public async Task The_menu_1_is_end_and_2_is_unfreeze()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new([]) { Menu = "9" });
        Assert.Equal(1, code);
        Assert.Equal([
            "How do you want to clean up after the detection? (Targeted processes, and detections that need acknowledgment.)",
            "  1 = End process",
            "  2 = False alarm: unfreeze",
            "  3 = Continue despite the remaining risk (review detections that need acknowledgment, then choose)",
            "ASK Number (any other key to quit): ",
            "Nothing was done.",
        ], log);
    }

    [Fact]
    public async Task Check_without_the_service()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["状態"]));
        Assert.Equal(2, code);
        Assert.Equal([
            "Can't read the status from the service.",
        ], log);
    }

    [Fact]
    public async Task Check_with_a_held_process()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["状態"]) { Status = Status(ServiceCondition.Alert, [P(1)]) });
        Assert.Equal(5, code);
        Assert.Equal([
            "Some processes are still targeted by a freeze. First, open \"Detection alert\" from the tray and choose \"End process\" or \"False alarm: unfreeze\". If you reinstall or uninstall now, you will no longer be able to unfreeze them.",
        ], log);
    }

    [Fact]
    public async Task Check_with_nothing_held()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["状態"]) { Status = Status(ServiceCondition.Watching) });
        Assert.Equal(0, code);
        Assert.Equal([
            "No processes are targeted by a freeze.",
        ], log);
    }

    [Fact]
    public async Task An_unknown_argument()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["x"]));
        Assert.Equal(3, code);
        Assert.Equal([
            "Unknown argument: x (use: terminate / unfreeze / set-password / add-place <folder> / remove-place <folder> / set-attribution <before> <after> <deadline> / reset-attribution / acknowledge)",
        ], log);
    }

    [Fact]
    public async Task A_place_without_a_folder()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["場所を足す"]));
        Assert.Equal(3, code);
        Assert.Equal([
            "Add a folder after add-place",
        ], log);
    }

    [Fact]
    public async Task A_time_window_with_one_value()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["照合の幅を変える", "1"]));
        Assert.Equal(3, code);
        Assert.Equal([
            "Add the window before, window after and deadline (in ms) after set-attribution",
        ], log);
    }

    [Fact]
    public async Task No_folder_given()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["場所を足す"]) { Options = new(ConfirmMode.AddPlace, "unused", true, null) });
        Assert.Equal(3, code);
        Assert.Equal([
            "No folder was specified. Nothing was done.",
        ], log);
    }

    [Fact]
    public async Task A_time_window_out_of_range()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["照合の幅を変える"]) { Options = new(ConfirmMode.SetAttribution, "unused", true, null, Before: 1, After: 1, Deadline: 1) });
        Assert.Equal(3, code);
        Assert.Equal([
            "Enter whole numbers: window before must be 100–10000 ms (entered: 1); deadline must be 500–10000 ms (entered: 1). Nothing was done.",
        ], log);
    }

    [Fact]
    public async Task A_declined_acknowledgement()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("終了", "y", "n"));
        Assert.Equal(1, code);
        Assert.Equal([
            "The following processes will be ended",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "msg",
            "The following processes will be ended",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK End all of these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
            "Before the decoys can be placed again, some detections need your acknowledgment.",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "The decoys can't be placed again until you acknowledge the detections.",
        ], log);
    }

    [Fact]
    public async Task A_declined_list_that_cannot_be_stopped()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Chain("終了", "y", "y", "n"));
        Assert.Equal(1, code);
        Assert.Equal([
            "The following processes will be ended",
            "  p.exe (PID 10, started 12/28 14:07:09)",
            "Enter your password to continue.",
            "SECRET Password: |End process",
            "msg",
            "The following processes will be ended",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "  3 more (processes not shown here are included too)",
            "ASK End all of these processes? (y or yes = continue, any other key = don't continue): ",
            "msg",
            "Before the decoys can be placed again, some detections need your acknowledgment.",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "Acknowledged. Sending the same operation again.",
            "msg",
            "CC Canary can't freeze the following processes, and can't confirm that they are gone (total: 1).",
            "  g.exe (PID 7, started 12/28 14:07:09)",
            "If you continue, these processes are left as they are and cleanup goes on.",
            "ASK Continue without freezing these processes? (y or yes = continue, any other key = don't continue): ",
            "You haven't agreed to continue without freezing some processes, so the decoys can't be placed again.",
        ], log);
    }

    [Fact]
    public async Task The_first_password()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["パスワード"], Answer(AdminResult.Done)) with { Status = Status(ServiceCondition.Watching, passwordSet: false), Elevation = ElevationVerdict.NoPrompt });
        Assert.Equal(0, code);
        Assert.Equal([
            "UAC prompts are turned off. On this PC, an AI with administrator rights could stop CC Canary and delete files.",
            "To fix this, open \"Change User Account Control settings\" in Windows and choose a level that shows a prompt.",
            "Set your first password. You will need it to end processes, unfreeze them, and add folders.",
            "SECRET Password to set: |",
            "SECRET Password to set (again): |",
            "msg",
        ], log);
    }

    [Fact]
    public async Task A_new_password()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["パスワード"], Answer(AdminResult.Done)) with { Status = Status(ServiceCondition.Watching) });
        Assert.Equal(0, code);
        Assert.Equal([
            "Change the password (if none is set yet, leave the current password empty and press Enter).",
            "SECRET Current password: |",
            "SECRET New password: |",
            "SECRET New password (again): |",
            "msg",
        ], log);
    }

    [Fact]
    public async Task Two_entries_that_differ()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(new(["パスワード"]) { Status = Status(ServiceCondition.Watching), Secrets = ["a", "b", "c"] });
        Assert.Equal(1, code);
        Assert.Equal([
            "Change the password (if none is set yet, leave the current password empty and press Enter).",
            "SECRET Current password: |",
            "SECRET New password: |",
            "SECRET New password (again): |",
            "The password is empty or the two entries don't match. Nothing was done.",
        ], log);
    }

    [Fact]
    public async Task The_time_window_back_to_default()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["照合の幅を戻す"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Resetting the matching time window (Default: before 2000 ms, after 100 ms, deadline 3000 ms). Enter your password to continue.",
            "SECRET Password: |",
            "msg",
        ], log);
    }

    [Fact]
    public async Task A_new_time_window()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["照合の幅を変える", "1000", "200", "3000"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Changing the matching time window: before 1000 ms, after 200 ms, deadline 3000 ms. Applies from the next time a decoy is triggered. Enter your password to continue.",
            "SECRET Password: |",
            "msg",
        ], log);
    }

    [Fact]
    public async Task No_acknowledgement_waits()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Review the detections that need acknowledgment and choose whether to acknowledge them. Acknowledging means you accept going on while a risk remains (for example, the process that touched the decoy is unknown, or a process could not be frozen). Enter your password to continue.",
            "SECRET Password: |",
            "No detections need acknowledgment right now.",
        ], log);
    }

    [Fact]
    public async Task Acknowledging_two_detections()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1), Det(2, "主が分からない、主が終わっていて元も分からない、見えていない通知がある、止めきれなかった相手が居る", 4, 2)] }, Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            "Review the detections that need acknowledgment and choose whether to acknowledge them. Acknowledging means you accept going on while a risk remains (for example, the process that touched the decoy is unknown, or a process could not be frozen). Enter your password to continue.",
            "SECRET Password: |",
            "2 detections need acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 2: the process that touched the decoy has not been identified, or it is not known what started the process that touched the decoy, or some notifications were missed, and also at least 2 processes could not be frozen (targeted processes: 4, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "Acknowledged. To place the decoys again, run \"End process\" or \"Unfreeze\" again.",
        ], log);
    }

    [Fact]
    public async Task Not_acknowledging()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1)] }) with { Lines = ["n"] });
        Assert.Equal(1, code);
        Assert.Equal([
            "Review the detections that need acknowledgment and choose whether to acknowledge them. Acknowledging means you accept going on while a risk remains (for example, the process that touched the decoy is unknown, or a process could not be frozen). Enter your password to continue.",
            "SECRET Password: |",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "Some detections were not acknowledged. The decoys can't be placed again until you acknowledge them.",
        ], log);
    }

    [Fact]
    public async Task A_detection_that_keeps_changing()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["残る危険を承知で進める"], Answer(AdminResult.BadRequest) with { Detections = [Det(1)] }, Answer(AdminResult.Refused) with { Detections = [Det(1)] }));
        Assert.Equal(1, code);
        Assert.Equal([
            "Review the detections that need acknowledgment and choose whether to acknowledge them. Acknowledging means you accept going on while a risk remains (for example, the process that touched the decoy is unknown, or a process could not be frozen). Enter your password to continue.",
            "SECRET Password: |",
            "1 detection needs acknowledgment.",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "  Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "This changed after you saw it. New details: Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "msg",
            "This changed after you saw it. New details: Detection 1: the process that touched the decoy has not been identified (targeted processes: 1, including any whose freeze was not confirmed)",
            "ASK Acknowledge detection 1 and continue? (y or yes = acknowledge, any other key = don't acknowledge): ",
            "Detection 1 keeps changing each time you check it, so this stops here. Check the status, then try again.",
        ], log);
    }

    [Fact]
    public async Task Adding_a_folder_says_add()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["場所を足す", @"C:\Data"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            @"Adding a protected folder: C:\Data (decoys will be placed and watching starts). Enter your password to continue.",
            "SECRET Password: |",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, "remov", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task Removing_a_folder_says_remove()
    {
        using var _ = Words.Use(UiLanguage.English);
        var (code, log) = await Run(Served(["場所を外す", @"C:\Data"], Answer(AdminResult.Done)));
        Assert.Equal(0, code);
        Assert.Equal([
            @"Removing a protected folder: C:\Data (only CC Canary decoys that match its records are removed; no other files are touched). Enter your password to continue.",
            "SECRET Password: |",
            "msg",
        ], log);
        Assert.DoesNotContain(log, l => Regex.IsMatch(l, @"\badd", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task The_folder_sentences_in_Japanese_are_those_of_before()
    {
        var (_, add) = await Run(Served(["場所を足す", @"C:\Data"], Answer(AdminResult.Done)));
        Assert.Equal(@"守る場所に足します: C:\Data（囮を置いて見張りを始めます）。続けるにはパスワードを入れてください。", add[0]);
        var (_, remove) = await Run(Served(["場所を外す", @"C:\Data"], Answer(AdminResult.Done)));
        Assert.Equal(@"守る場所から外します: C:\Data（控えと一致した、CC Canary の囮だけを片付けます。ほかのファイルには触りません）。続けるにはパスワードを入れてください。", remove[0]);
    }

    [Fact]
    public void Removing_without_a_folder()
    {
        using var _ = Words.Use(UiLanguage.English);
        Assert.Equal("Add a folder after remove-place", ConfirmFlow.Parse(["場所を外す"]).Error);
    }

    [Fact]
    public async Task No_Japanese_is_left_in_any_case()
    {
        using var _ = Words.Use(UiLanguage.English);
        var said = new List<string> { ConfirmFlow.NothingWords, ConfirmFlow.HeldWords, ConfirmClosing.Message, ConfirmFlow.CannotDiscardWords, PipeOwner.UntrustedWords };
        foreach (var c in Cases()) said.AddRange((await Run(c)).Log);
        Assert.All(said, l => Assert.False(Guards.IsJapanese(l), l));
        // the sentences that only the long loops and a missing service reach
        foreach (string sentence in new[]
        {
            "Can't connect to the CC Canary service (it is stopped, or this window doesn't have permission).",
            "Nothing was sent, because the other end may not be the real CC Canary. Restart your PC, then open this again.",
            "There were too many acknowledgment questions, so this stops here. Check the status, then try again.",
            "The list had to be checked too many times, so this stops here. What the answers above reported as done stays done. Run the same operation again to continue with the rest.",
            "The list has changed, or there is more.",
            "Press Enter to close.",
            "Input typed earlier can't be discarded, so your answer can't be accepted.",
        })
            Assert.Contains(sentence, said);
    }

    // The reasons are joined into one phrase that another sentence embeds.
    [Fact]
    public void The_reasons_read_as_one_phrase()
    {
        using var _ = Words.Use(UiLanguage.English);
        Assert.Equal("because the process that touched the decoy has not been identified", AckWording.Because([Det(1, "")]));
        Assert.Equal("because some notifications were missed", AckWording.Because([Det(1, "見えていない通知がある")]));
        Assert.Equal("because the process that touched the decoy has not been identified, or it is not known what started the process that touched the decoy, and also at least 1 process could not be frozen",
            AckWording.Because([Det(1, "主が分からない", notStopped: 0), Det(2, "主が終わっていて元も分からない、止めきれなかった相手が居る")]));
        Assert.Equal("Detection 7: at least 1 process could not be frozen (targeted processes: 1, including any whose freeze was not confirmed). Processes that could not be frozen may still be running. If files keep disappearing, close the AI tools and terminals you are using, or restart your PC",
            AckWording.Line(Det(7, "止めきれなかった相手が居る")));
    }

    // A usage error names only words that are taken.
    [Fact]
    public void The_words_a_usage_error_names_are_accepted()
    {
        using var _ = Words.Use(UiLanguage.English);
        string said = ConfirmFlow.Parse(["x"]).Error!;
        var words = Regex.Matches(said[said.IndexOf("(use: ", StringComparison.Ordinal)..], @"(?<=\(use: |/ )[a-z-]+").Select(m => m.Value).ToList();
        Assert.Equal(8, words.Count);
        Assert.All(words, w => Assert.Null(ConfirmFlow.Parse(w.EndsWith("-place") ? [w, "f"] : w == "set-attribution" ? [w, "1000", "200", "3000"] : [w]).Error));
    }

    // The name the product gives to the WSL relay is a mark in the answer: only what is shown is translated (a real process name never).
    [Fact]
    public void The_relay_of_wsl_is_named_in_english_in_the_list_that_cannot_be_frozen()
    {
        var at = new DateTimeOffset(2026, 12, 25, 1, 2, 3, TimeSpan.Zero);
        using var english = Words.Use(UiLanguage.English);
        Assert.StartsWith("  WSL relay (DllHost.exe) (PID 7, started ", ConfirmFlow.UnstoppableLine(new(CcCanary.Core.Attribution.WslRelay.ShownName, 7, at)));
        Assert.StartsWith("  ping.exe (PID 7, started ", ConfirmFlow.UnstoppableLine(new("ping.exe", 7, at)));
    }
}
