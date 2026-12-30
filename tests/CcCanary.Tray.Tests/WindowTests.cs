using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using Button = System.Windows.Controls.Button;
using Size = System.Windows.Size;
using Point = System.Windows.Point;

namespace CcCanary.Tray.Tests;

// The windows are built and their buttons pressed without ever being shown (no Show(), nothing on the screen).
// Pressing never starts the real CcCanary.Window.exe: the windows that start it take a launcher from here, and the status window only raises its events.
// Nothing here talks to a pipe or starts the tray.
// Set CCC_UI_SHOTS to a folder to keep the pictures; otherwise they go to a folder of their own under %TEMP%.
public class WindowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 12, 40, 0, TimeSpan.Zero);

    private static void OnSta(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failed = e; } });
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

    private static string Name(Button b) => System.Windows.Automation.AutomationProperties.GetName(b);

    // The buttons of one part of a window (not the title bar, not the left column).
    private static List<Button> Buttons(UIElement? part) => part is null ? [] : part is Button b ? [b] : All<Button>(part).ToList();
    private static List<string> Names(UIElement? part) => Buttons(part).Select(Name).ToList();
    private static List<string> Texts(CanaryShell shell) =>
        new[] { shell.Header, shell.Body, shell.Footer }.Where(p => p != null).SelectMany(p => (p is TextBlock t ? [t] : Array.Empty<TextBlock>()).Concat(All<TextBlock>(p!))).Select(t => t.Text).ToList();

    private static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static string Shot(string name) => Path.Combine(
        Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots"), name + ".png");

    private static void Save(PageView w, string name) => Offscreen.SaveShell(w.Shell, Shot(name));

    // Laid out by Save: the text is there, shown, has its full height and lies inside the picture.
    private static void AssertDrawn(PageView w, string text)
    {
        var t = All<TextBlock>(w.Shell.Body!).Single(t => t.Text == text);
        Assert.Equal(Visibility.Visible, t.Visibility);
        var at = t.TransformToAncestor(w.Shell).TransformBounds(new System.Windows.Rect(0, 0, t.ActualWidth, t.ActualHeight));
        Assert.True(at.Width > 0 && at.Height > 0 && at.Left >= 0 && at.Top >= 0 && at.Right <= w.Shell.ActualWidth && at.Bottom <= w.Shell.ActualHeight, at + " in " + w.Shell.ActualWidth + "x" + w.Shell.ActualHeight);
        t.Measure(new System.Windows.Size(t.ActualWidth, double.PositiveInfinity));
        Assert.True(t.ActualHeight >= t.DesiredSize.Height - t.Margin.Top - t.Margin.Bottom - 0.5, "cut: " + t.ActualHeight + " < " + t.DesiredSize.Height);
    }

    private static PlaceStatus Place(string path, PlaceState state = PlaceState.P2Watching, int usable = 256) => new(path, state, usable, 256, T0);

    private static readonly PlaceStatus[] SixPlaces =
    [
        Place(@"C:\Projects"), Place(@"D:\Data"), Place(@"D:\Work\Reports"), Place(@"D:\Photos"), Place(@"E:\Backup"), Place(@"F:\Shared"),
    ];

    private static StatusViewModel Status(ServiceCondition condition, PlaceStatus[] places, bool? passwordSet = true) =>
        StatusViewModel.FromResponse(new StatusResponse(OverallState.S3Watching, condition, OverallStatusCalculator.TrayFor(condition), places, CanaryShell.ProductVersion, T0, PasswordSet: passwordSet), TimeZoneInfo.Utc);

    private static DetectionViewModel Detection(StoppedParty[] parties, string? attribution = "Unique") => DetectionViewModel.From(
        DetectionFactsReader.From(new StatusResponse(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "t", T0, parties, attribution)), TimeZoneInfo.Utc);

    private static StoppedParty Party(string name, int pid, bool frozen, string role = "主") => new(name, pid, T0, role, frozen);

    // ---- detection ----

    [Fact]
    public void The_detection_window_has_the_answer_buttons_and_each_passes_its_operation()
    {
        OnSta(() =>
        {
            var passed = new List<string?>();
            var w = new DetectionWindow { Launch = a => { passed.Add(a); return null; } };
            var facts = new DetectionFacts(1, 0, T0, new CountRecord(false, false, 0, 0, null), T0, null, null,
                [new UnstoppableSubject("p", UnstoppableReason.Unknown)]);
            var vm = DetectionViewModel.From(facts, TimeZoneInfo.Utc);

            w.Update(vm);
            var first = Buttons(w.Shell.Footer);
            w.Update(vm);   // the next poll keeps the same buttons
            w.Update(vm with { StopLine = "another minute" });   // and so does a changed sentence
            var buttons = Buttons(w.Shell.Footer);

            Assert.Equal(first, buttons);
            Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, DetectionViewModel.ConfirmButton], buttons.Select(Name));
            foreach (var b in buttons) Press(b);
            Assert.Equal([ConfirmArgs.Terminate, ConfirmArgs.Unfreeze, null], passed);
        });
    }

    [Fact]
    public void The_detection_window_has_no_button_while_the_opponent_is_still_looked_for()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            w.Update(DetectionViewModel.From(null, TimeZoneInfo.Utc));
            Assert.Empty(Buttons(w.Shell.Footer));
            Assert.Empty(Buttons(w.Shell.Body));
            Assert.Contains(DetectionViewModel.InvestigatingLine, Texts(w.Shell));
            Save(w, "det_00_investigating");
        });
    }

    [Fact]
    public void All_frozen_is_scene_06_with_no_guess_about_the_program()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            w.Update(Detection([Party("claude.exe", 18420, true, "元のエージェント"), Party("cmd.exe", 19836, true, "子孫"), Party("powershell.exe", 20144, true)]));
            Assert.Contains(DetectionWindow.HeadlineAllFrozen, Texts(w.Shell));
            Assert.Contains("プロセス：フリーズ（3 件）", Texts(w.Shell));
            Assert.DoesNotContain(DetectionViewModel.ClassifyingLine, Texts(w.Shell));
            Assert.False(w.Shell.ShowBand);
            Assert.Equal(CanaryTone.Alert, w.Tone);
            Save(w, "det_06_all_frozen");
        });
    }

    [Fact]
    public void Some_that_cannot_be_stopped_is_scene_07_and_each_has_what_to_do()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            var facts = new DetectionFacts(6, 3, T0, new CountRecord(false, false, 0, 0, null), T0, null, null,
                [new("共有", UnstoppableReason.Share), new("MsMpEng.exe", UnstoppableReason.Defender), new("backup.exe", UnstoppableReason.Privilege)]);
            var vm = DetectionViewModel.From(facts, TimeZoneInfo.Utc);
            w.Update(vm);
            Assert.True(w.Shell.ShowBand);
            var texts = Texts(w.Shell);
            Assert.Contains(vm.StopLine, texts);
            foreach (var s in vm.Subjects) { Assert.Contains(s.Text, texts); foreach (var a in s.Actions) Assert.Contains(a, texts); }
            Save(w, "det_07_not_all_stopped");
        });
    }

    [Fact]
    public void An_unknown_culprit_is_scene_08()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            var vm = Detection([Party("claude.exe", 100, true, "登録のエージェント"), Party("codex.exe", 200, true, "登録のエージェント")], "Unknown");
            Assert.True(vm.CulpritUnknown);
            w.Update(vm);
            var texts = Texts(w.Shell);
            Assert.Contains(DetectionWindow.HeadlineUnknown, texts);
            Assert.DoesNotContain(DetectionWindow.HeadlineAllFrozen, texts);
            // The sentence that is the headline is not said twice; the rest of the line is all there.
            Assert.Contains(vm.AttributionLine![(DetectionWindow.HeadlineUnknown.Length + 1)..], texts);
            Assert.DoesNotContain(vm.AttributionLine, texts);
            foreach (var o in vm.Opponents!) Assert.Contains(o, texts);
            Save(w, "det_08_unknown_culprit");
            Assert.False(Detection([Party("a.exe", 1, true)]).CulpritUnknown);
        });
    }

    [Fact]
    public void An_unknown_opener_of_scene_08_is_not_called_a_deleter()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            var facts = new DetectionFacts(1, 1, T0, new CountRecord(false, false, 0, 0, null), T0, null, null, [],
                [Party("claude.exe", 100, true, "登録のエージェント")], "Unknown", OpenedOnly: true);
            var vm = DetectionViewModel.From(facts, TimeZoneInfo.Utc);
            w.Update(vm);
            var texts = Texts(w.Shell);
            Assert.Contains(DetectionWindow.HeadlineOpenerUnknown, texts);
            Assert.DoesNotContain(texts, t => t.Contains("削除の主", StringComparison.Ordinal));
            Assert.Contains(vm.AttributionLine![(DetectionWindow.HeadlineOpenerUnknown.Length + 1)..], texts);
            Assert.DoesNotContain(vm.AttributionLine, texts);
        });
    }

    private static bool ShowsFreeze(DetectionWindow w) =>
        All<Border>(w.Shell.Body!).Any(b => b.Background is System.Windows.Media.ImageBrush i && ReferenceEquals(i.ImageSource, Art.Freeze));

    [Fact]
    public void The_freeze_picture_stands_only_where_everybody_was_confirmed_frozen()
    {
        OnSta(() =>
        {
            var frozen = Detection([Party("powershell.exe", 38572, true)]);
            var many = Detection([.. Enumerable.Range(1, 14).Select(i => Party("claude.exe", 1000 + i, true, "子孫"))]);
            var opened = DetectionViewModel.From(new DetectionFacts(1, 1, T0, new CountRecord(false, false, 0, 0, null), T0, null, null, [],
                [Party("Notepad.exe", 100, true)], "Unique", OpenedOnly: true), TimeZoneInfo.Utc);
            foreach (var (vm, name, shown) in new[]
            {
                (frozen, "det_141_frozen", true), (many, "det_141_many", true), (opened, "det_141_opened", true),
                (frozen with { StaleLine = "前の答え" }, "det_141_stale", false),
                (Detection([Party("a.exe", 1, true), Party("b.exe", 2, false)]), "det_141_not_all", false),
                (Detection([Party("a.exe", 1, false)]), "det_141_none", false),
                (Detection([]), "det_141_nobody", false),
                (Detection([Party("claude.exe", 1, true)], "Unknown"), "det_141_unknown", false),
                (Detection([Party("a.exe", 1, true, "候補"), Party("b.exe", 2, true, "候補")], "Multiple"), "det_141_multiple", false),
                (Detection([Party("a.exe", 1, true), Party("claude.exe", 2, true, "登録のエージェント")]), "det_141_registered", false),
                (DetectionViewModel.From(null, TimeZoneInfo.Utc), "det_141_investigating", false),
            })
            {
                var w = new DetectionWindow();
                w.Update(vm);
                Assert.True(shown == ShowsFreeze(w), name);
                foreach (var o in vm.Opponents ?? []) Assert.Contains(o, Texts(w.Shell));
                Save(w, name);
            }
            // from frozen to not: the picture goes away in the same window
            var one = new DetectionWindow();
            one.Update(frozen);
            one.Update(Detection([Party("powershell.exe", 38572, true), Party("cmd.exe", 5, false)]));
            Assert.False(ShowsFreeze(one));
        });
    }

    [Fact]
    public void The_three_answers_of_the_detection_window_fit_the_smallest_window()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            w.Update(Detection([Party("claude.exe", 100, true)]));
            ButtonsFit(w.Shell, 3);
            // 1.4.1: red ends, cyan lets go, the rest is quiet
            string Fill(string name) => ((System.Windows.Media.SolidColorBrush)Buttons(w.Shell.Footer).Single(b => Name(b) == name).Background).Color.ToString();
            Assert.Equal("#FFD32F3A", Fill(DetectionViewModel.TerminateButton));
            Assert.Equal("#FF2FC4DB", Fill(DetectionViewModel.UnfreezeButton));
            Assert.Equal(((System.Windows.Media.SolidColorBrush)w.Shell.FindResource("Cc.Button")).Color.ToString(), Fill(DetectionViewModel.ConfirmButton));
            // 1.4.1: in one row (a second row takes the room of the picture)
            Assert.Single(Buttons(w.Shell.Footer).Select(b => Math.Round(b.TransformToAncestor(w.Shell).Transform(new Point(0, 0)).Y)).Distinct());
        });
    }

    // The buttons at the window's smallest size: all inside it, none cut, none over another.
    private static void ButtonsFit(CanaryShell shell, int count)
    {
        double w = Metrics.DesignWidth * shell.ContentScale, h = Metrics.DesignHeight * shell.ContentScale;
        shell.Measure(new Size(w, h));
        shell.Arrange(new Rect(0, 0, w, h));
        shell.UpdateLayout();
        var buttons = Buttons(shell.Footer).ToList();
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

    // ---- status ----

    [Fact]
    public void The_status_window_has_no_password_button_while_the_service_does_not_answer()
    {
        OnSta(() =>
        {
            var opened = 0;
            var w = new StatusWindow { OpenServices = () => opened++ };
            w.Update(StatusViewModel.FromResponse(null, TimeZoneInfo.Utc));
            Assert.Equal([StatusWindow.ServicesButton], Names(w.Shell.Footer));
            Assert.DoesNotContain(Names(w.Shell.Body), n => n == StatusViewModel.PasswordButton || n == StatusWindow.GuideButton);
            Press(Buttons(w.Shell.Footer)[0]);
            Assert.Equal(1, opened);
            Save(w, "status_14_disconnected");
        });
    }

    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 6, true)]
    [InlineData(true, 0, true)]
    [InlineData(null, 0, true)]
    [InlineData(true, 6, false)]
    [InlineData(null, 6, false)]
    public void The_guide_is_offered_first_while_there_is_no_password_or_no_place(bool? passwordSet, int places, bool guide)
    {
        OnSta(() =>
        {
            int guided = 0, added = 0;
            var w = new StatusWindow { GuideRequested = () => guided++, AddPlaceRequested = () => added++ };
            w.Update(Status(places == 0 ? ServiceCondition.Partial : ServiceCondition.Watching, SixPlaces.Take(places).ToArray(), passwordSet));

            var body = Buttons(w.Shell.Body);
            var footer = Buttons(w.Shell.Footer);
            Assert.Equal(guide, body.Any(b => Name(b) == StatusWindow.GuideButton));
            if (guide)
            {
                Assert.Equal(StatusWindow.GuideButton, Name(body[0]));
                Press(body[0]);
                Assert.Equal(1, guided);
                Assert.Equal(passwordSet == false ? StatusViewModel.PasswordGuide : StatusViewModel.PlaceGuide, All<TextBlock>(w.Shell.Body!).Take(2).Last().Text);   // the button's own words, then the sentence beside it
            }
            // the settings and the password are on the settings screen only (1.4.2)
            Assert.DoesNotContain(footer, b => Name(b) == StatusViewModel.PasswordButton || Name(b) == PageNav.Detail);
            // without a password nothing can be added yet: only the guide is offered
            if (passwordSet == false) Assert.DoesNotContain(footer, b => Name(b) == StatusWindow.AddButton);
            else Press(Assert.Single(footer, b => Name(b) == StatusWindow.AddButton));
            Assert.Equal(passwordSet == false ? 0 : 1, added);
            if (places == 0) Save(w, passwordSet == false ? "status_00_first_password" : "status_00_first_place");
        });
    }

    [Fact]
    public void Each_place_can_be_opened_and_removed_and_the_next_poll_keeps_the_buttons()
    {
        OnSta(() =>
        {
            var opened = new List<string>();
            var removed = new List<string>();
            var w = new StatusWindow { OpenFolder = opened.Add, RemovePlaceRequested = removed.Add };
            var vm = Status(ServiceCondition.Watching, SixPlaces);
            w.Update(vm);
            var first = Buttons(w.Shell.Body);
            w.Update(vm with { ServiceLine = "later" });
            Assert.Equal(first, Buttons(w.Shell.Body));
            Assert.Contains("later", Texts(w.Shell));
            Press(first.First(b => Name(b) == StatusWindow.OpenButton));
            Press(first.First(b => Name(b) == StatusWindow.RemoveButton));
            Assert.Equal([@"C:\Projects"], opened);
            Assert.Equal([@"C:\Projects"], removed);
            Assert.Equal(6, first.Count(b => Name(b) == StatusWindow.RemoveButton));
            w.Update(vm);
            Save(w, "status_01_watching");
        });
    }

    [Fact]
    public void Places_that_are_not_fully_watched_are_listed_with_their_reasons()
    {
        OnSta(() =>
        {
            var w = new StatusWindow();
            var vm = Status(ServiceCondition.Partial,
            [
                Place(@"C:\Projects"), Place(@"D:\Data", PlaceState.P3PartialGap, 250), Place(@"E:\", PlaceState.P7Unknown, 0),
                Place(@"D:\Work\A very long folder name that goes on and on\and one more level below it\Reports", PlaceState.P4CannotPlace, 0),
            ]) with { ElevationNotice = CcCanary.Core.Elevation.ElevationWording.NoPromptHeadline };
            w.Update(vm);
            var texts = Texts(w.Shell);
            Assert.Contains("欠けている場所と理由", texts);
            foreach (var g in vm.Gaps) Assert.Contains(g.Path + "　" + g.GapReason, texts);
            Assert.Contains(vm.ElevationNotice, texts);
            Save(w, "status_14_partial");
        });
    }

    [Fact]
    public void The_uac_notice_has_its_two_buttons_and_goes_when_it_is_agreed_to()
    {
        OnSta(() =>
        {
            int agreed = 0, fixes = 0;
            var w = new StatusWindow { NoticeAgreed = () => agreed++, NoticeFixRequested = () => fixes++ };
            var vm = Status(ServiceCondition.Watching, SixPlaces.Take(2).ToArray());
            w.Update(vm with { ElevationNotice = CcCanary.Core.Elevation.ElevationWording.NoPromptHeadline });
            Save(w, "status_142_notice");
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == StatusWindow.AgreeButton));
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == StatusWindow.FixButton));
            Assert.Equal((1, 1), (agreed, fixes));
            w.Update(vm);
            Assert.DoesNotContain(Buttons(w.Shell.Body), b => Name(b) == StatusWindow.AgreeButton);
        });
    }

    [Fact]
    public void Agreeing_is_kept_for_the_next_start_and_forgotten_when_asked()
    {
        using var temp = new OwnTemp();
        var path = Path.Combine(temp.Path_, "sub", "agreed.txt");
        var a = new NoticeAgreement(path);
        Assert.False(a.Agreed);
        a.Agree();
        Assert.True(a.Agreed);
        Assert.True(new NoticeAgreement(path).Agreed);
        a.Forget();
        Assert.False(a.Agreed);
        Assert.False(new NoticeAgreement(path).Agreed);
    }

    [Fact]
    public void Judging_and_alert_take_the_warning_colours()
    {
        OnSta(() =>
        {
            var w = new StatusWindow();
            w.Update(Status(ServiceCondition.Confirming, SixPlaces));
            Assert.Equal(CanaryTone.Alert, w.Tone);
            Assert.True(w.Shell.ShowBand);
            Assert.Contains(StatusWindow.ConfirmingLine, Texts(w.Shell));
            Assert.Empty(Buttons(w.Shell.Footer));
            Save(w, "status_05_confirming");

            var asked = 0;
            w.DetectionRequested = () => asked++;
            w.Update(Status(ServiceCondition.Alert, [Place(@"D:\Data", PlaceState.P6RangCleaning)]));
            Assert.False(w.Shell.ShowBand);
            Press(Assert.Single(Buttons(w.Shell.Footer), b => Name(b) == StatusWindow.DetectionButton));
            Assert.Equal(1, asked);
            Save(w, "status_alert");

            w.Update(Status(ServiceCondition.Watching, SixPlaces));
            Assert.Equal(CanaryTone.Normal, w.Tone);
        });
    }

    // ---- places, settings ----

    [Fact]
    public void Adding_a_place_hands_the_chosen_folder_to_the_window_exe()
    {
        using var temp = new OwnTemp();
        var root = temp.Path_;
        foreach (var d in new[] { "Assets", "Build", "Docs", "Source" }) Directory.CreateDirectory(Path.Combine(root, d));
        OnSta(() =>
        {
            var passed = new List<string?>();
            string? pick = null;
            var w = new AddPlaceWindow { PickFolder = () => pick, Launch = a => { passed.Add(a); return null; } };
            var buttons = Buttons(w.Shell.Body);
            var place = Assert.Single(buttons, b => Name(b) == AddPlaceWindow.PlaceButton);
            var choose = Assert.Single(buttons, b => Name(b) == AddPlaceWindow.PickButton);
            Assert.False(place.IsEnabled);
            Press(choose);   // the person gave up
            Assert.Null(w.Folder);
            Assert.False(place.IsEnabled);
            Save(w, "add_00_empty");
            AssertDrawn(w, StatusViewModel.RenameNote);

            pick = root;
            Press(choose);
            Assert.True(place.IsEnabled);
            var texts = Texts(w.Shell);
            Assert.Contains("Assets", texts);
            Assert.Contains("1000c で始まる別の物　なし", texts);
            Press(place);
            Assert.Equal([ConfirmArgs.ForPlace(ConfirmMode.AddPlace, root)], passed);
            Assert.Contains(AddPlaceWindow.Launched, Texts(w.Shell));

            w.Launch = _ => "昇格が取り消されました";
            Press(place);
            Assert.Contains("昇格が取り消されました", Texts(w.Shell));
            w.Choose(root);
            // The picture is kept with an ordinary folder name: the temporary folder's path holds the account's name.
            All<TextBlock>(w.Shell.Body!).Single(t => t.Text == root).Text = @"C:\Projects";
            Save(w, "add_01_chosen");
        });
    }

    [Fact]
    public void A_drive_root_is_offered_first_and_gets_the_two_folders_only()
    {
        OnSta(() =>
        {
            // Q: is not a drive of this PC, and the listing is the test's own: no drive root is read, and nothing is started.
            var passed = new List<string?>();
            var read = new List<string>();
            var w = new AddPlaceWindow(@"Q:\")
            {
                Launch = a => { passed.Add(a); return null; },
                Look = p => { read.Add(p); return new FolderLook(["Data", "Users"], 0); },
                PickFolder = () => @"Q:\Data",
            };
            const string file = "ファイル 1 つ　1000c000.txt";
            var texts = Texts(w.Shell);
            Assert.Contains("いちばんのおすすめ：Q ドライブの直下（Q:\\）", texts);
            Assert.Contains("Q ドライブを丸ごと消そうとする動きに、先頭に置いた囮で気づきます。中のフォルダだけを狙った削除には気づきません", texts);
            bool FileShown() => All<TextBlock>(w.Shell.Body!).Single(t => t.Text == file).Visibility == Visibility.Visible;

            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == "Q ドライブの直下を選ぶ"));
            Assert.Equal(@"Q:\", w.Folder);
            Assert.Empty(passed);   // choosing places nothing
            Assert.Equal([@"Q:\"], read);
            Assert.False(FileShown());
            Assert.Contains(AddPlaceWindow.PlacedFolders, Texts(w.Shell));
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PlaceButton));
            Assert.Equal(["場所を足す \"Q:\\\\\""], passed);
            Save(w, "add_05_root_launched");   // the tallest this screen gets: the message under everything
            AssertDrawn(w, StatusViewModel.RenameNote);
            AssertDrawn(w, AddPlaceWindow.Launched);

            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PickButton));
            Assert.True(FileShown());
            w.Choose(@"Q:\");
            w.Reset();
            Assert.True(FileShown());

            w.Choose(@"Q:\");
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PlaceButton));
            w.Update([Place(@"Q:\")]);
            var said = Texts(w.Shell);
            Assert.Contains("Q ドライブの直下", said);
            Assert.Contains(@"Q:\", said);
        });
    }

    [Fact]
    public void The_drive_root_of_Windows_is_drawn_as_offered_and_as_listed()
    {
        OnSta(() =>
        {
            // For the pictures only: "C:\" is text on the screen here. The listing is made up and no button that sends it is pressed.
            var w = new AddPlaceWindow(@"C:\") { Launch = _ => null, Look = _ => new FolderLook(["Program Files", "ProgramData", "Users", "Windows"], 0) };
            Save(w, "add_03_root_offered");
            w.Choose(@"C:\");
            Save(w, "add_04_root_chosen");
            var status = new StatusWindow();
            status.Update(Status(ServiceCondition.Watching, [Place(@"C:\"), Place(@"C:\Data")]));
            Assert.Contains("C ドライブの直下", Texts(status.Shell));
            Assert.Contains(@"C:\", Texts(status.Shell));
            Save(status, "status_10_root");
        });
    }

    [Fact]
    public void Explorer_is_given_a_drive_root_without_quotes()
    {
        Assert.Equal(@"Q:\", StatusWindow.ExplorerArguments(@"Q:\"));
        Assert.Equal("\"Q:\\My Folder\"", StatusWindow.ExplorerArguments(@"Q:\My Folder"));
    }

    [Fact]
    public void A_folder_is_described_only_as_far_as_it_can_be_read()
    {
        using var temp = new OwnTemp();
        var root = temp.Path_;
        Directory.CreateDirectory(Path.Combine(root, "1000c000"));
        Directory.CreateDirectory(Path.Combine(root, "Docs"));
        File.WriteAllText(Path.Combine(root, "1000cabc.txt"), "");
        var look = FolderLook.Read(root);
        Assert.Equal(["Docs"], look.Folders!);
        Assert.Equal(2, look.Alike);
        var gone = FolderLook.Read(Path.Combine(root, "no-such-folder"));
        Assert.Null(gone.Folders);
        Assert.Null(gone.Alike);
    }

    [Fact]
    public void The_detail_settings_keep_what_was_typed_and_pass_it_on()
    {
        OnSta(() =>
        {
            var passed = new List<(string, string, string)>();
            var asked = 0;
            var tutorial = 0;
            var w = new DetailSettingsWindow { ChangeRequested = (b, a, d) => passed.Add((b, a, d)), PasswordRequested = () => asked++, TutorialRequested = () => tutorial++ };
            var vm = AttributionSettingsViewModel.From(new StatusResponse(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching, [], "t", T0,
                AttributionWindow: new CcCanary.Core.Settings.AttributionSettings(1000, 100, 3000)));
            w.Update(vm, true);
            var password = Assert.Single(Buttons(w.Shell.Body), b => Name(b) == StatusViewModel.PasswordButton);
            Assert.True(password.IsEnabled);
            // folded at the very end of the screen, and folded again when the screen is left
            Assert.False(Shown(password));
            var more = Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AttributionSettingsWording.MoreButton);
            Assert.True(Shown(more));
            Press(more);
            Assert.True(Shown(password));
            Assert.False(Shown(more));
            Press(password);
            Assert.Equal(1, asked);
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == StatusWindow.GuideButton));
            Assert.Equal(1, tutorial);
            Save(w, "detail_settings_others");
            w.OnLeft();
            Assert.False(Shown(password));
            Assert.True(Shown(more));
            var boxes = All<TextBox>(w.Shell.Body!).ToList();
            Assert.Equal(["1000", "100", "3000"], boxes.Select(b => b.Text));
            boxes[0].Text = "1500";
            w.Update(vm, true);
            Assert.Equal("1500", boxes[0].Text);
            var change = Assert.Single(Buttons(w.Shell.Body), b => Name(b) == "" ? (string)b.Content == AttributionSettingsWording.ChangeButton : Name(b) == AttributionSettingsWording.ChangeButton);
            Press(change);
            Assert.Equal([("1500", "100", "3000")], passed);
            Save(w, "detail_settings");
            var notice = CcCanary.Core.Elevation.ElevationWording.NoPromptHeadline;
            w.Update(vm, true, notice);
            var said = Assert.Single(All<TextBlock>(w.Shell.Body!), t => t.Text == notice);
            Assert.True(Shown(said));
            var fixes = 0;
            w.NoticeFixRequested = () => fixes++;
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == StatusWindow.FixButton));
            Assert.Equal(1, fixes);
            Assert.IsAssignableFrom<ScrollViewer>(w.Shell.Body).ScrollToEnd();
            Save(w, "detail_settings_pc");
            w.Update(vm, true);
            Assert.False(Shown(said));
            w.ShowMessage(AttributionSettingsWording.NoChange, true);
            w.Update(AttributionSettingsViewModel.From(null), true);   // an older service: no values, but the password can be changed
            Assert.False(change.IsEnabled);
            Assert.True(password.IsEnabled);
            w.Update(AttributionSettingsViewModel.From(null), false);
            Assert.False(password.IsEnabled);
            Save(w, "detail_settings_no_service");
        });
    }

    // Not collapsed, nor inside something collapsed (the window is never shown in a test).
    private static bool Shown(DependencyObject? e)
    {
        for (; e is not (null or Window); e = LogicalTreeHelper.GetParent(e))
            if (e is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    // A folder of this test's own under %TEMP%, taken away when the test ends.
    private sealed class OwnTemp : IDisposable
    {
        public string Path_ { get; } = Directory.CreateTempSubdirectory("ccc-tray-test-").FullName;
        public void Dispose() => Directory.Delete(Path_, true);
    }

    private static PlaceStatus[] Listed(string path, PlaceState state) => [Place(path, state, state == PlaceState.P2Watching ? 256 : 0)];

    [Theory]
    [InlineData(PlaceState.P2Watching, AddPlaceWindow.Started)]
    [InlineData(PlaceState.P3PartialGap, AddPlaceWindow.StartedWithGaps)]
    [InlineData(PlaceState.P4CannotPlace, AddPlaceWindow.NotPlaced)]
    public void Once_the_service_lists_the_folder_the_result_is_said_with_a_way_home(PlaceState state, string headline)
    {
        OnSta(() =>
        {
            var asked = new List<NavPage>();
            var w = new AddPlaceWindow { Launch = _ => null, PageRequested = asked.Add };
            w.Update([]);
            w.Choose(@"c:\projects\");   // another spelling of the folder the service will list
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PlaceButton));
            w.Update(null);                                   // no answer: nothing is concluded
            w.Update([]);                                     // not listed yet
            w.Update(Listed(@"C:\Projects", PlaceState.P1Inspecting));   // listed, nothing placed yet
            Assert.False(w.ShowsResult);
            Assert.Contains(AddPlaceWindow.Checking, Texts(w.Shell));

            w.Update(Listed(@"C:\Projects", state));
            Assert.True(w.ShowsResult);
            var texts = All<TextBlock>(w.Shell).Select(t => t.Text).ToList();
            Assert.Contains(headline, texts);
            Assert.Contains("Projects", texts);
            if (state == PlaceState.P2Watching) Save(w, "add_02_done");
            Press(Assert.Single(Buttons(w.Shell.Footer), b => Name(b) == AddPlaceWindow.HomeButton));
            Assert.Equal([NavPage.Home], asked);

            Press(Assert.Single(Buttons(w.Shell.Footer), b => Name(b) == AddPlaceWindow.MoreButton));
            Assert.False(w.ShowsResult);
            Assert.Null(w.Folder);
            Assert.Empty(Buttons(w.Shell.Footer));
            Assert.Contains(AddPlaceWindow.NothingPicked, Texts(w.Shell));
        });
    }

    [Fact]
    public void A_folder_already_listed_or_a_refused_start_is_not_called_started()
    {
        OnSta(() =>
        {
            var w = new AddPlaceWindow { Launch = _ => null };
            w.Update(Listed(@"C:\Projects", PlaceState.P2Watching));
            w.Choose(@"C:\Projects");
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PlaceButton));
            w.Update(Listed(@"C:\Projects", PlaceState.P2Watching));
            Assert.False(w.ShowsResult);

            w.Launch = _ => "昇格が取り消されました";
            w.Choose(@"D:\Data");
            Press(Assert.Single(Buttons(w.Shell.Body), b => Name(b) == AddPlaceWindow.PlaceButton));
            w.Update(Listed(@"D:\Data", PlaceState.P2Watching));
            Assert.False(w.ShowsResult);
        });
    }

    [Fact]
    public void The_screen_says_what_one_place_gets_from_the_plan()
    {
        OnSta(() =>
        {
            var texts = Texts(new AddPlaceWindow().Shell);
            Assert.Contains("フォルダ 2 つ　1000c000 と " + CcCanary.Core.Decoys.DecoyPlan.TailName, texts);
            Assert.Contains("ファイル 1 つ　1000c000.txt", texts);
            Assert.Contains("1000c000 の中に囮のファイル 256 個", texts);
        });
    }

    // ---- the left column and moving between the screens ----

    private static List<string> Column(PageView w) => w.Shell.NavigationButtons.Select(Name).ToList();
    private static string Lit(PageView w) => Name(Assert.Single(w.Shell.NavigationButtons, b => ((Grid)b.Content).Children.Count > 1));

    private static PageView Make(NavPage page) => page switch
    {
        NavPage.AddPlace => new AddPlaceWindow(),
        NavPage.Detail => new DetailSettingsWindow(),
        NavPage.Detection => new DetectionWindow(),
        NavPage.History => new HistoryWindow(() => new TaskCompletionSource<StatusReadResult>().Task, _ => new TaskCompletionSource<HistoryReadResult>().Task, TimeZoneInfo.Utc),
        _ => new StatusWindow(),
    };

    [Fact]
    public void All_five_screens_have_the_same_left_column_and_the_present_one_is_lit()
    {
        OnSta(() =>
        {
            string[] always = [PageNav.Home, PageNav.AddPlace, PageNav.Detail, PageNav.History];
            string[] withDetection = [.. always, PageNav.Detection];
            NavPage[] order = [NavPage.Home, NavPage.AddPlace, NavPage.Detail, NavPage.History, NavPage.Detection];
            foreach (var page in order)
            {
                var w = Make(page);
                var went = new List<NavPage>();
                w.PageRequested = went.Add;
                Assert.Equal(page == NavPage.Detection ? withDetection : always, Column(w));
                w.HasDetection = true;
                Assert.Equal(withDetection, Column(w));
                Assert.Equal(withDetection[Array.IndexOf(order, page)], Lit(w));
                foreach (var b in w.Shell.NavigationButtons) Press(b);
                // every other screen is one press away, the present one goes nowhere
                Assert.Equal(order.Where(p => p != page), went);
                w.HasDetection = false;
                Assert.Equal(page == NavPage.Detection ? withDetection : always, Column(w));
            }
        });
    }

    // Stands for the screen: nothing is shown.
    private sealed class FakeScreen : IPageScreen
    {
        public readonly Dictionary<Window, WindowPlace> Open = [];
        public readonly List<Window> Asked = [];
        /// <summary>Minimized or behind other windows (also while a dialog of its own is in front).</summary>
        public bool Covered;
        public bool IsOpen(Window w) => Open.ContainsKey(w);
        public bool IsSeen(Window w) => Open.ContainsKey(w) && !Covered;
        public WindowPlace? Read(Window w) => Open.GetValueOrDefault(w);
        public void Show(Window w, WindowPlace? at)
        {
            Asked.Add(w);
            Open[w] = at ?? Open.GetValueOrDefault(w) ?? new(0, 0, 1000, 700, false);
        }
    }

    // A screen that counts how often it is told that the person left it.
    private sealed class Counting(NavPage page) : PageView(page)
    {
        public int Left;
        public override void OnLeft() => Left++;
    }

    [Fact]
    public void Moving_changes_only_the_inside_of_the_one_window()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var made = 0;
            var pages = new Pages(p => { made++; return Make(p); }, screen);
            var home = pages.Go(NavPage.Home);
            var window = pages.Window!;
            var closed = 0;
            window.Closed += (_, _) => closed++;
            var moved = new WindowPlace(120, 80, 1200, 800, true);
            screen.Open[window] = moved;

            foreach (var page in new[] { NavPage.AddPlace, NavPage.Detail, NavPage.History, NavPage.Detection, NavPage.Home })
            {
                var view = pages.Go(page);
                Assert.Same(window, pages.Window);
                Assert.Same(view, window.View);
                Assert.Same(view.Shell, window.Content);
                Assert.Same(view.Shell, window.Shell);
                Assert.Equal(view.Title, window.Title);
                Assert.Equal(moved, screen.Open[window]);
            }
            Assert.All(screen.Asked, w => Assert.Same(window, w));
            Assert.Equal(0, closed);
            Assert.Same(home, pages.Current);
            Assert.Equal(5, made);
            Assert.Equal(5, pages.All.Count);
        });
    }

    // A folder dialog is open on the add screen when another screen is chosen (the tray menu, the card of a detection).
    [Fact]
    public void The_answer_of_a_folder_dialog_is_kept_when_another_screen_is_put_in_while_it_is_up()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var pages = new Pages(Make, screen);
            var add = (AddPlaceWindow)pages.Go(NavPage.AddPlace);
            add.Look = _ => new FolderLook([], 0);
            add.PickFolder = () => { pages.Go(NavPage.Detection); return @"E:\picked"; };
            Press(Buttons(add.Shell.Body).Single(b => Name(b) == AddPlaceWindow.PickButton));
            Assert.Equal(NavPage.Detection, pages.Window!.View!.Page);
            Assert.Equal(@"E:\picked", add.Folder);
            Assert.Same(add, pages.Go(NavPage.AddPlace));
            Assert.Contains(@"E:\picked", Texts(pages.Window.Shell));
        });
    }

    [Fact]
    public void Closing_the_window_drops_every_screen_and_the_next_one_opens_at_that_place()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var pages = new Pages(Make, screen);
            var add = pages.Go(NavPage.AddPlace);
            var detail = pages.Go(NavPage.Detail);
            var window = pages.Window!;
            var moved = new WindowPlace(50, 60, 1100, 750, true);
            screen.Open[window] = moved;
            window.Close();
            Assert.Empty(pages.All);
            Assert.Null(pages.Current);
            Assert.Null(pages.Window);
            Assert.False(pages.IsOpen(NavPage.Detail));
            screen.Open.Clear();   // a closed window is not on the screen
            var again = pages.Go(NavPage.Detail);
            Assert.NotSame(detail, again);
            Assert.NotSame(window, pages.Window);
            Assert.NotSame(add, pages.Go(NavPage.AddPlace));
            Assert.Equal(moved, screen.Open[pages.Window!]);
        });
    }

    [Fact]
    public void A_screen_is_told_once_each_time_it_is_left()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var pages = new Pages(p => new Counting(p), screen);
            var home = (Counting)pages.Go(NavPage.Home);
            pages.Go(NavPage.Home);
            Assert.Equal(0, home.Left);
            var detail = (Counting)pages.Go(NavPage.Detail);
            Assert.Equal((1, 0), (home.Left, detail.Left));
            pages.Go(NavPage.Detail);
            pages.Go(NavPage.History);
            Assert.Equal((1, 1), (home.Left, detail.Left));
            pages.Go(NavPage.Home);
            pages.Go(NavPage.Detail);
            Assert.Equal((2, 1), (home.Left, detail.Left));
        });
    }

    // What decides whether a detection is told by a card: only the screen that is in the window, and only while the window is in use.
    [Fact]
    public void Only_the_screen_in_the_window_is_open_and_seen()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var pages = new Pages(Make, screen);
            Assert.False(pages.IsSeen(NavPage.Detection));
            pages.Go(NavPage.Detection);
            Assert.True(pages.IsOpen(NavPage.Detection));
            Assert.True(pages.IsSeen(NavPage.Detection));
            screen.Covered = true;
            Assert.True(pages.IsOpen(NavPage.Detection));
            Assert.False(pages.IsSeen(NavPage.Detection));
            screen.Covered = false;
            pages.Go(NavPage.Home);
            Assert.False(pages.IsOpen(NavPage.Detection));
            Assert.False(pages.IsSeen(NavPage.Detection));
            Assert.True(pages.IsSeen(NavPage.Home));
        });
    }

    [Fact]
    public void The_window_follows_the_colours_of_the_screen_in_it_and_not_of_one_taken_out()
    {
        OnSta(() =>
        {
            var pages = new Pages(Make, new FakeScreen());
            var home = pages.Go(NavPage.Home);
            var window = pages.Window!;
            string Ground() => ((System.Windows.Media.SolidColorBrush)window.Resources[Keys.Ground]).Color.ToString();
            var everyday = Ground();
            home.Tone = CanaryTone.Alert;   // while it is seen
            var warning = Ground();
            Assert.NotEqual(everyday, warning);
            var detail = pages.Go(NavPage.Detail);
            Assert.Equal(everyday, Ground());
            home.Tone = CanaryTone.Normal;
            home.Tone = CanaryTone.Alert;   // behind: nothing is repainted
            Assert.Equal(everyday, Ground());
            pages.Go(NavPage.Home);
            Assert.Equal(warning, Ground());
            pages.Go(NavPage.Detection);
            Assert.Equal(warning, Ground());
            Assert.Equal(CanaryTone.Normal, detail.Tone);
        });
    }

    [Fact]
    public void A_window_is_put_at_the_place_it_is_given()
    {
        OnSta(() =>
        {
            var w = new PageHost();
            WpfPageScreen.Put(w, new WindowPlace(30, 40, 1300, 860, false));
            Assert.Equal((30.0, 40.0, 1300.0, 860.0), (w.Left, w.Top, w.Width, w.Height));
            Assert.Equal(WindowStartupLocation.Manual, w.WindowStartupLocation);
            Assert.Equal(new WindowPlace(30, 40, 1300, 860, false), new WpfPageScreen().Read(w));
        });
    }

    [Theory]
    [InlineData(WindowState.Maximized)]
    [InlineData(WindowState.Normal)]
    public void A_minimized_window_comes_back_as_it_was(WindowState before)
    {
        OnSta(() =>
        {
            var w = new PageHost { WindowState = before };
            w.WindowState = WindowState.Minimized;
            Assert.Equal(before == WindowState.Maximized, w.Maximized);
            w.Unminimize();
            Assert.Equal(before, w.WindowState);
        });
    }

    [Fact]
    public void The_detection_window_says_why_in_Japanese()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            w.HasDetection = true;
            w.Update(Detection([Party("explorer.exe", 4242, false) with { Note = "not frozen: ExplorerCulpritOwnFlow" }]));
            var texts = Texts(w.Shell);
            Assert.Contains(NoteWording.ExplorerReason, texts);
            Assert.DoesNotContain(texts, t => t.Contains("frozen", StringComparison.OrdinalIgnoreCase) || t.Contains("理由は分かって"));
            Save(w, "det_09_explorer");
        });
    }

    [Fact]
    public void The_detection_window_says_how_many_opponents_were_left_out()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            var answer = new StatusResponse(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "t", T0,
                [Party("cmd.exe", 1, true)], "Multiple", StoppedTotals: new StoppedTotals(1000, 700, 690, 999));
            w.Update(DetectionViewModel.From(DetectionFactsReader.From(answer), TimeZoneInfo.Utc));
            var texts = Texts(w.Shell);
            Assert.Contains("相手は全部で 1,000 件（まだ済んでいない相手は 700 件）です。画面に入りきらないため、999 件を一覧から省いています。まだ済んでいない相手は、省いた物も「終了する」「フリーズを解除する」の対象です（サービスが再起動する前にフリーズの対象にした相手は、終了だけできます）", texts);
            Assert.DoesNotContain(DetectionWindow.HeadlineAllFrozen, texts);   // ten of the open ones are not frozen, though none of them is listed
            Save(w, "det_10_left_out");
        });
    }

    // ---- the tray ----

    [Theory]
    [InlineData(ServiceCondition.Watching, TrayIcon.Watching)]
    [InlineData(ServiceCondition.Partial, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Allowing, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Cleaning, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Alert, TrayIcon.Alert)]
    [InlineData(ServiceCondition.Confirming, TrayIcon.Alert)]
    [InlineData(ServiceCondition.Paused, TrayIcon.Stopped)]
    [InlineData(ServiceCondition.Disconnected, TrayIcon.Stopped)]
    public void The_tray_face_follows_the_state(ServiceCondition condition, TrayIcon face)
    {
        var answer = new StatusResponse(OverallState.S3Watching, condition, OverallStatusCalculator.TrayFor(condition), [Place(@"C:\x")], "t", T0);
        var look = TrayLook.From(new StatusReadResult(StatusReadKind.Ok, answer, ""));
        Assert.Equal(new TrayLook(face, TrayWording.TooltipFor(condition)), look);
    }

    [Fact]
    public void With_no_place_the_tooltip_says_so_but_not_over_an_alert_or_a_lost_service()
    {
        static TrayLook Of(ServiceCondition c) => TrayLook.From(new StatusReadResult(StatusReadKind.Ok,
            new StatusResponse(OverallState.S3Watching, c, OverallStatusCalculator.TrayFor(c), [], "t", T0), ""));
        Assert.Equal(TrayLook.NoPlaceTooltip, Of(ServiceCondition.Partial).Tooltip);
        Assert.Equal(TrayWording.TooltipFor(ServiceCondition.Alert), Of(ServiceCondition.Alert).Tooltip);
        Assert.Equal(new TrayLook(TrayIcon.Stopped, TrayWording.TooltipFor(ServiceCondition.Disconnected)), TrayLook.From(null));
    }

    [Fact]
    public void The_four_faces_load_and_are_the_icon_files_of_their_states()
    {
        var seen = new List<string>();
        foreach (var state in Enum.GetValues<TrayIcon>())
        {
            using var icon = TrayLook.Load(state, new System.Drawing.Size(32, 32));
            using var bitmap = icon.ToBitmap();
            using var expected = new System.Drawing.Icon(Art.TrayIconStream(state), 32, 32);
            using var other = expected.ToBitmap();
            string Pixels(System.Drawing.Bitmap b) => string.Join(",", Enumerable.Range(0, b.Width * b.Height).Select(i => b.GetPixel(i % b.Width, i / b.Width).ToArgb()));
            Assert.Equal(Pixels(other), Pixels(bitmap));
            seen.Add(Pixels(bitmap));
        }
        Assert.Equal(4, seen.Distinct().Count());
    }

    [Fact]
    public void A_second_tray_is_not_started_and_wakes_the_first()
    {
        var name = @"Local\CcCanary.Tray.test." + Guid.NewGuid().ToString("N");
        using var woken = new SemaphoreSlim(0);
        using (var first = SingleInstance.TryStart(name))
        {
            Assert.NotNull(first);
            first!.Listen(() => woken.Release());
            Assert.Null(SingleInstance.TryStart(name));
            Assert.True(woken.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(SingleInstance.TryStart(name));
            Assert.True(woken.Wait(TimeSpan.FromSeconds(10)));
        }
        using var after = SingleInstance.TryStart(name);
        Assert.NotNull(after);
    }

    [Fact]
    public void Another_pipe_is_another_tray()
    {
        Assert.Equal(@"Local\CcCanary.Tray", SingleInstance.NameFor(IpcProtocol.DefaultPipeName));
        Assert.Equal(@"Local\CcCanary.Tray.x_y", SingleInstance.NameFor(@"x\y"));
    }

    [Fact]
    public void The_menu_card_has_the_state_and_its_entries()
    {
        OnSta(() =>
        {
            var chosen = new List<string>();
            TrayMenuItem Item(Glyph g, string n) => new(g, n, () => chosen.Add(n));
            var card = new TrayMenuCard(ServiceCondition.Watching, "見張り中", "最後に確かめた時刻: 12:40",
            [
                Item(Glyph.Folder, TrayMenuEntries.MainWindow), Item(Glyph.Octagon, PageNav.Detection), Item(Glyph.Signal, StatusWindow.Tutorial),
                Item(Glyph.Gear, PageNav.Detail), Item(Glyph.Close, "アイコンを消す（見張りは続く）"),
            ]);
            var buttons = All<Button>(card).ToList();
            foreach (var b in buttons) Press(b);
            Assert.Equal(buttons.Select(Name), chosen);
            Assert.Contains(StatusWindow.Tutorial, chosen);

            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = card.DesiredSize;
            Offscreen.SavePng(card, size.Width, size.Height, Shot("tray_menu"), 1 / Metrics.Scale);
        });
    }

    // 1.5.1: once it is all settled nothing is offered to press, and what became of each is said.
    [Fact]
    public void A_detection_that_is_over_has_no_buttons_and_says_what_became_of_each()
    {
        OnSta(() =>
        {
            var w = new DetectionWindow();
            w.Update(DetectionViewModel.From(DetectionFactsReader.From(new StatusResponse(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching, [Place(@"Q:\Data")], "t", T0,
                Stopped:
                [
                    new("powershell.exe", 42232, T0, "主", false, null, StoppedParty.ResolvedTerminated),
                    new("codex-windows-sandbox-setup.exe", 50988, T0, "主", false, null, StoppedParty.ResolvedGone),
                ], Attribution: "Unique")), TimeZoneInfo.Utc));
            Assert.Null(w.Shell.Footer);
            Assert.Contains(Texts(w.Shell), t => t.EndsWith("終了しました", StringComparison.Ordinal));
            Assert.Contains(DetectionViewModel.DoneLine, Texts(w.Shell));
            Save(w, "detection_over");
        });
    }

    // Where a maximized window goes: the work area, told from its own screen's corner (B96: the taskbar covered the foot).
    [Fact]
    public void A_maximized_window_leaves_the_taskbar_alone()
    {
        Assert.Equal((0, 0, 1920, 1032), CanaryWindow.MaximizedPlace((0, 0), (0, 0, 1920, 1032)));
        Assert.Equal((0, 48, 2560, 1392), CanaryWindow.MaximizedPlace((-2560, 0), (-2560, 48, 0, 1440)));
    }

    // The tutorial only until it is finished; the password never (it is at the end of the settings screen).
    [Fact]
    public void The_menu_has_the_tutorial_only_while_the_first_steps_are_left_and_never_the_password()
    {
        string[] Names(bool detection, bool setupLeft) => [.. TrayMenuEntries.Make(detection, setupLeft, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }).Select(i => i.Name)];
        Assert.Equal(["メインウィンドウ", "履歴", "詳細設定", "アイコンを消す（見張りは続く）"], Names(false, false));
        Assert.Equal(["メインウィンドウ", "履歴", "チュートリアル", "詳細設定", "アイコンを消す（見張りは続く）"], Names(false, true));
        Assert.Equal(["メインウィンドウ", "検知アラート", "履歴", "詳細設定", "アイコンを消す（見張りは続く）"], Names(true, false));
    }

    [Theory]
    [InlineData(1800, 1040, 1400, 540, 400.0)]    // near the right edge: kept inside, the point stays at the click
    [InlineData(900, 1040, 700, 540, 200.0)]
    [InlineData(100, 1040, 0, 540, 100.0)]
    public void The_menu_card_stands_above_the_click_and_inside_the_screen(double x, double y, double left, double top, double tail)
    {
        var (at, point) = TrayMenuCard.Place(new Point(x, y), new Size(400, 500), new Rect(0, 0, 1800, 1040));
        Assert.Equal(new Point(left, top), at);
        Assert.Equal(tail, point);
    }

    [Fact]
    public void With_the_taskbar_at_the_top_the_menu_card_goes_below_without_a_point()
    {
        var (at, point) = TrayMenuCard.Place(new Point(900, 20), new Size(400, 500), new Rect(0, 40, 1800, 1000));
        Assert.Equal(new Point(700, 40), at);
        Assert.Null(point);
    }
}
