using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Tray;

// "詳細設定": the two widths and the deadline of the "who touched the decoy" window, and at the very end, folded, what is hardly ever used (the password, the tutorial). Every word comes from AttributionSettingsWording / AttributionSettingsViewModel
// (decided away from the window, tested there). The window only places them; changing goes through CcCanary.Window.exe (elevation + password).
public sealed class DetailSettingsWindow : PageView
{
    private readonly TextBlock _current = Kit.Text("", Metrics.Text, bold: true);
    private readonly TextBlock _warning = Kit.Text("", Metrics.SmallText, Keys.Caution);
    private readonly TextBlock _message = Kit.Text("", Metrics.SmallText);
    private readonly System.Windows.Controls.TextBox _before = Box();
    private readonly System.Windows.Controls.TextBox _after = Box();
    private readonly System.Windows.Controls.TextBox _deadline = Box();
    private readonly System.Windows.Controls.Button _change;
    private readonly System.Windows.Controls.Button _reset;
    private readonly System.Windows.Controls.Button _password;
    private readonly System.Windows.Controls.Button _tutorial;
    private readonly System.Windows.Controls.Button _more;
    private readonly StackPanel _others;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _pc = Kit.Text("", Metrics.SmallText + 1);
    private readonly Border _pcCard;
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

    public DetailSettingsWindow() : base(NavPage.Detail)
    {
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
        _scroll = Kit.Scroll(Kit.Column(Metrics.Gap, values, what, _pcCard, _more, _others));
        Shell.Body = _scroll;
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
