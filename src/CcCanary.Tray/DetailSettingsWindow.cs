using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Tray;

// "詳細設定": the language first (1.6.0: a person who does not read Japanese has to find it), then the two widths and the deadline of the "who touched the decoy" window, and at the very end, folded, what is hardly ever used (the password, the tutorial). Every word comes from AttributionSettingsWording / AttributionSettingsViewModel
// (decided away from the window, tested there). The window only places them; changing goes through CcCanary.Window.exe (elevation + password).
public sealed class DetailSettingsWindow : PageView
{
    // Made by Build (again after a change of language).
    private TextBlock _current = null!;
    private TextBlock _warning = null!;
    private TextBlock _message = null!;
    private System.Windows.Controls.TextBox _before = null!;
    private System.Windows.Controls.TextBox _after = null!;
    private System.Windows.Controls.TextBox _deadline = null!;
    private System.Windows.Controls.Button _change = null!;
    private System.Windows.Controls.Button _reset = null!;
    private System.Windows.Controls.Button _password = null!;
    private System.Windows.Controls.Button _tutorial = null!;
    private System.Windows.Controls.Button _more = null!;
    private StackPanel _others = null!;
    private ScrollViewer _scroll = null!;
    private TextBlock _pc = null!;
    private Border _pcCard = null!;
    private TextBlock _languageProblem = null!;
    private (UiLanguage? Value, string Name, System.Windows.Controls.Button Button)[] _languages = null!;
    private UiLanguage? _language;   // what the person chose; null: as Windows
    private bool _filled;

    /// <summary>"変える" pressed: the typed before / after / deadline texts. The tray checks them and starts CcCanary.Window.exe.</summary>
    public Action<string, string, string>? ChangeRequested { get; set; }
    /// <summary>"既定に戻す" pressed.</summary>
    public Action? ResetRequested { get; set; }
    /// <summary>"チュートリアルを開く" pressed.</summary>
    public Action? TutorialRequested { get; set; }
    /// <summary>"パスワードを変更" pressed.</summary>
    public Action? PasswordRequested { get; set; }
    /// <summary>"対策します" pressed on the notice about UAC.</summary>
    public Action? NoticeFixRequested { get; set; }
    /// <summary>A language was pressed (null: as Windows). The tray keeps it and words everything again.</summary>
    public Action<UiLanguage?>? LanguageChosen { get; set; }

    public static string LanguageHeading => Words.T("言語");
    public static string MatchWindowsButton => Words.T("Windows に合わせる");
    // The names of the two languages are the same on a screen of either language.
    public const string JapaneseButton = "日本語";
    public const string EnglishButton = "English";
    public static string LanguageNotSaved => Words.T("保存できませんでした。CC Canary を開き直すと、元の言語に戻ります");

    public DetailSettingsWindow() : base(NavPage.Detail) => Build();

    private void Build()
    {
        _current = Kit.Text("", Metrics.Text, bold: true);
        _warning = Kit.Text("", Metrics.SmallText, Keys.Caution);
        _message = Kit.Text("", Metrics.SmallText);
        (_before, _after, _deadline) = (Box(), Box(), Box());
        _pc = Kit.Text("", Metrics.SmallText + 1);
        Title = AttributionSettingsWording.WindowTitle;
        Shell.Header = Kit.Headline(Glyph.Gear, AttributionSettingsWording.WindowTitle);

        const double small = Metrics.SmallText + 1;
        _password = Kit.SecondaryButton(StatusViewModel.PasswordButton, Glyph.Lock, () => PasswordRequested?.Invoke());
        _password.VerticalAlignment = VerticalAlignment.Center;
        _password.Margin = new Thickness(16, 0, 0, 0);
        _tutorial = Kit.SecondaryButton(StatusWindow.GuideButton, Glyph.Signal, () => TutorialRequested?.Invoke());
        _tutorial.VerticalAlignment = VerticalAlignment.Center;
        _tutorial.Margin = new Thickness(16, 0, 0, 0);
        _others = Kit.Column(Metrics.Gap,
            Beside(_password, AttributionSettingsWording.PasswordHeading, AttributionSettingsWording.PasswordWhat, small),
            Beside(_tutorial, StatusWindow.Tutorial, AttributionSettingsWording.TutorialWhat, small));
        _others.Visibility = Visibility.Collapsed;
        _more = Kit.SecondaryButton(AttributionSettingsWording.MoreButton, null, Unfold);
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        var what = Kit.Card(Kit.Column(8,
            Kit.Text(AttributionSettingsWording.What, small),
            Kit.Text(AttributionSettingsWording.Effect, small),
            Kit.Text(AttributionSettingsWording.DeadlineWhat, small),
            Kit.Text(AttributionSettingsWording.WhenEffective, small, Keys.Muted)));
        _change = Kit.PrimaryButton(AttributionSettingsWording.ChangeButton, null, () => ChangeRequested?.Invoke(_before.Text, _after.Text, _deadline.Text));
        _reset = Kit.SecondaryButton(AttributionSettingsWording.ResetButton, null, () => ResetRequested?.Invoke());
        _message.Visibility = Visibility.Collapsed;
        // The two buttons stand in the card of the values: at the foot of the screen "変える" could be taken for the password's.
        var values = Kit.Card(Kit.Column(10,
            Kit.Text(AttributionSettingsWording.Heading, Metrics.TitleText, bold: true),
            _current,
            Kit.Text(AttributionSettingsWording.DefaultLine, Metrics.SmallText - 2, Keys.Muted),
            _warning,
            Row(AttributionSettingsWording.BeforeLabel, _before, AttributionSettingsWording.BeforeHint),
            Row(AttributionSettingsWording.AfterLabel, _after, AttributionSettingsWording.AfterHint),
            Row(AttributionSettingsWording.DeadlineLabel, _deadline, AttributionSettingsWording.DeadlineHint),
            _message,
            UiKit.Wrap([_change, _reset])));
        // B57: here also after "承知しました" on the first screen, so that it can be found and fixed later (1.4.2)
        var fix = Kit.SmallButton(StatusWindow.FixButton, () => NoticeFixRequested?.Invoke());
        fix.VerticalAlignment = VerticalAlignment.Center;
        fix.Margin = new Thickness(16, 0, 0, 0);
        var pcLine = new DockPanel();
        DockPanel.SetDock(fix, Dock.Right);
        pcLine.Children.Add(fix);
        pcLine.Children.Add(_pc);
        _pcCard = Kit.Card(pcLine);
        _pcCard.Visibility = Visibility.Collapsed;
        _scroll = Kit.Scroll(Kit.Column(Metrics.Gap, LanguageCard(), values, what, _pcCard, _more, _others));
        Shell.Body = _scroll;
    }

    private Border LanguageCard()
    {
        _languages = [.. new (UiLanguage?, string)[] { (null, MatchWindowsButton), (UiLanguage.Japanese, JapaneseButton), (UiLanguage.English, EnglishButton) }
            .Select(c => (c.Item1, c.Item2, Kit.SmallButton(c.Item2, () => LanguageChosen?.Invoke(c.Item1))))];
        var heading = Kit.Text(LanguageHeading, Metrics.TitleText, bold: true);
        heading.VerticalAlignment = VerticalAlignment.Center;
        var buttons = Kit.Line(10, [.. _languages.Select(l => (UIElement)l.Button)]);
        var line = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Right);
        line.Children.Add(buttons);
        line.Children.Add(heading);
        _languageProblem = Kit.Text("", Metrics.SmallText, Keys.Caution);
        _languageProblem.Visibility = Visibility.Collapsed;
        ShowLanguage(_language, false);
        return Kit.Card(Kit.Column(8, line, _languageProblem), new Thickness(24, 10, 18, 10));
    }

    /// <summary>Marks the choice in force. notSaved: it holds only until CC Canary is opened again.</summary>
    public void ShowLanguage(UiLanguage? chosen, bool notSaved)
    {
        _language = chosen;
        foreach (var (value, name, button) in _languages)
        {
            if (value == chosen)
            {
                // a mark and a frame: the colour alone does not say which one
                button.Content = Kit.Line(8, Kit.Icon(Glyph.Check, 26, Keys.Accent), new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                button.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, Keys.Accent);
                button.BorderThickness = new Thickness(3);
            }
            else
            {
                button.Content = name;
                button.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
                button.ClearValue(System.Windows.Controls.Control.BorderThicknessProperty);
            }
        }
        _languageProblem.Text = notSaved ? LanguageNotSaved : "";
        _languageProblem.Visibility = notSaved ? Visibility.Visible : Visibility.Collapsed;
    }

    // The screen is made again; what was typed and whether the other settings are open are kept. The values are put back by the next Update.
    // A line above the buttons is dropped: it was made in the other language.
    protected override void OnRelabel()
    {
        var typed = (_before.Text, _after.Text, _deadline.Text);
        bool unfolded = _others.Visibility == Visibility.Visible;
        double at = _scroll.VerticalOffset;
        Build();
        (_before.Text, _after.Text, _deadline.Text) = typed;
        Fold(!unfolded);
        _scroll.ScrollToVerticalOffset(at);
    }

    // Folded again each time the screen is left.
    public override void OnLeft() => Fold(true);

    private void Unfold()
    {
        Fold(false);
        _scroll.ScrollToEnd();
    }

    private void Fold(bool fold)
    {
        _others.Visibility = fold ? Visibility.Collapsed : Visibility.Visible;
        _more.Visibility = fold ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Border Beside(System.Windows.Controls.Button button, string heading, string what, double size)
    {
        var line = new DockPanel();
        DockPanel.SetDock(button, Dock.Right);
        line.Children.Add(button);
        line.Children.Add(Kit.Column(8, Kit.Text(heading, Metrics.TitleText, bold: true), Kit.Text(what, size)));
        return Kit.Card(line);
    }

    // Called with every status answer. The typed boxes are filled once (with the value now in force) and never overwritten while the person types.
    // connected: the service answers (an older one without these values can still change the password).
    // pc: the notice about UAC (null: nothing to say).
    public void Update(AttributionSettingsViewModel vm, bool connected, string? pc = null)
    {
        _pc.Text = pc ?? "";
        _pcCard.Visibility = pc is null ? Visibility.Collapsed : Visibility.Visible;
        _password.IsEnabled = _tutorial.IsEnabled = connected;
        _current.Text = vm.CurrentLine;
        _warning.Text = vm.Warning ?? "";
        _warning.Visibility = vm.Warning is null ? Visibility.Collapsed : Visibility.Visible;
        _change.IsEnabled = _reset.IsEnabled = vm.CanOperate;
        if (!vm.CanOperate) _message.Visibility = Visibility.Collapsed;   // what was said before no longer fits
        if (!_filled && vm.Current is { } c)
        {
            _before.Text = c.WindowBeforeMs.ToString();
            _after.Text = c.WindowAfterMs.ToString();
            _deadline.Text = c.DeadlineMs.ToString();
            _filled = true;
        }
    }

    /// <summary>A line above the buttons: why nothing started (problem) or what happens next.</summary>
    public void ShowMessage(string text, bool problem)
    {
        _message.Text = text;
        _message.Visibility = Visibility.Visible;
        _message.SetResourceReference(TextBlock.ForegroundProperty, problem ? Keys.Caution : Keys.Text);
    }

    private static System.Windows.Controls.TextBox Box()
    {
        var box = Kit.TextField();
        box.Width = 180;
        return box;
    }

    private static StackPanel Row(string label, System.Windows.Controls.TextBox box, string hint)
    {
        var name = Kit.Text(label, Metrics.SmallText + 2);
        name.Width = 280;
        return Kit.Line(16, name, box, Kit.Text(hint, Metrics.SmallText - 2, Keys.Muted));
    }
}
