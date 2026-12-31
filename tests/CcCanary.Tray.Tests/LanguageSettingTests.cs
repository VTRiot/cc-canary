using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using Button = System.Windows.Controls.Button;
using static CcCanary.Tray.Tests.EnglishScreens;

namespace CcCanary.Tray.Tests;

// 1.6.0: "言語" on the settings screen. The tray is the real one with a screen that shows nothing, a language.txt of the test's own,
// and a language setter that changes this test's flow only (never Words.Set: the Japanese tests run in the same process).
public class LanguageSettingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 14, 12, 0, TimeSpan.Zero);
    private static readonly CultureInfo Japan = CultureInfo.GetCultureInfo("ja-JP");
    private static readonly CultureInfo America = CultureInfo.GetCultureInfo("en-US");

    private sealed class NoScreen : IPageScreen
    {
        private readonly HashSet<Window> _open = [];
        public PageHost? Host { get; private set; }
        public bool IsOpen(Window w) => _open.Contains(w);
        public bool IsSeen(Window w) => _open.Contains(w);
        public WindowPlace? Read(Window w) => null;
        public void Show(Window w, WindowPlace? at) { _open.Add(w); Host = (PageHost)w; }
    }

    private sealed class Card : IDetectionCard
    {
        public DetectionCardContent? Content { get; private set; }
        public bool Up { get; private set; }
        public void Update(DetectionCardContent content) => Content = content;
        public void Show() => Up = true;
        public void Close() => Up = false;
    }

    private sealed class Bench : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("ccc-tray-test-").FullName;
        private readonly List<IDisposable> _scopes = [];
        public NoScreen Screen { get; } = new();
        public List<Card> Cards { get; } = [];
        public string LanguageFile { get; }
        public TrayController Tray { get; }

        public Bench(CultureInfo windows, string? kept = null, bool unwritable = false)
        {
            LanguageFile = Path.Combine(_folder, "language.txt");
            if (kept is not null) File.WriteAllText(LanguageFile, kept);
            if (unwritable) Directory.CreateDirectory(LanguageFile);   // a folder of that name: it can be neither written nor deleted as a file
            _scopes.Add(Words.Use(LanguageChoice.Decide(null, LanguageChoice.ReadFile(LanguageFile), windows)));
            Tray = new TrayController(null!, "CcCanary.Tests.never-opened", Screen, (_, _) => { Cards.Add(new Card()); return Cards[^1]; },
                languageFile: LanguageFile, setLanguage: l => _scopes.Add(Words.Use(l)), windowsUi: windows);
        }

        public PageView View => Screen.Host!.View!;
        public PageView Go(NavPage page)
        {
            if (Screen.Host is null) Tray.ShowDetail();
            View.PageRequested!(page);
            return View;
        }
        public void Choose(string name) => Press(Go(NavPage.Detail), name);
        /// <summary>The names of the language buttons that carry the mark (the content is then more than the name).</summary>
        public string[] Marked => Buttons((DependencyObject)Go(NavPage.Detail).Shell.Body!)
            .Where(b => Name(b) is DetailSettingsWindow.JapaneseButton or DetailSettingsWindow.EnglishButton || Name(b) == DetailSettingsWindow.MatchWindowsButton)
            .Where(b => b.Content is not string).Select(Name).ToArray();

        public void Dispose()
        {
            Tray.Dispose();
            for (int i = _scopes.Count - 1; i >= 0; i--) _scopes[i].Dispose();
            Directory.Delete(_folder, true);
        }
    }

    private static IEnumerable<Button> Buttons(DependencyObject part) => part is Button b ? [b]
        : LogicalTreeHelper.GetChildren(part).OfType<DependencyObject>().SelectMany(Buttons);
    private static string Name(Button b) => System.Windows.Automation.AutomationProperties.GetName(b);
    private static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static void Press(PageView page, string name) => Press(Buttons((DependencyObject)page.Shell.Body!).Single(b => Name(b) == name));

    private static StoppedParty Party(string name, int pid, string role) => new(name, pid, T0, role, true);

    private static StatusReadResult Answer(ServiceCondition condition, params StoppedParty[] rows) => new(StatusReadKind.Ok,
        new StatusResponse(OverallState.S5Alert, condition, OverallStatusCalculator.TrayFor(condition),
            [new PlaceStatus(@"D:\Data", PlaceState.P2Watching, 256, 256, T0)], "1.6.0", T0, rows, rows.Length == 0 ? null : "Unique", PasswordSet: true), "");

    private static readonly StatusReadResult Watching = Answer(ServiceCondition.Watching);
    private static readonly StatusReadResult Alert = Answer(ServiceCondition.Alert, Party("rm.exe", 100, "主"), Party("bash.exe", 90, "元のエージェント"));
    private static readonly StatusReadResult Late = new(StatusReadKind.Timeout, null, "late");

    [Fact]
    public void The_choice_is_kept_and_as_Windows_takes_the_file_away() => OnSta(() =>
    {
        using var b = new Bench(America);
        b.Go(NavPage.Detail);
        Assert.Equal(["Match Windows"], b.Marked);
        Assert.False(File.Exists(b.LanguageFile));

        b.Choose("日本語");
        Assert.Equal("ja", File.ReadAllText(b.LanguageFile));
        Assert.Equal(UiLanguage.Japanese, Words.Current);
        Assert.Equal(["日本語"], b.Marked);

        b.Choose("English");
        Assert.Equal("en", File.ReadAllText(b.LanguageFile));
        Assert.Equal(["English"], b.Marked);

        b.Choose("日本語");
        b.Choose("Windows に合わせる");
        Assert.False(File.Exists(b.LanguageFile));
        Assert.Equal(UiLanguage.English, Words.Current);   // this Windows is not Japanese
        Assert.Equal(["Match Windows"], b.Marked);
        b.Choose("Match Windows");   // once more, with no file there
        Assert.DoesNotContain("Couldn't save your choice. CC Canary will go back to the previous language when you open it again.", Said(b.View.Shell));
    });

    [Theory]
    [InlineData("en", "English")]
    [InlineData("ja", "日本語")]
    [InlineData("fr", "Windows に合わせる")]
    [InlineData("a file that is far too long to be ours", "Windows に合わせる")]
    public void What_the_file_holds_is_the_marked_choice_and_a_broken_one_counts_as_none(string kept, string marked) => OnSta(() =>
    {
        using var b = new Bench(Japan, kept);
        Assert.Equal([marked], b.Marked);
    });

    [Theory]
    [InlineData("English", "Couldn't save your choice. CC Canary will go back to the previous language when you open it again.")]
    [InlineData("日本語", "保存できませんでした。CC Canary を開き直すと、元の言語に戻ります")]
    [InlineData("Windows に合わせる", "保存できませんでした。CC Canary を開き直すと、元の言語に戻ります")]
    public void A_choice_that_cannot_be_kept_still_holds_and_the_screen_says_so(string choice, string said) => OnSta(() =>
    {
        using var b = new Bench(Japan, unwritable: true);
        b.Choose(choice);
        Assert.Contains(said, Said(b.View.Shell));
        Assert.Equal([choice], b.Marked);
        b.Go(NavPage.Home);
        Assert.Contains(said, Said(b.Go(NavPage.Detail).Shell));   // still said after another screen was looked at
    });

    private sealed record Seen(string[] Home, string[] Add, string[] Detail, string[] Detection, string Window, string Icon);

    // Every word of the screens made so far: also what is folded away or collapsed, the left column, the title bar and the hover texts.
    private static Seen Look(Bench b)
    {
        string[] Of(NavPage page) { var v = b.Go(page); return [v.Title, .. Said(v.Shell)]; }
        var (home, add, detection, detail) = (Of(NavPage.Home), Of(NavPage.AddPlace), Of(NavPage.Detection), Of(NavPage.Detail));
        return new(home, add, detail, detection, b.Screen.Host!.Title, b.Tray.IconText);
    }

    [Fact]
    public void Japanese_to_English_and_back_leaves_nothing_of_the_other_language() => OnSta(() =>
    {
        using var b = new Bench(Japan);
        b.Tray.Apply(Watching);
        var add = (AddPlaceWindow)b.Go(NavPage.AddPlace);
        add.Look = _ => new FolderLook(["Assets"], 1);
        add.Launch = _ => null;
        add.Choose(@"Q:\Work");
        Press(add, AddPlaceWindow.PlaceButton);   // the sentence under the card is up, and the folder is waited for
        var detail = (DetailSettingsWindow)b.Go(NavPage.Detail);
        Press(detail, AttributionSettingsWording.MoreButton);
        var box = Boxes(detail).First();
        box.Text = "1234";
        var japanese = Look(b);

        b.Choose("English");
        var english = Look(b);
        AssertNoJapanese([.. english.Home, .. english.Add, .. english.Detail, .. english.Detection, english.Window, english.Icon]);
        Assert.Contains(@"Q:\Work", english.Add);
        Assert.Contains(AddPlaceWindow.Launched, english.Add);
        Assert.Equal("1234", Boxes(b.Go(NavPage.Detail)).First().Text);

        b.Choose("日本語");
        var back = Look(b);
        // the mark and the file differ (日本語 is chosen now, it was "as Windows"); the words do not
        Assert.Equal(japanese.Home, back.Home);
        Assert.Equal(japanese.Add, back.Add);
        Assert.Equal(japanese.Detail.Order(), back.Detail.Order());
        Assert.Equal(japanese.Detection, back.Detection);
        Assert.Equal((japanese.Window, japanese.Icon), (back.Window, back.Icon));

        // the same window all along, and the folder chosen before is still the one "囮を置く" is about
        Assert.Same(add, b.Go(NavPage.AddPlace));
        Assert.Equal(@"Q:\Work", add.Folder);
        var passed = new List<string?>();
        add.Launch = a => { passed.Add(a); return null; };
        Press(add, AddPlaceWindow.PlaceButton);
        Assert.Equal([ConfirmArgs.ForPlace(ConfirmMode.AddPlace, @"Q:\Work")], passed);
    });

    private static IEnumerable<System.Windows.Controls.TextBox> Boxes(PageView page)
    {
        static IEnumerable<System.Windows.Controls.TextBox> Walk(DependencyObject part) => part is System.Windows.Controls.TextBox t ? [t]
            : LogicalTreeHelper.GetChildren(part).OfType<DependencyObject>().SelectMany(Walk);
        return Walk((DependencyObject)page.Shell.Body!);
    }

    [Fact]
    public void A_shown_result_of_adding_follows_the_language() => OnSta(() =>
    {
        using var b = new Bench(Japan);
        var add = (AddPlaceWindow)b.Go(NavPage.AddPlace);
        add.Look = _ => new FolderLook([], 0);
        add.Launch = _ => null;
        add.Choose(@"D:\New");
        Press(add, AddPlaceWindow.PlaceButton);
        add.Update([new PlaceStatus(@"D:\New", PlaceState.P3PartialGap, 3, 256, T0)]);
        Assert.True(add.ShowsResult);

        // (the person cannot be here and at the settings screen at once: leaving a result closes it, as before. The screen itself keeps it.)
        using var _ = Words.Use(UiLanguage.English);
        add.Relabel();
        Assert.True(add.ShowsResult);
        Assert.Contains("Started watching (with gaps)", Said(add.Shell));
        AssertNoJapanese(Said(add.Shell));
    });

    [Fact]
    public void The_history_screen_is_worded_again() => OnSta(() =>
    {
        var w = new HistoryWindow(() => Task.FromResult(Late), _ => Task.FromResult(new HistoryReadResult(HistoryReadKind.NotConnected, null, "")), TimeZoneInfo.Utc);
        using var _ = Words.Use(UiLanguage.English);
        w.Relabel();
        AssertNoJapanese(Said(w.Shell));
        Assert.Contains("Reload", Said(w.Shell));
    });

    [Fact]
    public void A_change_during_a_detection_makes_the_card_again_and_keeps_what_each_button_does() => OnSta(() =>
    {
        using var b = new Bench(Japan);
        b.Tray.Apply(Alert);
        var first = Assert.Single(b.Cards);
        var japanese = first.Content!;

        b.Choose("English");
        Assert.False(first.Up);
        var second = b.Cards[^1];
        Assert.Equal(2, b.Cards.Count);
        Assert.True(second.Up);
        AssertNoJapanese([second.Content!.Words]);
        Assert.Equal(japanese.Edge, second.Content.Edge);

        // no answer comes: the card keeps its words, and they still follow the language
        b.Tray.Apply(Late);
        var english = second.Content!;
        Assert.NotNull(english.StaleLine);
        b.Choose("日本語");
        var third = b.Cards[^1];
        Assert.Equal(3, b.Cards.Count);
        Assert.Equal(japanese.Words, third.Content!.Words);
        Assert.Equal(DetectionMemory.WaitingWords, third.Content.StaleLine);

        var window = (DetectionWindow)b.Go(NavPage.Detection);
        var passed = new List<string?>();
        window.Launch = a => { passed.Add(a); return null; };
        foreach (var choice in new[] { "English", "日本語", "English" })
        {
            b.Choose(choice);
            Assert.Same(window, b.Go(NavPage.Detection));
            var buttons = Buttons((DependencyObject)window.Shell.Footer!).ToList();
            Assert.Equal(choice == "English"
                ? ["End process (all targeted)", "False alarm: unfreeze", "More options"]
                : [DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, DetectionViewModel.ConfirmButton], buttons.Select(Name));
            passed.Clear();
            buttons.ForEach(Press);
            Assert.Equal([ConfirmArgs.Terminate, ConfirmArgs.Unfreeze, null], passed);
        }
    });

    // Pictures of the settings screen with the service answering, in both languages (never shown).
    [Theory]
    [InlineData("日本語", "language_detail_ja")]
    [InlineData("English", "language_detail_en")]
    public void The_settings_screen_is_drawn_with_the_language_first(string choice, string picture) => OnSta(() =>
    {
        using var b = new Bench(Japan);
        b.Tray.Apply(new StatusReadResult(StatusReadKind.Ok, Watching.Response! with { AttributionWindow = new CcCanary.Core.Settings.AttributionSettings(1000, 100, 3000) }, ""));
        b.Choose(choice);
        var view = b.Go(NavPage.Detail);
        CcCanary.Ui.Offscreen.SaveShell(view.Shell, Path.Combine(Folder, picture + ".png"));
        var card = Buttons((DependencyObject)view.Shell.Body!).Single(x => Name(x) == "English");
        var at = card.TransformToAncestor(view.Shell).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        Assert.True(at.Width > 0 && at.Bottom < view.Shell.ActualHeight / 2 && at.Right <= view.Shell.ActualWidth, at.ToString());
    });
}
