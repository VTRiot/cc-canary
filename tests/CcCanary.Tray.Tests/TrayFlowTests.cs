using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using Button = System.Windows.Controls.Button;

namespace CcCanary.Tray.Tests;

// 1.3.4: the tray takes one poll after another, the way PollAsync gives them to it. Nothing is shown: the tray's screen is a list that remembers
// which window it was told to bring forward, the icon is never made visible, no pipe is opened and no timer is started.
public class TrayFlowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 14, 12, 0, TimeSpan.Zero);

    private sealed class NoScreen : IPageScreen
    {
        public List<PageView> Fronts { get; } = [];
        private readonly HashSet<Window> _open = [];
        /// <summary>Minimized or behind other windows.</summary>
        public bool Covered { get; set; }
        public bool IsOpen(Window w) => _open.Contains(w);
        public bool IsSeen(Window w) => _open.Contains(w) && !Covered;
        public WindowPlace? Read(Window w) => null;
        public void Show(Window w, WindowPlace? at) { _open.Add(w); Fronts.Add(((PageHost)w).View!); }
    }

    // The real inside of the card, without its window.
    private sealed class FakeCard(Action open, Action close, Bench bench) : IDetectionCard
    {
        public DetectionCardView View { get; } = new(open, close);
        public bool Up { get; private set; }
        public void Update(DetectionCardContent content)
        {
            if (bench.FailUpdate) throw new InvalidOperationException("update");
            View.Update(content);
        }
        public void Show()
        {
            if (bench.FailShow) throw new InvalidOperationException("show");
            Up = true;
        }
        public void Close() => Up = false;
        public List<string> Texts => All<TextBlock>(View).Where(t => t.Visibility == Visibility.Visible && t.Text.Length > 0).Select(t => t.Text).ToList();
        public void Press(string name) => All<Button>(View).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name)
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private sealed class Bench : IDisposable
    {
        public NoScreen Screen { get; } = new();
        public List<FakeCard> Cards { get; } = [];
        public bool FailMake { get; set; }
        public bool FailShow { get; set; }
        public bool FailUpdate { get; set; }
        public TrayController Tray { get; }
        public Bench() => Tray = new TrayController(null!, "CcCanary.Tests.never-opened", Screen, (open, close) =>
        {
            if (FailMake) throw new InvalidOperationException("make");
            Cards.Add(new FakeCard(open, close, this));
            return Cards[^1];
        });
        public FakeCard Card => Cards.Last();
        public int Up => Cards.Count(c => c.Up);
        public DetectionWindow Window => (DetectionWindow)Screen.Fronts.Last(w => w.Page == NavPage.Detection);
        public DetectionWindow OpenedWindow() { Card.Press(DetectionCardView.OpenWords); return Window; }
        public int Fronts => Screen.Fronts.Count;
        public void Dispose() => Tray.Dispose();
    }

    private static void OnSta(Action<Bench> body)
    {
        Exception? failed = null;
        var t = new Thread(() => { try { using var bench = new Bench(); body(bench); } catch (Exception e) { failed = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) ExceptionDispatchInfo.Capture(failed).Throw();
    }

    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T hit) yield return hit;
            foreach (var deeper in All<T>(child)) yield return deeper;
        }
    }

    private static List<string> Texts(CanaryShell shell) =>
        new[] { shell.Header, shell.Body }.Where(p => p != null).SelectMany(p => (p is TextBlock t ? [t] : Array.Empty<TextBlock>()).Concat(All<TextBlock>(p!))).Select(t => t.Text).ToList();

    private static List<string> Buttons(CanaryShell shell) => shell.Footer is null ? []
        : All<Button>(shell.Footer).Select(System.Windows.Automation.AutomationProperties.GetName).ToList();

    private static StoppedParty Party(string name, int pid, bool frozen = true, string role = "主") => new(name, pid, T0, role, frozen);

    private static StatusReadResult Answer(ServiceCondition condition, params StoppedParty[] rows) => new(StatusReadKind.Ok,
        new StatusResponse(OverallState.S5Alert, condition, OverallStatusCalculator.TrayFor(condition), [], "t", T0, rows, rows.Length == 0 ? null : "Unique", PasswordSet: true), "");

    private static readonly StoppedParty Rm = Party("rm.exe", 100);
    private static readonly StoppedParty Bash = Party("bash.exe", 90, role: "元のエージェント");
    private static readonly StatusReadResult Alert = Answer(ServiceCondition.Alert, Rm, Bash);
    private static readonly StatusReadResult Late = new(StatusReadKind.Timeout, null, "the service did not answer in time");

    private static readonly string[] Answers = [DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, DetectionViewModel.ConfirmButton];

    [Fact]
    public void U1_a_late_answer_and_a_confirming_answer_do_not_make_another_card() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        Assert.Empty(b.Cards);
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Up);
        foreach (var r in new[] { Late, Alert, Answer(ServiceCondition.Confirming), Alert, Late, Late, Alert }) b.Tray.Apply(r);
        Assert.Single(b.Cards);
        Assert.Equal(1, b.Up);
        Assert.Equal(0, b.Fronts);   // the window does not come by itself
    });

    [Fact]
    public void One_card_follows_the_detection_from_judging_to_frozen() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        Assert.Contains(DetectionCardContent.JudgingWords, b.Card.Texts);
        b.Tray.Apply(Alert);
        Assert.Single(b.Cards);
        Assert.Contains(b.Card.Texts, t => t.StartsWith("カナリアの削除を検知しました。対象プロセスはフリーズしております（2 件の全部", StringComparison.Ordinal));
        Assert.DoesNotContain(DetectionCardContent.JudgingWords, b.Card.Texts);
    });

    [Fact]
    public void A_card_closed_with_the_cross_stays_away_until_somebody_new_appears() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        b.Card.Press(DetectionCardView.CloseName);
        Assert.Equal(0, b.Up);
        foreach (var r in new[] { Alert, Late, Answer(ServiceCondition.Confirming), Alert }) b.Tray.Apply(r);
        Assert.Single(b.Cards);
        b.Tray.Apply(Answer(ServiceCondition.Alert, Rm, Bash, Party("powershell.exe", 200)));
        Assert.Equal(2, b.Cards.Count);
        Assert.Equal(1, b.Up);
        Assert.Equal(0, b.Fronts);
    });

    // Closed before the result was known: the result is told once, and closing that one ends it.
    [Fact]
    public void A_card_closed_while_judging_comes_once_more_with_the_result() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.Card.Press(DetectionCardView.CloseName);
        foreach (var r in new[] { Answer(ServiceCondition.Confirming), Late }) b.Tray.Apply(r);
        Assert.Equal(0, b.Up);
        b.Tray.Apply(Alert);
        Assert.Equal(2, b.Cards.Count);
        Assert.Equal(1, b.Up);
        b.Card.Press(DetectionCardView.CloseName);
        foreach (var r in new[] { Alert, Late, Alert }) b.Tray.Apply(r);
        Assert.Equal(2, b.Cards.Count);
        Assert.Equal(0, b.Up);
    });

    [Fact]
    public void Seen_only_while_judging_the_result_still_has_a_card_and_seen_with_the_result_has_none() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.OpenedWindow();
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.Screen.Covered = true;
        b.Tray.Apply(Alert);
        Assert.Equal(2, b.Cards.Count);
        Assert.Equal(1, b.Up);

        b.Tray.Apply(Answer(ServiceCondition.Watching));
        b.Screen.Covered = false;
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.Tray.Apply(Alert);   // read in the window
        b.Screen.Covered = true;
        b.Tray.Apply(Alert);
        Assert.Equal(2, b.Cards.Count);
    });

    [Fact]
    public void T79_no_answer_after_the_end_does_not_bring_the_mark_back() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        b.OpenedWindow();
        b.Tray.Apply(Answer(ServiceCondition.Watching, Party("rm.exe", 100) with { Resolution = StoppedParty.ResolvedTerminated, Frozen = false }));
        b.Tray.ShowStatus();
        b.Tray.Apply(Late);
        Assert.False(b.Screen.Fronts.Last(w => w.Page == NavPage.Home).HasDetection);
    });

    [Fact]
    public void A_result_owed_is_forgotten_when_the_detection_was_opened_or_is_over() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.Card.Press(DetectionCardView.CloseName);
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        b.Tray.Apply(Answer(ServiceCondition.Alert));   // a new detection: one card of its own
        Assert.Equal(2, b.Cards.Count);
        b.Tray.Apply(Alert);
        Assert.Equal(2, b.Cards.Count);
    });

    [Fact]
    public void A_frozen_one_that_shows_again_after_an_empty_list_has_a_card() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        b.Tray.Apply(Answer(ServiceCondition.Alert));
        Assert.Equal(0, b.Up);
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Up);
    });

    // One window for all the screens: the detection screen counts as seen only while it is the one in the window.
    [Fact]
    public void After_another_screen_was_chosen_the_next_detection_has_a_card_again() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        b.OpenedWindow();
        b.Tray.Apply(Alert);
        Assert.Equal(0, b.Up);
        b.Tray.ShowStatus();
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Up);
    });

    // A folder dialog of the window is in front: the detection screen is in the window, but the person cannot be said to have seen it.
    [Fact]
    public void Opening_from_the_card_keeps_it_until_the_detection_screen_is_seen() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        b.Screen.Covered = true;
        b.OpenedWindow();
        Assert.Equal(1, b.Up);
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Up);
        Assert.Single(b.Cards);
        b.Screen.Covered = false;
        b.Tray.Apply(Alert);
        Assert.Equal(0, b.Up);
    });

    [Fact]
    public void Cleaning_leaves_the_words_of_the_card_as_they_are() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Alert, Party("rm.exe", 100, false)));
        var words = b.Card.Texts;
        b.Tray.Apply(Answer(ServiceCondition.Cleaning));
        Assert.Equal(1, b.Up);
        Assert.Equal(words, b.Card.Texts);
    });

    [Fact]
    public void The_card_stays_while_no_answer_comes_and_goes_when_the_detection_is_over() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        var words = b.Card.Texts;
        for (var i = 0; i < 100; i++) b.Tray.Apply(Late);
        Assert.Equal(1, b.Up);
        Assert.Contains(DetectionMemory.WaitingWords, b.Card.Texts);
        foreach (var t in words) Assert.Contains(t, b.Card.Texts);
        b.Tray.Apply(Alert);
        Assert.DoesNotContain(DetectionMemory.WaitingWords, b.Card.Texts);
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        Assert.Equal(0, b.Up);
    });

    [Fact]
    public void While_the_detection_window_is_seen_there_is_no_card_and_opening_closes_it() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        var card = b.Card;
        var window = b.OpenedWindow();
        Assert.False(card.Up);
        Assert.Equal(1, b.Fronts);
        Assert.NotEmpty(Buttons(window.Shell));
        b.Tray.Apply(Answer(ServiceCondition.Alert, Rm, Bash, Party("powershell.exe", 200)));
        Assert.Single(b.Cards);

        // behind other windows or minimized: the next one is told by a card again
        b.Screen.Covered = true;
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        b.Tray.Apply(Alert);
        Assert.Equal(2, b.Cards.Count);
        Assert.Equal(1, b.Up);

        // and it goes when the window is seen again
        b.Screen.Covered = false;
        b.Tray.Apply(Alert);
        Assert.Equal(0, b.Up);
    });

    [Theory]
    [InlineData("make")]
    [InlineData("show")]
    [InlineData("update")]
    public void A_card_that_cannot_be_shown_brings_the_window_forward_as_before(string fails) => OnSta(b =>
    {
        b.FailMake = fails == "make";
        b.FailShow = fails == "show";
        b.FailUpdate = fails == "update";
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Fronts);
        Assert.Equal(NavPage.Detection, b.Screen.Fronts[0].Page);
        Assert.Equal(0, b.Up);
    });

    [Fact]
    public void A_card_that_fails_when_its_words_change_brings_the_window_forward() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        b.FailUpdate = true;
        b.Tray.Apply(Alert);
        Assert.Equal(1, b.Fronts);
        Assert.Equal(0, b.Up);
    });

    [Fact]
    public void T79_the_mark_of_a_settled_detection_goes_but_not_while_its_window_is_open() => OnSta(b =>
    {
        var settled = Answer(ServiceCondition.Watching, Party("rm.exe", 100) with { Resolution = StoppedParty.ResolvedTerminated, Frozen = false });
        PageView Home() { b.Tray.ShowStatus(); return b.Screen.Fronts.Last(w => w.Page == NavPage.Home); }

        b.Tray.Apply(Alert);
        var window = b.OpenedWindow();
        Assert.True(window.HasDetection);
        b.Tray.Apply(settled);
        Assert.True(window.HasDetection);   // still open

        var home = Home();                  // the person left the detection window: it is hidden
        b.Tray.Apply(settled);
        Assert.False(home.HasDetection);
        b.Tray.Apply(Late);
        Assert.False(home.HasDetection);    // no answer does not bring it back
    });

    [Fact]
    public void T79_the_mark_stays_while_the_state_is_alert_or_confirming() => OnSta(b =>
    {
        var done = Party("rm.exe", 100) with { Resolution = StoppedParty.ResolvedTerminated, Frozen = false };
        b.Tray.ShowStatus();
        var home = b.Screen.Fronts[0];
        b.Tray.Apply(Answer(ServiceCondition.Alert, done));
        Assert.True(home.HasDetection);
        b.Tray.Apply(Answer(ServiceCondition.Confirming));
        Assert.True(home.HasDetection);
    });

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void The_card_stands_inside_the_lower_right_of_the_work_area_at_any_scale(double scale)
    {
        var area = new Rect(0, 0, 1920 / scale, 1032 / scale);
        var at = DetectionCardView.Place(new System.Windows.Size(380, 220), area);
        Assert.Equal(area.Right - 380 - 12, at.X);
        Assert.Equal(area.Bottom - 220 - 12, at.Y);
        // an area smaller than the card: the upper left corner stays on the screen
        var small = DetectionCardView.Place(new System.Windows.Size(380, 220), new Rect(10, 20, 300, 100));
        Assert.Equal(new System.Windows.Point(10, 20), small);
    }

    // The window is made (its handle too) but never shown.
    [Fact]
    public void The_card_window_takes_no_keys_stays_on_top_and_is_not_listed() => OnSta(_ =>
    {
        var w = new DetectionCardWindow(() => { }, () => { });
        var handle = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
        var style = DetectionCardWindow.GetWindowLong(handle, DetectionCardWindow.ExStyle);
        Assert.NotEqual(0, style & DetectionCardWindow.NoActivate);
        Assert.NotEqual(0, style & DetectionCardWindow.ToolWindow);
        Assert.Equal(0, style & DetectionCardWindow.AppWindow);
        Assert.False(w.ShowActivated);
        Assert.False(w.ShowInTaskbar);
        Assert.True(w.Topmost);
        Assert.False(w.IsVisible);
        Assert.All(All<Button>((DependencyObject)w.Content), button => Assert.False(button.Focusable));
        w.Close();
    });

    // The pictures of the card (no window is shown). Set CCC_UI_SHOTS to keep them.
    [Fact]
    public void Pictures_of_the_card() => OnSta(_ =>
    {
        var frozen = "カナリアの削除を検知しました。対象プロセスはフリーズしております（3 件の全部。12:41 に確認）";
        (string Name, DetectionCardContent Content)[] cases =
        [
            ("card_05_judging", new(CardEdge.Judging, DetectionCardContent.JudgingWords, DetectionCardContent.PlaceHead + @"D:\Data")),
            ("card_06_frozen", new(CardEdge.Frozen, frozen)),
            ("card_07_not_all", new(CardEdge.Caution, "カナリアの削除を検知しました。6 件中 3 件のプロセスをフリーズしております（12:41 に確認）。3 件はフリーズを確認できておりません")),
            ("card_08_unknown", new(CardEdge.Caution, DetectionViewModel.UnknownCulprit)),
            ("card_longest", new(CardEdge.Caution, DetectionViewModel.OpenedHead + "1,000 件中 999 件のプロセスをフリーズしております（12:41 に確認）。1 件はフリーズを確認できておりません", null, DetectionMemory.WaitingWords)),
            ("card_opened", new(CardEdge.Frozen, DetectionViewModel.OpenedHead + "対象プロセスはフリーズしております（3 件の全部。12:41 に確認）", null, DetectionMemory.WaitingWords)),
        ];
        var dir = Environment.GetEnvironmentVariable("CCC_UI_SHOTS");
        foreach (var (name, content) in cases)
        {
            var view = new DetectionCardView(() => { }, () => { });
            view.Update(content);
            view.Measure(new System.Windows.Size(DetectionCardView.CardWidth, double.PositiveInfinity));
            var size = view.DesiredSize;
            view.Arrange(new Rect(size));
            view.UpdateLayout();
            Assert.Equal(DetectionCardView.CardWidth, size.Width);
            Assert.InRange(size.Height, DetectionCardView.CardHeight, 260);
            // nothing is cut: every sentence got the height it asks for, and ends inside the card
            foreach (var text in All<TextBlock>(view).Where(t => t.Visibility == Visibility.Visible && t.Text.Length > 0))
            {
                var box = text.TransformToAncestor(view).TransformBounds(new Rect(text.RenderSize));
                Assert.True(box.Bottom <= size.Height && box.Right <= size.Width, name + ": " + text.Text);
                Assert.True(text.RenderSize.Height + 0.5 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom, name + " cut: " + text.Text);
            }
            if (dir is { Length: > 0 }) Offscreen.SavePng(view, size.Width, size.Height, Path.Combine(dir, name + ".png"), 2);
        }
    });

    [Fact]
    public void U2_while_no_answer_comes_the_window_keeps_the_names_and_the_buttons() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        var w = b.OpenedWindow();
        var before = Texts(w.Shell);
        Assert.Contains(before, t => t.StartsWith("rm.exe", StringComparison.Ordinal));
        var buttons = All<Button>(w.Shell.Footer!).ToList();

        b.Tray.Apply(Late);
        var texts = Texts(w.Shell);
        var at = TimeZoneInfo.ConvertTime(T0, TimeZoneInfo.Local).ToString("HH:mm");
        Assert.Contains(DetectionMemory.WaitingWords + "（" + at + " の時点の内容です）", texts);
        foreach (var t in before) Assert.Contains(t, texts);
        Assert.Equal(Answers, Buttons(w.Shell));
        Assert.Equal(buttons, All<Button>(w.Shell.Footer!).ToList());   // the very same buttons: a press is not lost
        Assert.True(w.HasDetection);

        b.Tray.Apply(Alert);
        Assert.Equal(before, Texts(w.Shell));
    });

    [Fact]
    public void U2_an_answer_that_has_no_detection_shows_the_window_as_before() => OnSta(b =>
    {
        b.Tray.Apply(Alert);
        var w = b.OpenedWindow();
        b.Tray.Apply(Answer(ServiceCondition.Watching));
        Assert.Contains(DetectionViewModel.InvestigatingLine, Texts(w.Shell));
        Assert.Empty(Buttons(w.Shell));
        Assert.False(w.HasDetection);
        b.Tray.Apply(Late);
        Assert.Contains(DetectionViewModel.InvestigatingLine, Texts(w.Shell));
        Assert.False(w.HasDetection);
    });

    [Fact]
    public void U2_the_scene_where_the_canary_speaks_says_it_too() => OnSta(b =>
    {
        b.Tray.Apply(Answer(ServiceCondition.Alert, Rm, Party("bash.exe", 90, false, "元のエージェント")));
        var w = b.OpenedWindow();
        Assert.True(w.Shell.ShowBand);
        b.Tray.Apply(Late);
        var at = TimeZoneInfo.ConvertTime(T0, TimeZoneInfo.Local).ToString("HH:mm");
        Assert.Contains(DetectionMemory.WaitingWords + "（" + at + " の時点の内容です）", Texts(w.Shell));
        Assert.Contains(Texts(w.Shell), t => t.StartsWith("bash.exe", StringComparison.Ordinal));
        Assert.Equal(Answers, Buttons(w.Shell));
    });

    // The pictures (no window is shown): scene 06 and scene 07 while the answer is late. Set CCC_UI_SHOTS to keep them.
    [Fact]
    public void U2_pictures_while_the_answer_is_late() => OnSta(b =>
    {
        var dir = Environment.GetEnvironmentVariable("CCC_UI_SHOTS");
        if (dir is not { Length: > 0 }) return;
        b.Tray.Apply(Alert);
        b.OpenedWindow();
        b.Tray.Apply(Late);
        Offscreen.SaveShell(b.Window.Shell, Path.Combine(dir, "det_06_waiting_for_answer.png"));
        b.Tray.Apply(Answer(ServiceCondition.Alert, Rm, Party("bash.exe", 90, false, "元のエージェント")));
        b.Tray.Apply(Late);
        Offscreen.SaveShell(b.Window.Shell, Path.Combine(dir, "det_07_waiting_for_answer.png"));
    });
}
