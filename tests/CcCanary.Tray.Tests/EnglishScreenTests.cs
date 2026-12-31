using CcCanary.Core.Decoys;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using static CcCanary.Tray.Tests.EnglishScreens;

namespace CcCanary.Tray.Tests;

// 1.6.0: every screen of the tray made in English. Nothing is shown, nothing is started, no pipe and no file of the product is touched.
public class EnglishScreenTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 12, 40, 0, TimeSpan.Zero);

    private static PlaceStatus Place(string path, PlaceState state = PlaceState.P2Watching, int usable = 256) => new(path, state, usable, 256, T0);

    private static StatusViewModel Status(ServiceCondition condition, PlaceStatus[] places, bool passwordSet = true, ElevationReading? elevation = null) =>
        StatusViewModel.FromResult(new StatusReadResult(StatusReadKind.Ok,
            new StatusResponse(OverallState.S3Watching, condition, OverallStatusCalculator.TrayFor(condition), places, "1.6.0", T0, PasswordSet: passwordSet), ""), TimeZoneInfo.Utc, elevation);

    private static StoppedParty Party(string name, int pid, string role, bool frozen, string? note = null, string? resolution = null) =>
        new(name, pid, T0, role, frozen, Note: note, Resolution: resolution);

    private static DetectionViewModel Detection(StoppedParty[] parties, string attribution = "Unique", bool openedOnly = false) => DetectionViewModel.From(
        new DetectionFacts(parties.Length, parties.Count(p => p.Frozen), T0, default, T0, null, null, [], parties, attribution, null, openedOnly), TimeZoneInfo.Utc);

    [Fact]
    public void The_home_screen_is_all_English_in_every_state() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var all = new List<string>();
        var w = new StatusWindow();
        void See(StatusViewModel vm, string name) { w.Update(vm); all.AddRange(Draw(w, name)); }

        See(Status(ServiceCondition.Watching, [Place(@"C:\Projects"), Place(@"C:\")]), "status_watching");
        Assert.Contains("Watched: 2", all);
        Assert.Contains("Add folder", all);
        Assert.Contains("Remove", all);
        Assert.Contains("Open folder", all);
        Assert.Equal(["Minimize", "Maximize", "Close"], w.Shell.CaptionButtons.Select(System.Windows.Automation.AutomationProperties.GetName));
        See(Status(ServiceCondition.Partial, [Place(@"D:\Data", PlaceState.P3PartialGap, 3), Place(@"E:\Backup", PlaceState.P4CannotPlace, 0)]), "status_partial");
        Assert.Contains("Folders with gaps and why", all);
        See(Status(ServiceCondition.Watching, [], passwordSet: false), "status_first");
        Assert.Contains("Open tutorial", all);
        See(Status(ServiceCondition.Confirming, [Place(@"D:\Data")]), "status_confirming");
        See(Status(ServiceCondition.Alert, [Place(@"D:\Data", PlaceState.P6RangCleaning)]), "status_alert");
        Assert.Contains("Open detection alert", all);
        var notPrompting = Enum.GetValues<ElevationVerdict>().First(v => v != ElevationVerdict.Prompts);
        See(Status(ServiceCondition.Watching, [Place(@"D:\Data")], elevation: new ElevationReading(notPrompting, T0)), "status_uac");
        Assert.Contains("Got it", all);
        See(StatusViewModel.FromResult(new StatusReadResult(StatusReadKind.NotConnected, null, ""), TimeZoneInfo.Utc), "status_disconnected");
        Assert.Contains("View service status", all);
        AssertNoJapanese(all);
    });

    [Fact]
    public void The_add_folder_screen_is_all_English() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var all = new List<string>();
        var w = new AddPlaceWindow(@"C:\")
        {
            Launch = _ => null,
            Look = path => path == @"C:\Empty" ? new FolderLook([], 0) : path == @"C:\Closed" ? new FolderLook(null, null) : new FolderLook(["Assets", "Build"], 2),
        };
        w.Update([]);
        all.AddRange(Draw(w, "add_empty"));
        Assert.Contains("Choose folder", all);
        Assert.Contains("Place decoys", all);
        foreach (var (folder, picture) in new[] { (@"C:\Empty", "empty_folder"), (@"C:\Closed", "unreadable"), (@"C:\", "drive_root"), (@"C:\Work", "folder") })
        {
            w.Choose(folder);
            all.AddRange(Draw(w, "add_chosen_" + picture));
        }
        Buttons.Press(w, AddPlaceWindow.PlaceButton);
        all.AddRange(Draw(w, "add_launched"));
        w.Update([Place(@"C:\Work", PlaceState.P1Inspecting)]);
        all.AddRange(Draw(w, "add_checking"));
        foreach (var (state, headline) in new[] { (PlaceState.P2Watching, "Started watching"), (PlaceState.P3PartialGap, "Started watching (with gaps)"), (PlaceState.P4CannotPlace, "Decoys are not placed") })
        {
            w.Reset();
            w.Update([]);
            w.Choose(@"C:\Work");
            Buttons.Press(w, AddPlaceWindow.PlaceButton);
            w.Update([Place(@"C:\Work", state)]);
            Assert.True(w.ShowsResult);
            Assert.Contains(headline, Said(w.Shell.Header!));   // the whole text: each state has its own headline
            all.AddRange(Draw(w, "add_result_" + state));
        }
        AssertNoJapanese(all);
    });

    [Fact]
    public void The_advanced_settings_screen_is_all_English() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var w = new DetailSettingsWindow();
        w.Update(AttributionSettingsViewModel.From(null), false, ElevationWording.Headline(ElevationVerdict.Prompts));
        var all = Draw(w, "detail_unreachable");
        w.ShowMessage(AttributionSettingsWording.Launched, false);
        all.AddRange(Draw(w, "detail_message"));
        Assert.Contains("Advanced settings", all);
        AssertNoJapanese(all);
    });

    [Fact]
    public void The_history_screen_is_all_English() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var at = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var items = Enumerable.Range(0, 60).Select(i => new HistoryItem(at.AddHours(-i), i % 2 == 0, at, i % 3 == 0 ? null : at.AddMinutes(8), [@"E:\Work\project"], 1,
            [new("AI", "claude.exe")], 1, new(1, 1, 1, 1, 1, 1, 1), false)).ToArray();
        var answer = new HistoryResponse(1, true, items, 2, 3, at.AddDays(-30), new byte[35 * 96], T0);
        var now = new StatusResponse(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching, [Place(@"E:\Work\project", PlaceState.P3PartialGap)], "1.6.0", T0);
        var w = new HistoryWindow(
            () => Task.FromResult(new StatusReadResult(StatusReadKind.Ok, now, "")),
            _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, answer, "")),
            TimeZoneInfo.Utc);
        var all = Draw(w, "history_before");
        Wait(w.ReadAsync());
        all.AddRange(Draw(w, "history"));
        w.Scroller.ScrollToEnd();
        all.AddRange(Draw(w, "history_lower"));
        w.Update(null);
        all.AddRange(Draw(w, "history_unreachable"));
        Assert.Contains("Reload", all);
        Assert.Contains("Past detections", all);
        // back and forward in time, in full and in the order they stand
        string[] turns = ["Older 14 days", "Newer 14 days", "Newer 50", "Older 50"];
        Assert.Equal(turns, ButtonsOf((System.Windows.DependencyObject)w.Scroller.Content).Select(System.Windows.Automation.AutomationProperties.GetName).Where(turns.Contains));
        AssertNoJapanese(all);
    });

    [Fact]
    public void The_detection_screen_is_all_English_in_every_scene() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var all = new List<string>();
        var w = new DetectionWindow { Launch = _ => null };
        void See(DetectionViewModel vm, string name) { w.Update(vm); all.AddRange(Draw(w, name)); }

        See(DetectionViewModel.From(null, TimeZoneInfo.Utc), "det_investigating");
        See(Detection([Party("claude.exe", 1, "元のエージェント", true), Party("cmd.exe", 2, "子孫", true), Party("powershell.exe", 3, "主", true)]), "det_all_frozen");
        Assert.Contains("Processes frozen: 3", all);
        See(Detection([Party("a.exe", 1, "候補", false, "片付けの操作の間に新しい検知が加わった"), Party("b.exe", 2, "登録のエージェント", true, resolution: StoppedParty.ResolvedGone)], "Multiple"), "det_not_all");
        See(DetectionViewModel.From(new DetectionFacts(1, 0, T0, default, T0, 5, "a script", [.. Enum.GetValues<UnstoppableReason>().Select(r => new UnstoppableSubject("p.exe", r))]), TimeZoneInfo.Utc), "det_unstoppable");
        See(DetectionViewModel.From(new DetectionFacts(0, 0, T0, default, T0, null, null, [], Over: true), TimeZoneInfo.Utc) with { StaleLine = DetectionMemory.WaitingWords }, "det_over");
        AssertNoJapanese(all);
    });

    // The headline of an unknown culprit comes from what was seen (opened only, or deleted), not from the words.
    [Theory]
    [InlineData(UiLanguage.English, false, "The process that deleted the decoy has not been identified")]
    [InlineData(UiLanguage.English, true, "The process that opened the decoy has not been identified")]
    [InlineData(UiLanguage.Japanese, false, "削除の主は特定できておりません")]
    [InlineData(UiLanguage.Japanese, true, "カナリアを開いた相手は特定できておりません")]
    public void The_headline_of_an_unknown_culprit_tells_opened_from_deleted(UiLanguage language, bool openedOnly, string headline) => OnSta(() =>
    {
        using var _ = Words.Use(language);
        var w = new DetectionWindow();
        var vm = Detection([Party("x.exe", 1, "候補", true)], "Unknown", openedOnly);
        w.Update(vm);
        Assert.Contains(headline, Said(w.Shell));
        // the headline is not said a second time: the card below carries on with the next sentence
        var rest = vm.AttributionLine![(headline + (language == UiLanguage.English ? ". " : "。")).Length..];
        Assert.Contains(rest, Said(w.Shell));
        Assert.DoesNotContain(vm.AttributionLine!, Said(w.Shell));
    });

    // With nothing to count and no guess, those two lines are left out in both languages.
    [Theory]
    [InlineData(UiLanguage.English)]
    [InlineData(UiLanguage.Japanese)]
    public void An_unknown_count_and_a_guess_not_made_yet_are_not_listed(UiLanguage language) => OnSta(() =>
    {
        using var _ = Words.Use(language);
        var w = new DetectionWindow();
        var vm = Detection([Party("x.exe", 1, "主", true)]);
        w.Update(vm);
        var said = Said(w.Shell);
        Assert.NotNull(vm.CountLine);
        Assert.DoesNotContain(vm.CountLine!, said);
        Assert.DoesNotContain(DetectionViewModel.ClassifyingLine, said);
    });

    [Fact]
    public void The_card_the_menu_and_the_tray_texts_are_all_English() => OnSta(() =>
    {
        using var _ = Words.Use(UiLanguage.English);
        var all = new List<string>();
        foreach (var edge in Enum.GetValues<CardEdge>())
        {
            var view = new DetectionCardView(() => { }, () => { });
            view.Update(new DetectionCardContent(edge, DetectionViewModel.UnknownCulprit, null, DetectionMemory.WaitingWords));
            all.AddRange(Draw(view, DetectionCardView.CardWidth, "card_" + edge));
        }
        Assert.Contains("Open", all);
        Assert.Contains("Close", all);

        var entries = TrayMenuEntries.Make(true, true, () => { }, () => { }, () => { }, () => { }, () => { }, () => { });
        foreach (var condition in Enum.GetValues<ServiceCondition>())
        {
            var vm = Status(condition, [Place(@"D:\Data")]);
            all.AddRange(Draw(new TrayMenuCard(condition, vm.Headline, vm.LastCheckedLine, entries), TrayMenuCard.DesignWidth, "menu_" + condition));
            foreach (var places in new PlaceStatus[][] { [], [Place(@"D:\Data")] })
            {
                var tip = TrayLook.From(new StatusReadResult(StatusReadKind.Ok,
                    new StatusResponse(OverallState.S3Watching, condition, OverallStatusCalculator.TrayFor(condition), places, "1.6.0", T0), "")).Tooltip;
                Assert.True(tip.Length <= 127, tip);   // the most NotifyIcon.Text takes
                all.Add(tip);
            }
        }
        all.Add(TrayLook.From(null).Tooltip);
        Assert.Contains("Main window", all);
        AssertNoJapanese(all);
    });

    // A screen that stays open draws its words again after the language changed.
    [Fact]
    public void The_screens_that_are_updated_follow_a_change_of_language() => OnSta(() =>
    {
        var w = new StatusWindow();
        using (Words.Use(UiLanguage.Japanese)) w.Update(Status(ServiceCondition.Watching, [Place(@"D:\Data")]));
        using var _ = Words.Use(UiLanguage.English);
        w.Update(Status(ServiceCondition.Watching, [Place(@"D:\Data")]));
        w.HasDetection = true;   // the left column is drawn again
        AssertNoJapanese(new[] { w.Shell.Header!, w.Shell.Body!, w.Shell.Footer! }.SelectMany(Said));
        AssertNoJapanese(w.Shell.NavigationButtons.SelectMany(Said));
    });

    private static IEnumerable<System.Windows.Controls.Button> ButtonsOf(System.Windows.DependencyObject part) => part is System.Windows.Controls.Button b ? [b]
        : System.Windows.LogicalTreeHelper.GetChildren(part).OfType<System.Windows.DependencyObject>().SelectMany(ButtonsOf);

    private static class Buttons
    {
        public static void Press(PageView page, string name)
        {
            var button = Find(page.Shell.Body!).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == name);
            button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }

        private static IEnumerable<System.Windows.Controls.Button> Find(System.Windows.DependencyObject part) => part is System.Windows.Controls.Button b ? [b]
            : System.Windows.LogicalTreeHelper.GetChildren(part).OfType<System.Windows.DependencyObject>().SelectMany(Find);
    }
}
