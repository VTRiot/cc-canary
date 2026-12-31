using System.Windows;
using CcCanary.Core.Language;
using CcCanary.Ui;

namespace CcCanary.Tray;

// The tray has one window. Each screen is only an inside of it (a CanaryShell with the same left column), and going to another screen
// changes what is inside: the window itself is not shown, hidden, closed or made again, so nothing flickers (B97).
public enum NavPage { Home, AddPlace, Detail, Detection, History }

/// <summary>The left column, made in this one place.</summary>
public static class PageNav
{
    public static string Home => Words.T("見張りの状態");
    public static string AddPlace => Words.T("守る場所を足す");
    public static string Detail => Words.T("詳細設定");
    public static string Detection => Words.T("検知アラート");
    public static string History => Words.T("履歴");

    /// <summary>"検知アラート" is there only while there is a detection (and on its own screen).</summary>
    public static NavItem[] Items(NavPage current, bool detection, Action<NavPage> go)
    {
        NavItem Item(NavPage page, Glyph icon, string name) =>
            new(icon, name, page == current ? null : () => go(page), page == current);
        var items = new List<NavItem>
        {
            Item(NavPage.Home, Glyph.Home, Home),
            Item(NavPage.AddPlace, Glyph.Folder, AddPlace),
            Item(NavPage.Detail, Glyph.Gear, Detail),
            Item(NavPage.History, Glyph.History, History),
        };
        if (detection || current == NavPage.Detection) items.Add(Item(NavPage.Detection, Glyph.Octagon, Detection));
        return [.. items];
    }
}

/// <summary>One screen of the tray: the inside of the window, with the common left column.</summary>
public class PageView
{
    private bool _detection;
    private UiLanguage _drawn;   // the language the left column was drawn in

    /// <summary>Another screen was chosen (left column, or a button that leads there).</summary>
    public Action<NavPage>? PageRequested { get; set; }
    public NavPage Page { get; }
    public CanaryShell Shell { get; }
    /// <summary>The window's title while this screen is the present one.</summary>
    public string Title { get; protected set; } = "CC Canary";

    protected PageView(NavPage page, CanaryTone tone = CanaryTone.Normal)
    {
        Page = page;
        Shell = new CanaryShell(tone);
        DrawNavigation();
    }

    /// <summary>The colour set of this screen (seen in the window only while it is the present one).</summary>
    public CanaryTone Tone { get => Shell.Tone; set => Shell.Tone = value; }

    /// <summary>The window this screen is in now; null while another screen is in it.</summary>
    protected Window? Owner => Window.GetWindow(Shell);

    /// <summary>A box with these words, on the window when this screen is in one that is seen (WPF refuses a null owner).</summary>
    protected void Tell(string words)
    {
        if (Owner is { IsVisible: true } owner) System.Windows.MessageBox.Show(owner, words, "CC Canary");
        else System.Windows.MessageBox.Show(words, "CC Canary");
    }

    /// <summary>True while there is a detection to show. Drawn again only when it changes, so a press is not lost.</summary>
    public bool HasDetection
    {
        get => _detection;
        set
        {
            if (_detection == value && _drawn == Words.Current) return;
            _detection = value;
            DrawNavigation();
        }
    }

    /// <summary>The person went to another screen.</summary>
    public virtual void OnLeft() { }

    /// <summary>The language was changed: what was worded only when it was made is worded again. The screen stays the same object, with what was chosen or typed.</summary>
    public void Relabel()
    {
        Shell.Relabel();
        OnRelabel();
        DrawNavigation();
    }

    protected virtual void OnRelabel() { }

    private void DrawNavigation()
    {
        _drawn = Words.Current;
        Shell.SetNavigation(PageNav.Items(Page, _detection, page => PageRequested?.Invoke(page)));
    }
}

/// <summary>The one window of the tray's screens.</summary>
public sealed class PageHost : CanaryWindow
{
    private bool _wasMaximized;   // as it was when it was minimized

    public PageView? View { get; private set; }

    /// <summary>Puts this screen into the window: its inside, title and colours. Place, size and the maximized state stay as they are.</summary>
    public void Present(PageView view)
    {
        View = view;
        Title = view.Title;
        ShowShell(view.Shell);
    }

    /// <summary>Maximized, or minimized from being maximized.</summary>
    public bool Maximized => WindowState == WindowState.Maximized || (WindowState == WindowState.Minimized && _wasMaximized);

    /// <summary>Back from minimized to what it was before (also maximized). Nothing for a window that is not minimized.</summary>
    public void Unminimize()
    {
        if (WindowState == WindowState.Minimized) WindowState = _wasMaximized ? WindowState.Maximized : WindowState.Normal;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == WindowStateProperty && (WindowState)e.NewValue == WindowState.Minimized)
            _wasMaximized = (WindowState)e.OldValue == WindowState.Maximized;
    }
}

/// <summary>Where a window is: its ordinary rectangle and whether it is maximized.</summary>
public sealed record WindowPlace(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>What <see cref="Pages"/> does on the screen (a test puts its own, so that nothing is shown).</summary>
public interface IPageScreen
{
    /// <summary>Shown (also when minimized).</summary>
    bool IsOpen(Window w);
    /// <summary>The person is at it now: the window in front.</summary>
    bool IsSeen(Window w);
    WindowPlace? Read(Window w);
    /// <summary>The window is to be in front, at this place when there is one. One that is in front already stays as it is.</summary>
    void Show(Window w, WindowPlace? at);
}

/// <summary>Keeps the screens of the one window.</summary>
public sealed class Pages(Func<NavPage, PageView> create, IPageScreen screen)
{
    private readonly Dictionary<NavPage, PageView> _views = [];
    private PageHost? _window;
    private PageView? _current;
    private WindowPlace? _last;

    public IReadOnlyCollection<PageView> All => [.. _views.Values];
    public PageView? Current => _current;
    /// <summary>The window, from the first screen asked for until it is closed.</summary>
    public PageHost? Window => _window;

    /// <summary>The window is open (also minimized or behind others) and that screen is in it.</summary>
    public bool IsOpen(NavPage page) => _current?.Page == page && _window is { } w && screen.IsOpen(w);
    /// <summary>The person is at that screen now.</summary>
    public bool IsSeen(NavPage page) => IsOpen(page) && screen.IsSeen(_window!);

    /// <summary>Every screen made so far, and the window's title, in the language of now. The window is not shown, moved or brought forward.</summary>
    public void Relabel()
    {
        foreach (var view in _views.Values) view.Relabel();
        if (_window is not null && _current is not null) _window.Title = _current.Title;
    }

    public PageView Go(NavPage page)
    {
        if (!_views.TryGetValue(page, out var view)) _views[page] = view = create(page);
        var window = _window ?? MakeWindow();
        var from = _current;
        var at = screen.IsOpen(window) ? null : _last;
        _current = view;
        window.Present(view);   // before it is shown, so that it never comes up with the former inside
        screen.Show(window, at);
        if (from != view) from?.OnLeft();
        return view;
    }

    private PageHost MakeWindow()
    {
        var w = new PageHost();
        w.Closing += (_, e) => { if (!e.Cancel && screen.IsOpen(w)) _last = screen.Read(w); };
        // closing the window ends all the screens: nothing stays behind with old contents
        w.Closed += (_, _) =>
        {
            if (_window != w) return;
            _window = null;
            _current = null;
            _views.Clear();
        };
        return _window = w;
    }
}

/// <summary>The real screen.</summary>
public sealed class WpfPageScreen : IPageScreen
{
    public bool IsOpen(Window w) => w.IsVisible;

    // Only the window in use counts (not while a dialog of its own is in front): one that merely stands somewhere may be covered, and a doubt means one card more, not one less.
    public bool IsSeen(Window w) => w is { IsVisible: true, IsActive: true } && w.WindowState != WindowState.Minimized;

    public WindowPlace? Read(Window w)
    {
        if (w.WindowState == WindowState.Normal)
            return double.IsNaN(w.Left) || double.IsNaN(w.Top) ? null : new(w.Left, w.Top, w.Width, w.Height, false);
        var r = w.RestoreBounds;
        return r.IsEmpty ? null : new(r.Left, r.Top, r.Width, r.Height, (w as PageHost)?.Maximized ?? w.WindowState == WindowState.Maximized);
    }

    public void Show(Window w, WindowPlace? at)
    {
        // a press inside the window that is in front changes only what is inside
        if (at is null && IsSeen(w)) return;
        if (at is not null) Put(w, at);
        (w as PageHost)?.Unminimize();
        UiKit.BringToFront(w);
        // after it is shown, so that the window hears of being maximized and keeps its inside on the screen
        if (at is { Maximized: true }) w.WindowState = WindowState.Maximized;
    }

    /// <summary>The ordinary rectangle of a window, before it is shown.</summary>
    public static void Put(Window w, WindowPlace at)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.WindowState = WindowState.Normal;
        w.Left = at.Left;
        w.Top = at.Top;
        w.Width = at.Width;
        w.Height = at.Height;
    }
}
