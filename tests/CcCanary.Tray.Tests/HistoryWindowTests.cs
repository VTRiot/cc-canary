using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using Button = System.Windows.Controls.Button;

namespace CcCanary.Tray.Tests;

// 1.4 B: the history screen, built and pressed without being shown. The two asks are the test's own: nothing here talks to a pipe
// (the one call of the real ReadHistoryAsync is for an old version, which returns before it connects).
public class HistoryWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    // An STA thread whose awaits come back to it, as in the tray.
    private static void OnSta(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body();
            }
            catch (Exception e) { failed = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) ExceptionDispatchInfo.Capture(failed).Throw();
    }

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Wait(Task t)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!t.IsCompleted && DateTime.UtcNow < until) { DoEvents(); Thread.Sleep(5); }
        Assert.True(t.IsCompleted, "the reading did not end");
        t.GetAwaiter().GetResult();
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
    private static List<string> Texts(HistoryWindow w) => All<TextBlock>((DependencyObject)w.Shell.Body!).Concat(All<TextBlock>((DependencyObject)w.Shell.Footer!)).Select(t => t.Text).ToList();
    private static Button Find(HistoryWindow w, string name) =>
        Assert.Single(All<Button>((DependencyObject)w.Shell.Body!).Concat(All<Button>((DependencyObject)w.Shell.Footer!)), b => Name(b) == name);
    private static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static StatusResponse Status(string version = "1.4.0", params PlaceStatus[] places) =>
        new(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching, places, version, Now);

    private static StatusReadResult Answers(string version = "1.4.0") => new(StatusReadKind.Ok, Status(version), "");

    private static HistoryItem Item(DateTimeOffset at, bool resumed = false, string path = "E:\\Work\\project", string kind = "AI", string? name = "claude.exe",
        bool ended = true, HistoryOutcomes? outcomes = null) =>
        new(at, resumed, at.AddMinutes(3), ended ? at.AddMinutes(8) : null, [path], 1, [new(kind, name)], 1, outcomes ?? new(2, 1, 0, 0, 0, 0, 0), false);

    private static HistoryResponse Answer(HistoryItem[] items, int notShown = 0, int unreadable = 0, DateTimeOffset? from = null, byte[]? minutes = null, bool noWatched = false) =>
        new(1, true, items, notShown, unreadable, from, noWatched ? null : minutes ?? [], Now);

    // the watched time: hours per day back from today (0 = today)
    private static (DateTimeOffset From, byte[] Minutes) Watched(Func<int, double> hoursBack)
    {
        var from = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero);
        var minutes = new byte[35 * 96];
        for (int d = 0; d < 35; d++)
            for (int q = 0; q < (int)(hoursBack(34 - d) * 4); q++) minutes[d * 96 + q] = 15;
        return (from, minutes);
    }

    private static HistoryWindow Window(Func<HistoryResponse> answer) => new(
        () => Task.FromResult(Answers()),
        _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, answer(), "")),
        TimeZoneInfo.Utc);

    private static HistoryWindow Read(HistoryResponse answer)
    {
        var w = Window(() => answer);
        Wait(w.ReadAsync());
        return w;
    }

    private static string Folder => Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots");

    private static void Save(HistoryWindow w, string name) => Offscreen.SaveShell(w.Shell, Path.Combine(Folder, name + ".png"));

    // the lower part of the page (the list)
    private static void SaveLower(HistoryWindow w, string name)
    {
        Save(w, name);
        w.Scroller.ScrollToEnd();
        Save(w, name + "_lower");
        w.Scroller.ScrollToTop();
    }

    // As small as the window gets on a small screen (800 x 600): the real pixels, not the design's.
    private static void SaveSmall(HistoryWindow w, string name)
    {
        double scale = Math.Min(800 / Metrics.DesignWidth, 600 / Metrics.DesignHeight);
        w.Shell.ContentScale = scale;
        Offscreen.SavePng(w.Shell, Metrics.DesignWidth * scale, Metrics.DesignHeight * scale, Path.Combine(Folder, name + "_small.png"));
    }

    // ---- condition 4: the reading is another job ----

    [Fact]
    public void While_the_answer_is_held_the_screen_thread_goes_on_and_no_second_reading_starts()
    {
        OnSta(() =>
        {
            using var held = new ManualResetEventSlim();
            int asked = 0;
            // the hold is a blocking one, the worst the seam can do
            var w = new HistoryWindow(
                () => { Interlocked.Increment(ref asked); held.Wait(TimeSpan.FromSeconds(5)); return Task.FromResult(Answers()); },
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")),
                TimeZoneInfo.Utc);
            var reading = w.ReadAsync();
            Assert.False(reading.IsCompleted);
            Assert.Contains("読み込んでいます", Texts(w));
            Assert.False(Find(w, "読み直す").IsEnabled);

            var status = new StatusWindow();
            var updates = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                status.Update(StatusViewModel.FromResult(Answers(), TimeZoneInfo.Utc));
                w.Update([]);
                updates++;
            };
            timer.Start();
            var until = DateTime.UtcNow.AddSeconds(3);
            while (updates < 3 && DateTime.UtcNow < until) { DoEvents(); Thread.Sleep(5); }
            timer.Stop();
            Assert.True(updates >= 3);
            Assert.False(reading.IsCompleted);
            Assert.Same(reading, w.ReadAsync());

            held.Set();
            Wait(reading);
            Assert.Equal(1, asked);
            Assert.DoesNotContain("読み込んでいます", Texts(w));
            Assert.Contains("終了 2・フリーズ解除 1（12:08 に終わり）", Texts(w));
        });
    }

    [Fact]
    public void Making_and_updating_the_screen_reads_nothing_and_reload_reads_again()
    {
        OnSta(() =>
        {
            int asked = 0;
            var w = Window(() => { asked++; return Answer([Item(Now.AddDays(-asked))]); });
            w.Update([]);
            w.Update(null);
            Assert.Equal(0, asked);
            Wait(w.ReadAsync());
            Assert.Contains("12:00 に読みました", Texts(w));
            Press(Find(w, "読み直す"));
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!Texts(w).Contains("12/24 12:00") && DateTime.UtcNow < until) { DoEvents(); Thread.Sleep(5); }
            Assert.Equal(2, asked);
            Assert.Contains("12/24 12:00", Texts(w));
            var button = Find(w, "読み直す");
            w.Update(null);   // the next poll keeps the same button
            Assert.Same(button, Find(w, "読み直す"));
        });
    }

    // ---- the order: the status answer first ----

    [Theory]
    [InlineData(StatusReadKind.NotConnected, "1.3.0", 0, "見張りのサービスに繋がりません")]
    [InlineData(StatusReadKind.Timeout, "1.4.0", 0, "いまは読めません")]
    [InlineData(StatusReadKind.BadReply, "1.4.0", 0, "いまは読めません")]
    [InlineData(StatusReadKind.Ok, "1.3.0", 1, "この版のサービスには履歴がありません")]
    [InlineData(StatusReadKind.Ok, "?", 1, "いまは読めません")]
    public void The_history_is_asked_only_after_a_status_answer_and_of_a_version_that_has_it(StatusReadKind kind, string version, int asks, string said)
    {
        OnSta(() =>
        {
            int asked = 0;
            var w = new HistoryWindow(
                () => Task.FromResult(new StatusReadResult(kind, kind == StatusReadKind.Ok ? Status(version) : null, "")),
                v => { asked++; return StatusPipeClient.ReadHistoryAsync("CcCanary.Test.NoSuch." + Guid.NewGuid().ToString("N"), v, TimeSpan.FromSeconds(1)); },
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            Assert.Equal(asks, asked);
            Assert.Contains(said, Texts(w));
            Assert.DoesNotContain("日ごと", Texts(w));
            Assert.True(Find(w, "読み直す").IsEnabled);
            if (said != "いまは読めません") Save(w, "history_" + (asks == 0 ? "not_connected" : "old_service"));
            else if (kind == StatusReadKind.Timeout) Save(w, "history_unreadable_nothing_before");
        });
    }

    [Fact]
    public void A_later_failure_keeps_what_was_read()
    {
        OnSta(() =>
        {
            bool fail = false;
            var w = new HistoryWindow(
                () => Task.FromResult(Answers()),
                _ => fail ? throw new IOException("cut") : Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")),
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            fail = true;
            Wait(w.ReadAsync());
            Assert.Contains("いまは読めません（12:00 に読んだ内容です）", Texts(w));
            Assert.Contains("12/25 12:00", Texts(w));
            Assert.Contains(HistoryWindow.FailedLine, All<TextBlock>((DependencyObject)w.Shell.Footer!).Select(t => t.Text));   // seen wherever the list is scrolled to
            fail = false;
            Wait(w.ReadAsync());
            Assert.DoesNotContain(HistoryWindow.FailedLine, Texts(w));
            fail = true;
            Wait(w.ReadAsync());
            Save(w, "history_unreadable_with_before");
        });
    }

    [Fact]
    public void The_places_of_the_status_asked_with_the_reading_are_the_ones_spoken_of()
    {
        OnSta(() =>
        {
            PlaceStatus[] places = [new("E:\\old", PlaceState.P7Unknown)];
            var w = new HistoryWindow(
                () => Task.FromResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", places), "")),
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([], unreadable: 1), "")),
                TimeZoneInfo.Utc);
            w.Update([]);
            Wait(w.ReadAsync());
            Assert.Contains(Texts(w), t => t.Contains("E:\\old"));
            places = [];
            Wait(w.ReadAsync());
            Assert.DoesNotContain(Texts(w), t => t.Contains("E:\\old"));
        });
    }

    [Theory]
    [InlineData(true)]    // the update brings a gap that the reading did not know
    [InlineData(false)]   // the update takes away a gap that the reading had
    public void An_update_that_came_while_reading_is_not_put_back(bool gapInUpdate)
    {
        OnSta(() =>
        {
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var asked = new TaskCompletionSource();
            var answer = new TaskCompletionSource<HistoryReadResult>();
            var w = new HistoryWindow(
                () => Task.FromResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gapInUpdate ? [] : gap), "")),
                _ => { asked.SetResult(); return answer.Task; },
                TimeZoneInfo.Utc);
            var reading = w.ReadAsync();
            Wait(asked.Task);
            w.Update(gapInUpdate ? gap : []);
            answer.SetResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([], unreadable: 1), ""));
            Wait(reading);
            Assert.Equal(gapInUpdate, Texts(w).Any(t => t.Contains("E:\\gap")));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_status_of_the_reading_that_came_after_an_update_is_the_one_spoken_of(bool gapInUpdate)
    {
        OnSta(() =>
        {
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var status = new TaskCompletionSource<StatusReadResult>();
            var w = new HistoryWindow(
                () => status.Task,
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([], unreadable: 1), "")),
                TimeZoneInfo.Utc);
            var reading = w.ReadAsync();
            w.Update(gapInUpdate ? gap : []);
            status.SetResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gapInUpdate ? [] : gap), ""));
            Wait(reading);
            Assert.Equal(!gapInUpdate, Texts(w).Any(t => t.Contains("E:\\gap")));
        });
    }

    [Fact]
    public void The_places_are_kept_when_asking_the_history_throws()
    {
        OnSta(() =>
        {
            bool fail = false;
            PlaceStatus[] places = [];
            var w = new HistoryWindow(
                () => Task.FromResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", places), "")),
                _ => fail ? throw new InvalidOperationException("test") : Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([], unreadable: 1), "")),
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            (fail, places) = (true, [new("E:\\gap", PlaceState.P7Unknown)]);
            Wait(w.ReadAsync());
            Assert.Contains(HistoryWindow.FailedLine, Texts(w));
            Assert.Contains(Texts(w), t => t.Contains("E:\\gap"));
        });
    }

    // ---- condition 6: the two ways in, and back ----

    private sealed class FakeScreen : IPageScreen
    {
        public readonly Dictionary<Window, WindowPlace> Open = [];
        public bool IsOpen(Window w) => Open.ContainsKey(w);
        public bool IsSeen(Window w) => Open.ContainsKey(w);
        public WindowPlace? Read(Window w) => Open.GetValueOrDefault(w);
        public void Show(Window w, WindowPlace? at) => Open[w] = at ?? new(0, 0, 1000, 700, false);
    }

    [Fact]
    public void The_left_column_and_the_tray_menu_open_the_history_and_the_column_leads_back()
    {
        OnSta(() =>
        {
            var screen = new FakeScreen();
            var pages = new Pages(p => p == NavPage.History ? Window(() => Answer([])) : new StatusWindow(), screen);
            var home = pages.Go(NavPage.Home);
            home.PageRequested = p => pages.Go(p);
            Press(Assert.Single(home.Shell.NavigationButtons, b => Name(b) == "履歴"));
            var history = Assert.IsType<HistoryWindow>(pages.Current);
            Assert.Same(history, pages.Window!.View);
            Assert.Equal([pages.Window], screen.Open.Keys);
            history.PageRequested = p => pages.Go(p);
            Assert.Equal(["見張りの状態", "守る場所を足す", "詳細設定", "履歴"], history.Shell.NavigationButtons.Select(Name));
            Press(Assert.Single(history.Shell.NavigationButtons, b => Name(b) == "見張りの状態"));
            Assert.Same(home, pages.Current);

            var pressed = new List<string>();
            Action Say(string s) => () => pressed.Add(s);
            var entries = TrayMenuEntries.Make(false, false, Say("open"), Say("detection"), Say("history"), Say("guide"), Say("detail"), Say("quit"));
            var card = new TrayMenuCard(ServiceCondition.Watching, "見張り中", "最後に確かめた時刻: 12:40", entries);
            Press(Assert.Single(All<Button>(card), b => Name(b) == "履歴"));
            Assert.Equal(["history"], pressed);
            card.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Offscreen.SavePng(card, card.DesiredSize.Width, card.DesiredSize.Height, Path.Combine(Folder, "history_tray_menu.png"), 1 / Metrics.Scale);
        });
    }

    // ---- paging ----

    [Fact]
    public void Fifty_rows_to_a_page_and_the_days_move_back_and_forth()
    {
        OnSta(() =>
        {
            var w = Read(Answer([.. Enumerable.Range(0, 60).Select(i => Item(Now.AddHours(-i - 1)))], notShown: 7));
            Assert.Equal(50, Texts(w).Count(t => t == "AI エージェント（claude.exe）"));
            Assert.False(Find(w, "新しい 50 件").IsEnabled);
            Press(Find(w, "古い 50 件"));
            Assert.Equal(10, Texts(w).Count(t => t == "AI エージェント（claude.exe）"));
            Assert.False(Find(w, "古い 50 件").IsEnabled);
            Assert.Contains("ほかに 7 件あります（ここには出していません）", Texts(w));

            Assert.False(Find(w, "新しい 14 日").IsEnabled);
            Press(Find(w, "前の 14 日"));
            Assert.Contains("11/29 から 12/12", Texts(w));
            Press(Find(w, "前の 14 日"));
            Assert.Contains("11/22 から 12/05", Texts(w));
            Assert.False(Find(w, "前の 14 日").IsEnabled);
            Press(Find(w, "新しい 14 日"));
            Assert.Contains("11/29 から 12/12", Texts(w));
        });
    }

    // ---- the pictures ----

    private static readonly HistoryOutcomes Mixed = new(1, 0, 0, 0, 1, 0, 0);

    [Fact]
    public void Pictures_of_several_days_and_of_every_kind_of_day_box()
    {
        OnSta(() =>
        {
            var (from, minutes) = Watched(back => back switch { 0 => 9, 1 => 24, 2 => 0.5, 3 => 0, 4 => 17, _ => back % 3 == 0 ? 6 : 22 });
            // with an explicit zero offset: the screen under test is in UTC, whatever the machine's zone
            DateTimeOffset At(int back, int hour) => new DateTimeOffset(Now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-back).AddHours(hour);
            var w = Read(Answer(
            [
                Item(At(0, 9)), Item(At(1, 14)), Item(At(1, 15), kind: "Script", name: "python.exe"), Item(At(3, 2), resumed: true, ended: false, outcomes: Mixed),
                Item(At(4, 11)), Item(At(4, 12), resumed: true), Item(At(8, 20), kind: "Unknown", name: null, path: "D:\\Data"),
            ], from: from, minutes: minutes));
            w.Update([new("E:\\old", PlaceState.P4CannotPlace)]);
            SaveLower(w, "history_days");
            SaveSmall(w, "history_days");
            using (Words.Use(UiLanguage.English))   // the same days in English (also the picture of README.en)
            {
                var english = Read(Answer(
                [
                    Item(At(0, 9)), Item(At(1, 14)), Item(At(1, 15), kind: "Script", name: "python.exe"), Item(At(3, 2), resumed: true, ended: false, outcomes: Mixed),
                    Item(At(4, 11)), Item(At(4, 12), resumed: true), Item(At(8, 20), kind: "Unknown", name: null, path: "D:\\Data"),
                ], from: from, minutes: minutes));
                SaveLower(english, "en_history_days");
            }

            var all = Read(Answer(
                [Item(At(0, 9)), Item(At(1, 14)), Item(At(1, 15), resumed: true), Item(At(3, 2), resumed: true), Item(At(4, 11)), Item(At(4, 12)), Item(At(8, 20))],
                notShown: 12, unreadable: 3, from: from, minutes: minutes));
            // every kind of day box is in this picture (asked of the view model, so that none can drop out unseen)
            var boxes = HistoryViewModel.From(new HistoryScreenState(HistoryOutcomeKind.Ok, Answer(
                [Item(At(0, 9)), Item(At(1, 14)), Item(At(1, 15), resumed: true), Item(At(3, 2), resumed: true), Item(At(4, 11)), Item(At(4, 12)), Item(At(8, 20))],
                notShown: 12, unreadable: 3, from: from, minutes: minutes)), null, TimeZoneInfo.Utc).Days;
            Assert.Contains(boxes, d => d.Main == "続き" && d.Count == 0);
            Assert.Contains(boxes, d => d.Count > 0 && d.Extra.Contains("＋続き"));
            Assert.Contains(boxes, d => d.Extra.Contains("ほかにもあります"));
            Assert.Contains(boxes, d => d.Main == "記録なし");
            Assert.Contains(boxes, d => d.Main == "出していません");
            foreach (var said in new[] { "24時間", "17時間", "1時間未満", "見張りの記録なし" }) Assert.Contains(boxes, d => d.Watched == said);
            SaveLower(all, "history_all_day_kinds_not_shown");
            SaveSmall(all, "history_all_day_kinds_not_shown");
        });
    }

    [Fact]
    public void Pictures_of_no_record_all_unknown_no_watched_time_and_reading()
    {
        OnSta(() =>
        {
            var (from, minutes) = Watched(back => back % 4 == 0 ? 9 : 24);
            var none = Read(Answer([], from: from, minutes: minutes));
            Assert.Contains("検知の記録はありません", Texts(none));
            SaveLower(none, "history_no_record");

            var unknown = Read(Answer([.. Enumerable.Range(1, 3).Select(i => Item(Now.AddDays(-i), kind: "Unknown", name: null, ended: false, outcomes: new(0, 0, 0, 0, 0, 0, 0)))], noWatched: true));
            Assert.Contains("見張りの時間は読めませんでした", Texts(unknown));
            SaveLower(unknown, "history_all_unknown_watched_unreadable");

            var reading = new HistoryWindow(() => new TaskCompletionSource<StatusReadResult>().Task, _ => throw new InvalidOperationException(), TimeZoneInfo.Utc);
            _ = reading.ReadAsync();
            Save(reading, "history_reading");
        });
    }

    [Fact]
    public void Pictures_of_a_very_long_path_and_of_names_with_a_newline_and_a_turning_mark()
    {
        OnSta(() =>
        {
            string path = "E:\\" + string.Concat(Enumerable.Repeat("とても長いフォルダの名前", 9)) + "\\end";
            string name = "evil" + (char)0x202E + "txt" + (char)10 + "2.exe";
            var w = Read(Answer(
            [
                Item(Now.AddDays(-1), path: path, name: name),
                Item(Now.AddDays(-2), path: "E:\\a" + (char)10 + "b" + (char)0x202E + "c\\" + new string('x', 90), kind: "Script", name: new string('n', 59)),
            ]));
            Assert.Contains("AI エージェント（evil▯txt▯2.exe）", Texts(w));
            // (the narrow day columns break their own words over two lines; nothing from a record may)
            Assert.DoesNotContain(Texts(w), t => t.Contains((char)0x202E) || (t.Contains((char)10) && (t.Contains("evil") || t.Contains("E:") || t.Contains("nnn"))));
            var tips = All<TextBlock>((DependencyObject)w.Shell.Body!).Select(t => t.ToolTip).OfType<string>().ToList();
            Assert.Equal(2, tips.Count);
            Assert.DoesNotContain(tips, t => t.Contains((char)0x202E) || t.Contains((char)10));
            SaveLower(w, "history_long_and_strange_names");
            SaveSmall(w, "history_long_and_strange_names");
        });
    }

    // ---- 1.4 C: nothing that reads as "nothing happened" when it did ----

    [Fact]
    public void C1_C2_pictures_of_an_unwritten_record_and_of_a_detection_that_goes_on()
    {
        OnSta(() =>
        {
            var (from, minutes) = Watched(_ => 24);
            var unwritten = Read(Answer([], from: from, minutes: minutes) with { Unwritten = 1 });
            Assert.Contains("記録に書けていない検知が 1 件あります。ディスクの空きを確かめてください", Texts(unwritten));
            Assert.DoesNotContain(HistoryViewModel.NoRecords, Texts(unwritten));
            // the days still say "記録なし"; the notice is there with them, above them
            var said = Texts(unwritten);
            Assert.Contains("記録なし", said);
            Assert.True(said.IndexOf("記録に書けていない検知が 1 件あります。ディスクの空きを確かめてください") < said.IndexOf("記録なし"));
            Assert.Contains(HistoryViewModel.Explanation, Texts(unwritten));
            SaveLower(unwritten, "history_C1_unwritten");

            var goes = Read(Answer([Item(Now.AddDays(-5), ended: false, outcomes: Mixed) with { LastRungAt = Now.AddDays(-2) }], from: from, minutes: minutes));
            Assert.Equal(5, Texts(goes).Count(t => t == "前の検知\nの続き"));
            Assert.Contains("最後に鳴った時刻 12/24 12:00", All<TextBlock>((DependencyObject)goes.Shell.Body!).Select(t => t.Text));
            Save(goes, "history_C2_goes_on");
        });
    }

    [Fact]
    public void C4_a_status_answer_that_does_not_come_keeps_the_notice_and_says_it()
    {
        OnSta(() =>
        {
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var w = new HistoryWindow(
                () => Task.FromResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gap), "")),
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")),
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            var reload = Find(w, "読み直す");
            w.Update(null);
            Assert.Contains(HistoryViewModel.Unreachable, Texts(w));
            Assert.Contains(Texts(w), t => t.Contains("E:\\gap") && t.EndsWith(HistoryViewModel.BeforeUnreachable));
            Assert.Same(reload, Find(w, "読み直す"));
            Save(w, "history_C4_not_reached");
            w.Update([new("E:\\next", PlaceState.P4CannotPlace)]);
            Assert.DoesNotContain(HistoryViewModel.Unreachable, Texts(w));
            Assert.Contains(Texts(w), t => t.Contains("E:\\next"));
            Assert.DoesNotContain(Texts(w), t => t.Contains("E:\\gap"));
        });
    }

    [Fact]
    public void C4_a_reading_that_does_not_reach_the_service_keeps_the_notice_and_the_next_answer_replaces_it()
    {
        OnSta(() =>
        {
            bool down = false;
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var w = new HistoryWindow(
                () => Task.FromResult(down ? new StatusReadResult(StatusReadKind.NotConnected, null, "down") : new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gap), "")),
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")),
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            down = true;
            Wait(w.ReadAsync());
            Assert.Contains(Texts(w), t => t.Contains("E:\\gap") && t.EndsWith(HistoryViewModel.BeforeUnreachable));
            Assert.Contains(Texts(w), t => t.StartsWith(HistoryViewModel.NotConnectedLine));
            down = false;
            Wait(w.ReadAsync());
            Assert.Contains(Texts(w), t => t.Contains("E:\\gap"));
            Assert.DoesNotContain(Texts(w), t => t.Contains(HistoryViewModel.BeforeUnreachable) || t.StartsWith(HistoryViewModel.NotConnectedLine));
        });
    }

    // The status comes back by itself (every 3 seconds) after a reading that did not reach the service: the reading is made again once, so the screen does not go on saying it cannot be reached.
    [Fact]
    public void C4_when_the_service_answers_again_the_history_is_read_once_by_itself()
    {
        OnSta(() =>
        {
            bool down = false;
            int asked = 0;
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var w = new HistoryWindow(
                () => Task.FromResult(down ? new StatusReadResult(StatusReadKind.NotConnected, null, "down") : new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gap), "")),
                _ => { Interlocked.Increment(ref asked); return Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")); },
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            down = true;
            Wait(w.ReadAsync());
            Assert.Contains(Texts(w), t => t.StartsWith(HistoryViewModel.NotConnectedLine));
            Assert.Equal(1, asked);

            down = false;
            w.Update(gap);
            bool Done() => !Texts(w).Any(t => t.StartsWith(HistoryViewModel.NotConnectedLine) || t.StartsWith(HistoryViewModel.ReadingLine));
            for (int i = 0; i < 200 && !(Volatile.Read(ref asked) == 2 && Done()); i++) Wait(Task.Delay(20));

            Assert.True(Done());

            Assert.DoesNotContain(Texts(w), t => t.StartsWith(HistoryViewModel.NotConnectedLine));
            Assert.Equal(2, asked);
            w.Update(gap); w.Update(gap);
            Wait(Task.Delay(200));
            Assert.Equal(2, asked);   // only once, not at every answer
        });
    }

    [Fact]
    public void C4_a_reading_whose_status_cannot_be_asked_keeps_the_places_heard_before()
    {
        OnSta(() =>
        {
            bool fail = false;
            PlaceStatus[] gap = [new("E:\\gap", PlaceState.P7Unknown)];
            var w = new HistoryWindow(
                () => fail ? throw new IOException("cut") : Task.FromResult(new StatusReadResult(StatusReadKind.Ok, Status("1.4.0", gap), "")),
                _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.Ok, Answer([Item(Now.AddDays(-1))]), "")),
                TimeZoneInfo.Utc);
            Wait(w.ReadAsync());
            fail = true;
            Wait(w.ReadAsync());
            Assert.Contains(HistoryViewModel.Unreachable, Texts(w));
            Assert.Contains(Texts(w), t => t.Contains("E:\\gap"));
        });
    }

}
