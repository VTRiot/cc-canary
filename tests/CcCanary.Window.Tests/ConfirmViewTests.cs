using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Ui;

namespace CcCanary.Setup.Tests;

public class ConfirmViewTests
{
    private const string Pw = "test-pw-5678";
    private const string Yes = "y", No = "";

    // The black window's side: the same answers, typed.
    private sealed class Typed(Queue<string> answers) : IConfirmConsole
    {
        public readonly List<string> Said = [];
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) => answers.Count > 0 ? answers.Dequeue() : null;
        public string? ReadSecret(string prompt) => ReadLine(prompt);
    }

    private static DetectionAckInfo Det(int id, string mark) => new(id, mark, "主が分からない", 1);
    private static readonly UnstoppableParty Party = new("ping.exe", 4321, new DateTimeOffset(2026, 12, 25, 1, 2, 3, TimeSpan.Zero));

    // A stand-in for the service, made new for each run: the n-th request gets the n-th answer (the last one repeats).
    private static readonly Dictionary<string, AdminResponse[]> Services = new()
    {
        ["done"] = [new(AdminResult.Done, "済みました")],
        ["wrong"] = [new(AdminResult.WrongPassword, "パスワードが違います")],
        ["locked"] = [new(AdminResult.Locked, "あと 30 秒待ってください", WaitSeconds: 30)],
        ["refused"] = [new(AdminResult.Refused, "そのフォルダは守れません")],
        ["ack-then-done"] =
        [
            new(AdminResult.Incomplete, "承知が要ります", Detections: [Det(1, "M1")]),
            new(AdminResult.Done, "承知を書きました"),
            new(AdminResult.Done, "済みました"),
        ],
        ["unstoppable"] =
        [
            new(AdminResult.Incomplete, "残りがあります", Unstoppable: [Party], UnstoppableMark: "U1", UnstoppableCount: 1),
            new(AdminResult.Done, "済みました"),
        ],
        ["ack-list"] =
        [
            new(AdminResult.BadRequest, "番号が要ります", Detections: [Det(1, "M1"), Det(2, "N1")]),
            new(AdminResult.Refused, "分類が変わっています", Detections: [Det(1, "M2"), Det(2, "N1")]),
            new(AdminResult.Done, "承知を書きました", Detections: [Det(2, "N1")]),
        ],
    };

    public static TheoryData<string, string[], string[], int> Paths => new()
    {
        { "done", ["終了"], [Pw], 0 },
        { "done", ["解凍"], [Pw], 0 },
        { "done", [], ["1", Pw], 0 },
        { "done", [], ["2", Pw], 0 },
        { "wrong", ["終了"], [Pw], 1 },
        { "locked", ["解凍"], [Pw], 1 },
        { "done", ["場所を足す", @"C:\not\real"], [Pw], 0 },
        { "refused", ["場所を外す", @"C:\not\real"], [Pw], 1 },
        { "done", ["パスワード"], ["old-pw-0000", Pw, Pw], 0 },
        { "done", ["パスワード"], ["old-pw-0000", Pw, "different-pw"], 1 },
        { "done", ["照合の幅を戻す"], [Pw], 0 },
        { "done", ["照合の幅を変える", "500", "500", "3000"], [Pw], 0 },
        { "ack-then-done", ["終了"], [Pw, Yes], 0 },
        { "ack-then-done", ["解凍"], [Pw, No], 1 },
        { "unstoppable", ["終了"], [Pw, Yes], 0 },
        { "unstoppable", ["解凍"], [Pw, No], 1 },
        { "ack-list", ["残る危険を承知で進める"], [Pw, Yes, Yes, No], 1 },
        { "ack-list", [], ["3", Pw, No, No], 1 },
    };

    private static (string Name, List<AdminRequest> Seen, AdminPipeServer Server) Serve(string service)
    {
        var name = Names.Pipe();
        var seen = new List<AdminRequest>();
        var answers = Services[service];
        var server = new AdminPipeServer(name, r => { lock (seen) { seen.Add(r); return answers[Math.Min(seen.Count, answers.Length) - 1]; } }, false);
        server.Start();
        return (name, seen, server);
    }

    private static ConfirmView View(CanaryShell shell, string[] args, string pipe, TimeSpan? arm = null)
    {
        var options = ConfirmFlow.Parse([.. args, "--pipe-name", pipe]);
        var view = new ConfirmView(shell, options, c => ConfirmFlow.RunAsync(options, c), arm ?? TimeSpan.Zero);
        view.Start();
        return view;
    }

    private static void Press(CanaryShell shell, ConfirmView view, string answer)
    {
        var ask = view.Current!;
        switch (ask.Kind)
        {
            case AskKind.Secret:
                view.Secret!.Password = answer;
                Ui.Click(shell.Footer!, ask.Action ?? "次へ");
                break;
            case AskKind.YesNo:
                Ui.Click(shell.Footer!, answer == Yes ? "進める" : "進めない");
                break;
            default:
                Ui.Click(shell.Footer!, answer switch { "1" => "終了する", "2" => "誤報なのでフリーズを解除する", _ => "残る危険を承知で進める" });
                break;
        }
    }

    [Fact]
    public void The_four_choices_fit_the_smallest_window() => Ui.Sta(() =>
    {
        var window = Serve("done");
        var shell = new CanaryShell();
        var view = View(shell, [], window.Name);
        Ui.Until(() => view.Current is not null || view.ExitCode is not null, "a question");
        Assert.Contains(Ui.All<Button>(shell.Footer), b => Ui.NameOf(b) == "誤報なのでフリーズを解除する");
        ButtonsFit(shell, 4);
    });

    // The buttons at the window's smallest size: all inside it, none cut, none over another.
    private static void ButtonsFit(CanaryShell shell, int count)
    {
        double w = Metrics.DesignWidth * shell.ContentScale, h = Metrics.DesignHeight * shell.ContentScale;
        shell.Measure(new Size(w, h));
        shell.Arrange(new Rect(0, 0, w, h));
        shell.UpdateLayout();
        var buttons = Ui.All<Button>(shell.Footer).ToList();
        Assert.Equal(count, buttons.Count);
        var places = buttons.Select(b => b.TransformToAncestor(shell).TransformBounds(new Rect(b.RenderSize))).ToList();
        foreach (var (b, r) in buttons.Zip(places))
        {
            Assert.True(r.Width > 0 && r.Left >= 0 && r.Top >= 0 && r.Right <= w + 0.5 && r.Bottom <= h + 0.5, "outside: " + r);
            Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(b));
            b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(b.DesiredSize.Width - b.Margin.Left - b.Margin.Right <= r.Width / shell.ContentScale + 0.5, "cut: " + b.DesiredSize.Width + " in " + r.Width);
            b.InvalidateMeasure();
        }
        for (int i = 0; i < places.Count; i++)
            for (int j = i + 1; j < places.Count; j++)
            {
                var both = Rect.Intersect(places[i], places[j]);
                Assert.True(both.IsEmpty || both.Width < 0.5 || both.Height < 0.5, "over one another: " + places[i] + " / " + places[j]);
            }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public void The_window_sends_what_the_black_window_sends(string service, string[] args, string[] answers, int code) => Ui.Sta(() =>
    {
        var black = Serve(service);
        var typed = new Typed(new Queue<string>(answers));
        var blackCode = Task.Run(() => ConfirmFlow.RunAsync(ConfirmFlow.Parse([.. args, "--pipe-name", black.Name]), typed)).GetAwaiter().GetResult();

        var window = Serve(service);
        var shell = new CanaryShell();
        var view = View(shell, args, window.Name);
        var fields = new List<PasswordBox>();
        var shown = "";
        foreach (var answer in answers)
        {
            Ui.Until(() => view.Current is not null || view.ExitCode is not null, "a question");
            Assert.Null(view.ExitCode);
            shown += Ui.Words(shell.Body!) + "\n";   // what was asked about goes away once the password is given (1.5.1)
            if (view.Secret is { } field) fields.Add(field);
            Press(shell, view, answer);
        }
        Ui.Until(() => view.ExitCode is not null, "the end");

        Assert.Equal(code, blackCode);
        Assert.Equal(code, view.ExitCode);
        Assert.NotEmpty(black.Seen.Count == 0 ? typed.Said : (IEnumerable<object>)black.Seen);
        Assert.Equal(black.Seen, window.Seen);   // the same requests, field by field, in the same order

        // every line the black window said is in the window (the menu's numbered lines are its buttons)
        shown += Ui.Words(shell.Body!);
        foreach (var line in typed.Said.Where(l => l.Length > 0 && !l.Contains(" = ")))
            Assert.Contains(line, shown);
        if (ConfirmView.IsWarning(ConfirmFlow.Parse(args)) && view.ExitCode == 0) Assert.DoesNotContain("続けるにはパスワード", Ui.Words(shell.Body!));   // only what was done is left
        // the password is nowhere on the screen and no field keeps it
        var everything = Ui.Words(shell);
        foreach (var secret in answers.Where(a => a.Length > 6)) Assert.DoesNotContain(secret, everything);
        Assert.All(fields, f => Assert.Equal("", f.Password));
        Assert.Contains(code == 0 ? "できました" : "できませんでした", everything);
        Assert.NotNull(Ui.Find(shell.Footer!, "閉じる"));
    });

    [Fact]
    public void A_question_cannot_be_answered_the_moment_it_appears_and_stop_is_the_default() => Ui.Sta(() =>
    {
        var s = Serve("unstoppable");
        var shell = new CanaryShell();
        var view = View(shell, ["終了"], s.Name, TimeSpan.FromMilliseconds(400));
        Ui.Until(() => view.Current is not null, "the password question");
        Assert.False(Ui.Find(shell.Footer!, "終了する").IsEnabled);
        Ui.Until(() => Ui.Find(shell.Footer!, "終了する").IsEnabled, "armed");
        view.Secret!.Password = Pw;
        Ui.Click(shell.Footer!, "終了する");

        Ui.Until(() => view.Current?.Kind == AskKind.YesNo, "the yes/no question");
        var go = Ui.Find(shell.Footer!, "進める");
        var stop = Ui.Find(shell.Footer!, "進めない");
        Assert.False(go.IsEnabled);
        Assert.False(stop.IsEnabled);
        Assert.True(stop.IsDefault && stop.IsCancel);
        Assert.False(go.IsDefault);
        Ui.Until(() => go.IsEnabled, "armed");
        Ui.Click(shell.Footer!, "進めない");
        Ui.Until(() => view.ExitCode is not null, "the end");
        Assert.Single(s.Seen);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Giving_up_or_closing_at_the_password_sends_nothing(bool byButton) => Ui.Sta(() =>
    {
        var s = Serve("done");
        var shell = new CanaryShell();
        var view = View(shell, ["パスワード"], s.Name);
        Ui.Until(() => view.Current is not null, "a question");
        var field = view.Secret!;
        field.Password = Pw;
        if (byButton) Ui.Click(shell.Footer!, "やめる");
        else view.Abandon();
        Ui.Until(() => view.ExitCode is not null, "the end");
        Assert.Equal(1, view.ExitCode);
        Assert.Equal("", field.Password);
        Assert.Empty(s.Seen);
    });

    [Fact]
    public void A_failure_inside_says_its_kind_only() => Ui.Sta(() =>
    {
        var shell = new CanaryShell();
        var view = new ConfirmView(shell, ConfirmFlow.Parse(["終了"]), _ => throw new InvalidOperationException("secret-in-message"), TimeSpan.Zero);
        view.Start();
        Ui.Until(() => view.ExitCode is not null, "the end");
        Assert.Contains("InvalidOperationException", Ui.Words(shell));
        Assert.DoesNotContain("secret-in-message", Ui.Words(shell));
    });

    [Fact]
    public void The_command_line_names_the_guide_or_a_word_of_the_confirmation()
    {
        var guide = StartOptions.Read(["案内"]);
        Assert.True(guide.Guide && guide.NeedsElevation);
        Assert.Equal(AdminProtocol.DefaultPipeName, guide.AdminPipe);
        var place = StartOptions.Read(["場所を足す", "案内"]);
        Assert.False(place.Guide);
        Assert.Equal(ConfirmMode.AddPlace, place.Confirm!.Mode);
        Assert.NotNull(StartOptions.Read(["案内", "終了"]).Confirm!.Error);
        // another admin pipe does not read the installed service's status
        Assert.Null(StartOptions.Read(["案内", "--pipe-name", "x"]).ReadStatusFrom);
        Assert.Equal("y", StartOptions.Read(["案内", "--pipe-name", "x", "--status-pipe-name", "y"]).ReadStatusFrom);
    }
}
