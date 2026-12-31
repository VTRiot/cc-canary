using System.Windows;
using System.Windows.Controls;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray;

// Scenes 06 (all frozen), 07 (some or all cannot be stopped: the canary speaks) and 08 (the culprit is not known), in the warning colours.
// The buttons at the bottom start CcCanary.Window.exe (elevated through Windows' own confirmation), each at its operation. What cannot be done from here is written as a sentence.
// Left out, because the service does not tell: the time of the detection, the counts graph, the guess about what kind of program it was, "詳細" (scene 09).
public sealed class DetectionWindow : PageView
{
    public static string HeadlineAllFrozen => Words.T("検知・フリーズ");
    public static string HeadlineUnknown => DetectionViewModel.UnknownCulprit;
    public static string HeadlineOpenerUnknown => DetectionViewModel.UnknownOpener;

    private string _shownBody = "";
    private string _shownButtons = "";
    private ScrollViewer? _scroll;

    /// <summary>Starts CcCanary.Window.exe with these arguments (a test puts its own here); returns why it could not, or null.</summary>
    public Func<string?, string?> Launch { get; set; } = ConfirmLauncher.Start;

    public DetectionWindow() : base(NavPage.Detection, CanaryTone.Alert) => OnRelabel();

    // The body and the buttons are made again by the next Update (their keys hold the language and the words).
    protected override void OnRelabel() => Title = Words.T("CC Canary　{0}", PageNav.Detection);

    public void Update(DetectionViewModel vm)
    {
        ShowAnswers(vm.Answers);
        string key = Words.Current + System.Text.Json.JsonSerializer.Serialize(vm);
        if (key == _shownBody) return;
        _shownBody = key;
        double at = _scroll?.VerticalOffset ?? 0;

        bool investigating = vm.Scene == DetectionScene.Investigating;
        bool speaks = !vm.CulpritUnknown && vm.Scene == DetectionScene.NotAllStopped;   // scene 07
        Shell.ShowBand = speaks;
        if (speaks) ShowSpeaking(vm);
        else
        {
            // 1.4.1: the picture says "frozen", so it stands only where that was confirmed for everybody, just now, and nothing is said about a doubt
            // (AttributionLine: the culprit is not known, several candidates, or the registered agents were frozen as well).
            bool frozen = vm.Scene == DetectionScene.AllFrozen && !vm.CulpritUnknown && vm.AttributionLine is null && vm.StaleLine is null;
            Shell.Header = vm.Scene == DetectionScene.Over
                ? Kit.Headline(Glyph.ShieldCheck, vm.StopLine, Keys.Good)
                : vm.CulpritUnknown
                ? Kit.Headline(Glyph.Warning, UnknownHeadline(vm), Keys.Caution)
                : investigating
                    ? Kit.Headline(Glyph.Octagon, vm.StopLine)
                    : Kit.Headline(Glyph.Octagon, HeadlineAllFrozen, facts: (Glyph.Gear, Words.T("プロセス：フリーズ（{0} 件）", vm.FrozenCount)));
            Shell.Corner = frozen ? null : Kit.Canary(vm.Scene == DetectionScene.Over ? CanaryPose.Stand : investigating ? CanaryPose.Lantern : CanaryPose.Halt);
            _scroll = Kit.Scroll(Kit.Column(Metrics.Gap,
                Stale(vm),
                investigating ? null : Facts(vm, stop: vm.Scene != DetectionScene.Over),
                Cards(vm),
                frozen ? WithPicture(Kit.Column(Metrics.Gap, Opponents(vm), Footnote(vm))) : Opponents(vm),
                frozen ? null : Footnote(vm)));
            Shell.Body = _scroll;
        }
        _scroll?.ScrollToVerticalOffset(at);
    }

    // The picture on the right of the list of opponents (the list goes on below it when it is long).
    private static DockPanel WithPicture(UIElement list)
    {
        var picture = new Border
        {
            Width = PictureWidth, Height = PictureWidth * 623 / 1152, CornerRadius = new CornerRadius(Metrics.CardRadius),
            Margin = new Thickness(Metrics.Gap, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = new System.Windows.Media.ImageBrush(Art.Freeze) { Stretch = System.Windows.Media.Stretch.UniformToFill },
        };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(picture, System.Windows.Media.BitmapScalingMode.HighQuality);
        var row = new DockPanel();
        DockPanel.SetDock(picture, Dock.Right);
        row.Children.Add(picture);
        row.Children.Add(list);
        return row;
    }

    private const double PictureWidth = 560;

    private static string UnknownHeadline(DetectionViewModel vm) => vm.UnknownOpened ? HeadlineOpenerUnknown : HeadlineUnknown;

    // The attribution line without its first sentence when that sentence is the headline already (the whole line otherwise, e.g. made in another language).
    private static string? AfterHeadline(DetectionViewModel vm)
    {
        if (!vm.CulpritUnknown || vm.AttributionLine is not { } line) return vm.AttributionLine;
        var said = UnknownHeadline(vm) + Words.T("。");
        return line.StartsWith(said, StringComparison.Ordinal) ? line[said.Length..] : line;
    }

    // Scene 07: the canary says the one most important sentence; the rest and each one that cannot be stopped stand beside it.
    private void ShowSpeaking(DetectionViewModel vm)
    {
        Shell.Header = null;
        Shell.Corner = null;
        var bubble = Kit.Bubble(vm.StopLine, BubbleTail.Bottom);
        var bird = Kit.WarningCanary(CanaryPose.Halt, 300);
        var left = new DockPanel { Width = 540, Margin = new Thickness(0, 2, Metrics.Gap, 0) };
        DockPanel.SetDock(bubble, Dock.Top);
        left.Children.Add(bubble);
        bird.VerticalAlignment = VerticalAlignment.Center;
        left.Children.Add(bird);
        _scroll = Kit.Scroll(Kit.Column(Metrics.Gap, Stale(vm), Cards(vm), Facts(vm, stop: false), Opponents(vm), Footnote(vm)));
        _scroll.Margin = new Thickness(0, 2, 0, 0);   // from the top: everything, the footnote too, fits with three cards
        var body = new DockPanel();
        DockPanel.SetDock(left, Dock.Left);
        body.Children.Add(left);
        body.Children.Add(_scroll);
        Shell.Body = body;
    }

    // No answer from the service now: what is shown is an earlier answer's, said before anything else (the buttons stay).
    private static Border? Stale(DetectionViewModel vm) => vm.StaleLine is null ? null
        : Kit.Card(Kit.IconLine(Glyph.Clock, vm.StaleLine, Metrics.SmallText + 3, Keys.Caution, 32));

    private static Border? Facts(DetectionViewModel vm, bool stop)
    {
        const double size = Metrics.SmallText + 3;
        Grid? Line(Glyph g, string? text) => text is null ? null : Kit.IconLine(g, text, size, iconSize: 32);
        var lines = new[]
        {
            stop ? Line(Glyph.Document, vm.StopLine) : null,
            Line(Glyph.Swap, vm.ChangeLine),
            // "件数不明" alone only repeats the line above it.
            Line(Glyph.Graph, vm.CountUnknown ? null : vm.CountLine),
            Line(Glyph.Signal, vm.MaxLine),
            // "分類を判定しています" would promise a guess that never comes.
            Line(Glyph.Robot, vm.Classifying ? null : vm.ClassificationLine),
            Line(Glyph.ShieldCheck, vm.RecommendLine),
            // Scene 08 has the first sentence as its headline.
            Line(Glyph.Warning, AfterHeadline(vm)),
        };
        return lines.All(l => l is null) ? null : Kit.Card(Kit.Column(10, lines));
    }

    // Each one that cannot be stopped, with what the person can do (sentences: there is no button for these).
    private static StackPanel? Cards(DetectionViewModel vm) => vm.Subjects.Count == 0 ? null : Kit.Column(Metrics.Gap,
        [.. vm.Subjects.Select(s => (UIElement)Kit.Card(Kit.Column(6,
        [
            Kit.IconLine(Glyph.Warning, s.Name, Metrics.Text, Keys.Caution, 34),
            Kit.Text(s.Text, Metrics.SmallText + 3, bold: true),
            .. s.Actions.Select(a => (UIElement)Kit.Text(a, Metrics.SmallText + 2)),
        ])))]);

    private static Border? Opponents(DetectionViewModel vm)
    {
        var all = vm.Opponents ?? [];
        if (all.Count == 0 && vm.OmittedLine is null) return null;
        return Kit.Card(Kit.Column(8,
        [
            Kit.Text(Words.T("相手のプロセス"), Metrics.Text, bold: true),
            vm.OmittedLine is null ? null : Kit.Text(vm.OmittedLine, Metrics.SmallText, bold: true),
            .. all.Select(o => (UIElement)Kit.IconLine(Glyph.Robot, o, Metrics.SmallText, iconSize: 30)),
        ]));
    }

    private static TextBlock Footnote(DetectionViewModel vm) => Kit.Text(vm.Footnote, Metrics.SmallText - 3, Keys.Muted);

    // Built again only when the set changes: this window is updated every few seconds, and a button replaced between press and release loses the click.
    private void ShowAnswers(IReadOnlyList<DetectionAnswer> answers)
    {
        // The words too: after a change of language the buttons are made again.
        var key = string.Join("\n", answers.Select(a => a + " " + DetectionViewModel.ButtonText(a)));
        if (key == _shownButtons) return;
        _shownButtons = key;
        Shell.Footer = answers.Count == 0 ? null : UiKit.Wrap(answers.Select(Answer));
    }

    private System.Windows.Controls.Button Answer(DetectionAnswer answer)
    {
        // What the button does comes from its kind; the words are only shown.
        var text = DetectionViewModel.ButtonText(answer);
        var args = DetectionViewModel.ArgumentsFor(answer);
        void Press()
        {
            var problem = Launch(args);
            if (problem != null) Tell(problem);
        }
        return answer switch
        {
            DetectionAnswer.Terminate => Kit.EndButton(text, Press),
            DetectionAnswer.Unfreeze => Kit.LetGoButton(text, Press),
            _ => Kit.SecondaryButton(text, null, Press),
        };
    }
}
