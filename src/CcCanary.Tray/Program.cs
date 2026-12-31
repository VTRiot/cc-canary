using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CcCanary.Core.Confirm;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray;

// The screen side: a tray icon that asks the service for its status every few seconds.
// One tray per logon session: a second start only brings up the first one's status window.
// Options (for hand checks): --pipe-name <name>  --show-detail / --show-status (open that window right after start)  --software-render (draw without the GPU)
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // first: the words that follow are read as before. The installer hands over the language chosen in it (--keep-lang).
        var (kept, others) = LanguageChoice.TakeAndKeep(args, LanguageChoice.DefaultFilePath(), CultureInfo.CurrentUICulture);
        var (language, rest) = LanguageChoice.TakeArgument(others);
        Words.Set(LanguageChoice.Decide(language ?? kept, LanguageChoice.ReadFile(LanguageChoice.DefaultFilePath()), CultureInfo.CurrentUICulture));
        args = rest;
        var pipe = IpcProtocol.DefaultPipeName;
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == "--pipe-name") pipe = args[i + 1];
#if DEBUG
        // the benches start this exe against a pipe of their own, made by the same account (PipeOwner; compiled out of the shipped exe)
        CcCanary.Core.Ipc.PipeOwner.OwnAccountAllowed = name => name == pipe;
#endif
        var showDetail = args.Contains("--show-detail");
        var showStatus = args.Contains("--show-status");
        // Hand checks: draw without the GPU, and say which drawing tier WPF found (stderr; seen only when a hand check redirects it).
        if (args.Contains("--software-render")) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var only = SingleInstance.TryStart(SingleInstance.NameFor(pipe), out var asked);
        if (only == null)
        {
            if (!asked && (showStatus || showDetail)) System.Windows.MessageBox.Show(Words.T("CC Canary のアイコンは、もう右下に出ています（隠れている時は ^ の中）。そのメニューの「メインウィンドウ」から開いてください。"), "CC Canary");
            return 0;
        }
        using var tray = new TrayController(app, pipe);
        tray.Start();
        only.Listen(() => app.Dispatcher.BeginInvoke(new Action(tray.ShowStatus)));
        // Opened once the message loop runs, the same way the menu item opens it.
        Console.Error.WriteLine("render tier " + (System.Windows.Media.RenderCapability.Tier >> 16) + ", mode " + System.Windows.Media.RenderOptions.ProcessRenderMode);
        if (showDetail) app.Dispatcher.BeginInvoke(new Action(tray.ShowDetail));
        if (showStatus) app.Dispatcher.BeginInvoke(new Action(tray.ShowStatus));
        return app.Run();
    }
}

public sealed class TrayController : IDisposable
{
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(3);
    // 4 s: on a loaded machine the answer often takes longer than 2 (the service itself gives one request 5 s).
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HistoryLimit = TimeSpan.FromSeconds(4);

    private readonly System.Windows.Application _app;
    private readonly string _pipe;
    private readonly System.Windows.Forms.NotifyIcon _icon = new();
    private readonly Dictionary<TrayIcon, System.Drawing.Icon> _icons = new();
    private readonly DispatcherTimer _timer = new();
    private readonly Pages _pages;
    private TrayMenuWindow? _menu;
    private StatusReadResult? _last;
    private ElevationReading? _elevation;
    private readonly NoticeAgreement _agreement;
    private readonly DetectionAutoShow _autoShow = new();
    private readonly DetectionMemory _memory = new();
    private readonly Func<Action, Action, IDetectionCard> _makeCard;
    private IDetectionCard? _card;
    private DetectionCardContent? _cardContent;
    private UiLanguage _cardLanguage;   // the language the card was made in: its button and title are set then
    // The words of the card in both languages, made together: kept words (no answer, "片付け中") can then follow a change of language.
    private DetectionCardContent? _cardContentOther;
    private UiLanguage _contentLanguage;
    private readonly string? _languageFile;   // null: the choice is neither read nor written (a test without one)
    private readonly Action<UiLanguage> _setLanguage;
    private readonly CultureInfo _windowsUi;
    private UiLanguage? _languageChoice;   // what the person chose; null: as Windows
    private bool _languageNotSaved;
    private bool _over;
    private bool _resultOwed;   // what was told so far (by a card or in the window) was only "being judged": the result is still to be told
    private bool _asking;
    private string? _menuKey;

    public TrayController(System.Windows.Application app, string pipe) : this(app, pipe, new WpfPageScreen(), (open, close) => new DetectionCardWindow(open, close), new NoticeAgreement(NoticeAgreement.DefaultPath), LanguageChoice.DefaultFilePath()) { }

    // A test puts its own screen and its own card (nothing is shown). makeCard takes what "開く" and "×" do.
    internal TrayController(System.Windows.Application app, string pipe, IPageScreen screen, Func<Action, Action, IDetectionCard> makeCard, NoticeAgreement? agreement = null,
        string? languageFile = null, Action<UiLanguage>? setLanguage = null, CultureInfo? windowsUi = null)
    {
        _languageFile = languageFile;
        _setLanguage = setLanguage ?? Words.Set;
        _windowsUi = windowsUi ?? CultureInfo.CurrentUICulture;
        if (languageFile is not null) _languageChoice = LanguageChoice.Parse(LanguageChoice.ReadFile(languageFile));
        _app = app;
        _agreement = agreement ?? new NoticeAgreement(null);
        _pipe = pipe;
        _pages = new Pages(CreatePage, screen);
        _makeCard = makeCard;
        foreach (var t in Enum.GetValues<TrayIcon>()) _icons[t] = TrayLook.Load(t, System.Windows.Forms.SystemInformation.SmallIconSize);
    }

    public void Start()
    {
        _icon.MouseUp += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowMenu(); };
        _icon.MouseDoubleClick += (_, _) => ShowWindow();
        Apply(null);
        _icon.Visible = true;
        _timer.Interval = PollEvery;
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
        // From inside the message loop, so that the rest of the first poll comes back to the screen thread too: it may have to open the detection window,
        // and that is asked for once (a failure there would not be tried again at the next poll).
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => _ = PollAsync()));
    }

    // Scene 02: a card of our own above the icon (the picture's "見張りを止める" is left out: the program has no such thing).
    private void ShowMenu()
    {
        var vm = StatusViewModel.FromResult(_last, TimeZoneInfo.Local, _elevation);
        _menu = new TrayMenuWindow(vm.Condition, vm.Headline, vm.LastCheckedLine, MenuItems());
        _menu.ShowAtPointer();
    }

    private IReadOnlyList<TrayMenuItem> MenuItems() => TrayMenuEntries.Make(
        HasDetection, StatusViewModel.FromResult(_last, TimeZoneInfo.Local).Guide is not null, ShowWindow, ShowDetection, () => Go(NavPage.History),
        () => Launch(ConfirmLauncher.GuideArgument), ShowDetail, () => _app.Shutdown());

    private async Task PollAsync()
    {
        if (_asking) return;
        _asking = true;
        try { Apply(await StatusPipeClient.ReadStatusAsync(_pipe, AskLimit)); }
        finally { _asking = false; }
    }

    // While no answer comes the last content is still there to be seen (1.3.4, U2).
    // Once it is over (T79) the mark stays only as long as the detection window is open.
    private bool HasDetection => (!_over || _pages.IsOpen(NavPage.Detection)) && (TrayLook.HasDetection(_last) || _memory.IsKeeping);

    // An answer came that says the detection is over (as DetectionAutoShow counts it), and nobody is left to answer about.
    private static bool IsOver(StatusReadResult? r) => r is { IsOk: true } && DetectionFactsReader.IsOver(r.Response!);

    /// <summary>Takes one poll into the icon, the screens and the detection window (null: nothing has been asked yet).</summary>
    internal void Apply(StatusReadResult? r)
    {
        _last = r;
        _memory.Take(r);
        if (r is { IsOk: true }) _over = IsOver(r);   // no answer does not take back that it is over
        if (_over && !_pages.IsOpen(NavPage.Detection)) _memory.Forget();
        var cond = r is { IsOk: true } ? r.Response!.Condition : ServiceCondition.Disconnected;
        var look = TrayLook.From(r);
        _icon.Icon = _icons[look.Icon];
        _icon.Text = look.Tooltip;
        // B57: read at every update (also while the service is stopped), so a changed setting shows.
        _elevation = new ElevationReading(ElevationCheck.ReadCurrent(), DateTimeOffset.Now);
        if (_elevation.Verdict == ElevationVerdict.Prompts) _agreement.Forget();
        foreach (var page in _pages.All) Refresh(page);

        // an open menu was built from the last answer: it goes away when the state changes
        var menuKey = Words.Current.ToString() + cond + StatusViewModel.FromResult(r, TimeZoneInfo.Local, _elevation).Headline + HasDetection;
        if (_menuKey != menuKey) _menu?.CloseOnce();
        _menuKey = menuKey;

        Notify(r);
    }

    // 状態と画面: a detection is told by the card at the lower right, one card for one detection (DetectionAutoShow). While the detection window is seen there is none.
    private void Notify(StatusReadResult? r)
    {
        var signal = _autoShow.Next(r);
        if (signal == AutoShow.Close) { CloseCard(); _resultOwed = false; }
        else if (_pages.IsSeen(NavPage.Detection))
        {
            CloseCard();
            if (HasResult(r)) _resultOwed = false;   // read in the window
            else if (signal == AutoShow.Raise) _resultOwed = true;
        }
        else if (signal == AutoShow.Raise || _card is not null || (_resultOwed && HasResult(r))) PutCard(r);
    }

    private bool HasResult(StatusReadResult? r) => r is { IsOk: true, Response.Condition: ServiceCondition.Alert } && DetectionCardContent.From(r.Response!, CurrentDetection()).Edge != CardEdge.Judging;

    // Makes the card, or changes the words of the one that is up. If that fails in any way, the detection window comes forward as before: a detection is never left untold.
    private void PutCard(StatusReadResult? r)
    {
        try
        {
            // no answer: the words stay, and it is said that they are old. "片付け中" says nothing about the detection: the words stay.
            if (_cardContent is not null && _contentLanguage != Words.Current) (_cardContent, _cardContentOther) = (_cardContentOther, _cardContent);
            _contentLanguage = Words.Current;
            var other = Words.Current == UiLanguage.Japanese ? UiLanguage.English : UiLanguage.Japanese;
            DetectionCardContent content;
            if (r is not { IsOk: true })
            {
                content = _cardContent! with { StaleLine = DetectionMemory.WaitingWords };
                using (Words.Use(other)) _cardContentOther = _cardContentOther! with { StaleLine = DetectionMemory.WaitingWords };
            }
            else if (r.Response!.Condition == ServiceCondition.Cleaning && _cardContent is not null) content = _cardContent;
            else
            {
                content = DetectionCardContent.From(r.Response!, CurrentDetection());
                using (Words.Use(other)) _cardContentOther = DetectionCardContent.From(r.Response!, CurrentDetection());
            }
            _cardContent = content;
            if (_card is not null && _cardLanguage != Words.Current) { var old = _card; _card = null; old.Close(); }
            if (_card is not null) { _card.Update(content); return; }
            _resultOwed = false;
            _cardLanguage = Words.Current;
            _card = _makeCard(OpenFromCard, CloseCard);
            _card.Update(content);
            _card.Show();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("the card could not be shown: " + e.Message);
            CloseCard();
            ShowDetection();
        }
    }

    private void OpenFromCard() => ShowDetection();   // closes the card when the screen is really seen (Go)

    private void CloseCard()
    {
        var card = _card;
        if (card is not null && _cardContent?.Edge == CardEdge.Judging) _resultOwed = true;
        _card = null;
        try { card?.Close(); }
        catch (Exception e) { Console.Error.WriteLine("the card could not be closed: " + e.Message); }
    }

    // Facts come from the service's answer (Stopped / Attribution), kept while no answer comes; with nothing handled yet this shows "相手を調べています".
    private DetectionViewModel CurrentDetection() => _memory.View(TimeZoneInfo.Local);

    private AttributionSettingsViewModel CurrentDetail() =>
        AttributionSettingsViewModel.From(_last is { IsOk: true } ? _last.Response : null);

    // The screens. Which one is in the window, and where the window is, is Pages'; here they are only made and fed.
    private PageView CreatePage(NavPage page)
    {
        PageView made;
        switch (page)
        {
            case NavPage.AddPlace:
                made = new AddPlaceWindow();
                break;
            case NavPage.Detail:
                var detail = new DetailSettingsWindow();
                detail.ChangeRequested = (b, a, d) => RunPlan(detail, CurrentDetail().PlanChange(b, a, d));
                detail.ResetRequested = () => RunPlan(detail, CurrentDetail().PlanReset());
                detail.PasswordRequested = ChangePassword;
                detail.TutorialRequested = () => Launch(ConfirmLauncher.GuideArgument);
                detail.NoticeFixRequested = OpenUacSettings;
                detail.LanguageChosen = ChooseLanguage;
                made = detail;
                break;
            case NavPage.Detection:
                made = new DetectionWindow();
                break;
            case NavPage.History:
                // 1.4: asked only when the screen is opened or "読み直す" is pressed, apart from the 3 second update
                made = new HistoryWindow(
                    () => StatusPipeClient.ReadStatusAsync(_pipe, AskLimit),
                    version => StatusPipeClient.ReadHistoryAsync(_pipe, version, HistoryLimit),
                    TimeZoneInfo.Local);
                break;
            default:
                var status = new StatusWindow
                {
                    AddPlaceRequested = () => Go(NavPage.AddPlace),
                    RemovePlaceRequested = RemovePlace,
                    NoticeAgreed = AgreeToNotice,
                    NoticeFixRequested = OpenUacSettings,
                    GuideRequested = () => Launch(ConfirmLauncher.GuideArgument),
                    DetectionRequested = () => Go(NavPage.Detection),
                };
                made = status;
                break;
        }
        made.PageRequested = Go;
        Refresh(made);
        return made;
    }

    // Puts the last answer on a screen (also one that is not in the window now: it is current when it is put in again).
    private void Refresh(PageView page)
    {
        page.HasDetection = HasDetection;
        switch (page)
        {
            case StatusWindow status: status.Update(StatusViewModel.FromResult(_last, TimeZoneInfo.Local, _agreement.Agreed ? null : _elevation)); break;
            case DetectionWindow detection: detection.Update(CurrentDetection()); break;
            case DetailSettingsWindow detail:
                detail.Update(CurrentDetail(), _last is { IsOk: true }, ElevationWording.Headline(_elevation?.Verdict));
                detail.ShowLanguage(_languageChoice, _languageNotSaved);
                break;
            case AddPlaceWindow place: place.Update(_last is { IsOk: true } ? _last.Response!.Places : null); break;
            // before the first answer nothing is known; after it, no answer means "not reached" (what was heard before stays)
            case HistoryWindow history: if (_last is not null) history.Update(_last.IsOk ? _last.Response!.Places : null); break;
        }
    }

    // "場所を足す" picks the folder in our own screen (scene 04); CcCanary.Window.exe (elevated, with the password) does the rest.
    private void Go(NavPage page)
    {
        // Without a password nothing can be added: the guide sets it first.
        if (page == NavPage.AddPlace && _last is { IsOk: true } && _last.Response!.PasswordSet == false) { Launch(ConfirmLauncher.GuideArgument); return; }
        // opening the history reads it (and only that: the window is not made to read by being made or updated)
        var shown = _pages.Go(page);
        if (shown is HistoryWindow history) _ = history.ReadAsync();
        if (shown is DetectionWindow && _pages.IsSeen(NavPage.Detection)) CloseCard();   // the same thing is not told twice; while it is not in front (a folder dialog of the window is up) the card stays, and Notify closes it once the screen is seen
    }

    // "詳細設定": the two widths and the deadline of the attribution window. The values are read from the status answer; a change goes through the confirmation exe (elevation + password).
    public void ShowDetail() => Go(NavPage.Detail);

    // A plan either starts the confirmation exe or says why not (a wrong value costs no elevation).
    private static void RunPlan(DetailSettingsWindow detail, AttributionPlan plan)
    {
        if (plan.Problem != null) { detail.ShowMessage(plan.Problem, true); return; }
        var problem = ConfirmLauncher.Start(plan.Arguments);
        detail.ShowMessage(problem ?? AttributionSettingsWording.Launched, problem != null);
    }

    // While no password is set the guide sets it (as for "場所を足す").
    private void ChangePassword() => Launch(_last is { IsOk: true } && _last.Response!.PasswordSet == false ? ConfirmLauncher.GuideArgument : ConfirmArgs.Password);

    // "言語" on the settings screen: kept in language.txt ("as Windows" takes the file away) and in force at once. A file that cannot
    // be written does not stop the change: the screen says that it holds only until CC Canary is opened again.
    private void ChooseLanguage(UiLanguage? choice)
    {
        var before = Words.Current;
        _languageChoice = choice;
        _languageNotSaved = _languageFile is not null && !LanguageChoice.Save(_languageFile, choice);
        _setLanguage(choice ?? LanguageChoice.Decide(null, null, _windowsUi));
        if (Words.Current != before) Relabel();
        else foreach (var page in _pages.All) Refresh(page);
    }

    // Words again what is up now. Not through Apply: the same answer must not be taken in twice.
    private void Relabel()
    {
        _menu?.CloseOnce();
        _pages.Relabel();
        foreach (var page in _pages.All) Refresh(page);
        _icon.Text = TrayLook.From(_last).Tooltip;
        if (_card is not null) PutCard(_last);
    }

    /// <summary>The screens, and the text on the icon (for the tests).</summary>
    internal Pages Screens => _pages;
    internal string IconText => _icon.Text;

    private void AgreeToNotice()
    {
        _agreement.Agree();
        foreach (var page in _pages.All) Refresh(page);
    }

    // Windows' own screen of the setting: CC Canary only opens it and changes nothing.
    private void OpenUacSettings()
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                System.IO.Path.Combine(Environment.SystemDirectory, "UserAccountControlSettings.exe")) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or System.IO.FileNotFoundException)
        {
            System.Windows.MessageBox.Show(Words.T("開けませんでした（{0}）", e.Message), "CC Canary");
        }
    }

    private void ShowDetection() => Go(NavPage.Detection);

    /// <summary>Opens the status window (the menu's "メインウィンドウ"); for hand checks.</summary>
    public void ShowStatus() => ShowWindow();

    private void ShowWindow() => Go(NavPage.Home);

    private void RemovePlace(string path) => Launch(ConfirmArgs.ForPlace(ConfirmMode.RemovePlace, path));

    private void Launch(string args)
    {
        var problem = ConfirmLauncher.Start(args);
        if (problem == null) return;
        // From the tray menu there may be no screen to own the message (a null owner is refused by WPF).
        if (_pages.Window is { IsVisible: true } owner) System.Windows.MessageBox.Show(owner, problem, "CC Canary");
        else System.Windows.MessageBox.Show(problem, "CC Canary");
    }

    public void Dispose()
    {
        _timer.Stop();
        CloseCard();
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
    }
}
