using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CcCanary.Core.Confirm;
using CcCanary.Core.Language;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Setup;

/// <summary>
/// The confirmation window: the lines of <see cref="ConfirmFlow"/> in order, its questions as a field or buttons, then the result and a close button.
/// Everything it shows fills a <see cref="CanaryShell"/>; call it on the thread of that shell.
/// </summary>
public sealed class ConfirmView
{
    /// <summary>PROVISIONAL: how long the buttons of a new question stay unpressable.</summary>
    public static readonly TimeSpan DefaultArmDelay = TimeSpan.FromMilliseconds(700);

    private readonly CanaryShell _shell;
    private readonly ConfirmOptions _options;
    private readonly TimeSpan _armDelay;
    private readonly Func<IConfirmConsole, Task<int>> _run;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DialogConsole _console;
    private readonly StackPanel _lines = new();
    private readonly ScrollViewer _scroll;
    private readonly Border _asking = new() { Margin = new Thickness(0, Metrics.Gap, 0, 0) };

    /// <summary>The question now on the screen, or null.</summary>
    public Ask? Current { get; private set; }
    /// <summary>The field of the question now on the screen, when it asks for a password.</summary>
    public PasswordBox? Secret { get; private set; }
    /// <summary>The exit code of the flow; null while it runs.</summary>
    public int? ExitCode { get; private set; }
    public event Action? CloseRequested;
    private bool _gaveUp;

    public static bool IsWarning(ConfirmOptions o) =>
        o.Error is null && o.Mode is null or ConfirmMode.Terminate or ConfirmMode.Unfreeze or ConfirmMode.Acknowledge;

    public ConfirmView(CanaryShell shell, ConfirmOptions options, Func<IConfirmConsole, Task<int>> run, TimeSpan? armDelay = null)
    {
        _shell = shell;
        _options = options;
        _run = run;
        _armDelay = armDelay ?? DefaultArmDelay;
        _console = new DialogConsole(
            text => _dispatcher.BeginInvoke(() => Say(text)),
            question => _dispatcher.BeginInvoke(() => Show(question)));

        _scroll = Kit.Scroll(_lines);
        var body = new DockPanel();
        DockPanel.SetDock(_asking, Dock.Bottom);
        body.Children.Add(_asking);
        body.Children.Add(Kit.Card(_scroll));
        shell.Body = body;
        DrawHeader();
        Waiting();
    }

    public void Start() => Task.Run(async () =>
    {
        int code;
        try { code = await _run(_console).ConfigureAwait(false); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the kind of failure only: a message could carry what was typed
            _console.WriteLine(Words.T("途中で失敗しました（{0}）。状態を確かめてください。", e.GetType().Name));
            code = 1;
        }
        await _dispatcher.InvokeAsync(() => Finish(code));
    });

    /// <summary>The window closed: nothing more is answered.</summary>
    public void Abandon()
    {
        Secret?.Clear();
        _console.Close();
    }

    /// <param name="said">What the canary says when the run is over (null: what is to be checked).</param>
    private void DrawHeader(string? said = null)
    {
        var (title, glyph) = _options.Mode switch
        {
            ConfirmMode.AddPlace => (Words.T("場所を足す"), Glyph.Folder),
            ConfirmMode.RemovePlace => (Words.T("場所を外す"), Glyph.Folder),
            ConfirmMode.SetPassword => (Words.T("パスワード"), Glyph.Lock),
            ConfirmMode.SetAttribution or ConfirmMode.ResetAttribution => (Words.T("照合の幅"), Glyph.Clock),
            _ => (Words.T("確認"), Glyph.ShieldCheck),
        };
        if (!IsWarning(_options))
        {
            _shell.Header = Kit.Headline(glyph, title);
            return;
        }
        _shell.ShowBand = true;
        _shell.Corner = null;
        var bubble = Kit.Bubble(said ?? _options.Mode switch
        {
            ConfirmMode.Terminate => Words.T("終了するプロセスを確かめてください"),
            ConfirmMode.Unfreeze => Words.T("誤報なら、フリーズを解除して動かします"),
            ConfirmMode.Acknowledge => Words.T("残る危険を確かめて答えてください"),
            _ => Words.T("どうするかを選んでください"),
        });
        var row = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var bird = Kit.WarningCanary(CanaryPose.Stand, 250);
        Grid.SetColumn(bubble, 1);
        row.Children.Add(bird);
        row.Children.Add(bubble);
        _shell.Header = row;
    }

    // The menu's numbered lines as the flow words them now: whole lines, so that nothing depends on the shape of a sentence.
    private static string[] MenuLines =>
    [
        Words.T("  1 = 終了する"),
        Words.T("  2 = 誤報なのでフリーズを解除する"),
        Words.T("  3 = 残る危険を承知で進める（承知が要る検知を見て、承知するか選ぶ）"),
    ];

    private void Say(string text)
    {
        // the menu's numbered lines are the buttons here
        if (string.IsNullOrWhiteSpace(text) || MenuLines.Contains(text)) return;
        _lines.Children.Add(Kit.Text(text, margin: new Thickness(0, _lines.Children.Count == 0 ? 0 : 10, 0, 0)));
        _scroll.ScrollToEnd();
    }

    private void Waiting()
    {
        _asking.Child = null;
        var working = Parts.Working(Words.T("サービスの返事を待っています…"));
        working.Margin = new Thickness(0, 0, 0, 20);
        _shell.Footer = working;
    }

    private void Show(Ask question)
    {
        if (question.Reply.IsCompleted) return;
        Current = question;
        var words = Kit.Text(question.Text, Metrics.TitleText, bold: true);
        var buttons = new List<Button>();

        Button Add(Button button, Action click)
        {
            button.IsEnabled = false;
            button.MinWidth = 240;
            button.Click += (_, _) => click();
            buttons.Add(button);
            return button;
        }

        Button? focus = null;
        switch (question.Kind)
        {
            case AskKind.Secret:
                var field = Kit.SecretField();
                field.Width = 700;
                field.HorizontalAlignment = HorizontalAlignment.Left;
                System.Windows.Automation.AutomationProperties.SetName(field, question.Text);
                Secret = field;
                _asking.Child = Kit.Card(Kit.Column(14, words, field));
                Add(Kit.PrimaryButton(question.Action ?? Words.T("次へ")), () =>
                {
                    var typed = field.Password;
                    field.Clear();
                    Answer(question, typed);
                }).IsDefault = true;
                Add(Kit.SecondaryButton(Words.T("やめる")), () => GiveUp(question)).IsCancel = true;
                field.Loaded += (_, _) => field.Focus();
                break;
            case AskKind.YesNo:
                _asking.Child = Kit.Card(words);
                Add(Kit.SecondaryButton(Words.T("進める")), () => Answer(question, "y"));
                // Enter and Esc both answer no (with several detections the next question may follow, so it does not say "stop")
                focus = Add(Kit.PrimaryButton(Words.T("進めない")), () => Answer(question, ""));
                focus.IsDefault = focus.IsCancel = true;
                break;
            default:
                _asking.Child = Kit.Card(words);
                Add(Kit.EndButton(Words.T("終了する")), () => Answer(question, "1"));
                Add(Kit.LetGoButton(Words.T("誤報なのでフリーズを解除する")), () => Answer(question, "2"));
                Add(Kit.SecondaryButton(Words.T("残る危険を承知で進める")), () => Answer(question, "3"));
                focus = Add(Kit.SecondaryButton(Words.T("やめる")), () => GiveUp(question));
                focus.IsDefault = focus.IsCancel = true;
                break;
        }
        ShowButtons(buttons);
        _scroll.ScrollToEnd();
        Parts.Arm(_armDelay, () =>
        {
            if (!ReferenceEquals(Current, question)) return;
            foreach (var b in buttons) b.IsEnabled = true;
            focus?.Focus();
        });
    }

    // One row, or two for the four choices: in one row the last button does not fit the design.
    private void ShowButtons(List<Button> buttons)
    {
        var row = Kit.Line(Metrics.ButtonGap, [.. buttons]);
        _shell.Footer = row;   // in the shell first: the buttons take their size from its styles
        if (buttons.Count < 4) return;
        row.Children.Clear();
        foreach (var button in buttons) button.ClearValue(FrameworkElement.MarginProperty);   // the gaps are set again below
        _shell.Footer = Kit.Column(Metrics.Gap / 2, Kit.Line(Metrics.ButtonGap, buttons[0], buttons[1]), Kit.Line(Metrics.ButtonGap, buttons[2], buttons[3]));
    }

    private void Answer(Ask question, string value)
    {
        if (!ReferenceEquals(Current, question)) return;   // pressed twice
        Current = null;
        Secret = null;
        if (question.Kind == AskKind.Secret && IsWarning(_options)) _lines.Children.Clear();   // the list was answered: what follows is what was done, not mixed with it
        Waiting();
        question.Answer(value);
    }

    private void GiveUp(Ask question)
    {
        if (!ReferenceEquals(Current, question)) return;
        Secret?.Clear();
        Current = null;
        Secret = null;
        _gaveUp = true;
        Waiting();
        _console.Close();
    }

    private void Finish(int code)
    {
        Current = null;
        Secret = null;
        ExitCode = code;
        if (IsWarning(_options) && code is (0 or ConfirmFlow.NothingExitCode))
            DrawHeader(code != 0 ? Words.T("変えた物はありません") : Words.T("片付きました"));   // who, and what became of each, is said below (it may also be "left as it is")
        var (glyph, colour, words) = code switch
        {
            0 => (Glyph.ShieldCheck, Keys.Good, Words.T("できました")),
            1 when _gaveUp => (Glyph.Check, Keys.Muted, Words.T("やめました。何も変えていません")),
            2 => (Glyph.Error, Keys.Danger, Words.T("できませんでした。PC を再起動してください。直らなければ、インストーラをもう一度実行してください。")),
            ConfirmFlow.HeldExitCode => (Glyph.Warning, Keys.Caution, Words.T("フリーズの対象にしたプロセスがあります")),
            ConfirmFlow.NothingExitCode => (Glyph.Check, Keys.Muted, Words.T("何もしていません")),
            _ => (Glyph.Error, Keys.Danger, Words.T("できませんでした。上の文を見てください。もう一度する時は、閉じてから、右下のアイコンで開き直します")),
        };
        _asking.Child = Kit.Card(Kit.IconLine(glyph, words, Metrics.TitleText, colour, 48));
        var close = Kit.PrimaryButton(Words.T("閉じる"), click: () => CloseRequested?.Invoke());
        close.MinWidth = 300;
        close.HorizontalAlignment = HorizontalAlignment.Left;
        close.IsDefault = close.IsCancel = true;
        close.IsEnabled = false;
        _shell.Footer = close;
        _scroll.ScrollToEnd();
        Parts.Arm(_armDelay, () => close.IsEnabled = true);
    }
}
