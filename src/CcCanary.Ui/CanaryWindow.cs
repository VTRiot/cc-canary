using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;

namespace CcCanary.Ui;

/// <summary>A window with our own title bar. Fill <see cref="Shell"/> (or put another one in with <see cref="ShowShell"/>); Window.Closing can still refuse to close.</summary>
public class CanaryWindow : Window
{
    public CanaryShell Shell { get; private set; }

    private readonly double _scale;

    public CanaryWindow(CanaryTone tone = CanaryTone.Normal)
    {
        Shell = new CanaryShell(tone);
        Title = "CC Canary";
        Icon = Art.AppIcon;

        // Smaller than designed only when the screen is too small for it.
        var area = SystemParameters.WorkArea;
        double scale = _scale = Math.Min(Metrics.Scale, Math.Min(area.Width / Metrics.DesignWidth, area.Height / Metrics.DesignHeight));
        Width = MinWidth = Metrics.DesignWidth * scale;
        Height = MinHeight = Metrics.DesignHeight * scale;

        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = Metrics.TitleBar * scale,
            ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(Metrics.FrameRadius * scale),
            UseAeroCaptionButtons = false,
        });
        SetResourceReference(BackgroundProperty, Keys.Ground);
        Wire(Shell);
        // A key held down since the last screen is not an answer to this one: Enter, Esc and Space on a button count once per press.
        PreviewKeyDown += (_, e) => { if (IsHeldAnswer(e.IsRepeat, e.Key, e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase)) e.Handled = true; };
    }

    /// <summary>True for the repeats of a held key that would press a button.</summary>
    public static bool IsHeldAnswer(bool repeat, System.Windows.Input.Key key, bool onButton) =>
        repeat && (key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Escape || (key == System.Windows.Input.Key.Space && onButton));

    /// <summary>Changes the colour set of the window and of everything in it.</summary>
    public CanaryTone Tone
    {
        get => Shell.Tone;
        set => Shell.Tone = value;
    }

    /// <summary>Puts another inside into this same window. The window takes its colours, and no longer follows the one that was taken out.</summary>
    protected void ShowShell(CanaryShell shell)
    {
        if (shell == Shell) return;
        Shell.MinimizeRequested -= Minimize;
        Shell.MaximizeRequested -= ToggleMaximize;
        Shell.CloseRequested -= Close;
        Shell.ToneChanged -= Recolour;
        Shell = shell;
        Wire(shell);
    }

    private void Wire(CanaryShell shell)
    {
        shell.ContentScale = _scale;
        shell.MinimizeRequested += Minimize;
        shell.MaximizeRequested += ToggleMaximize;
        shell.CloseRequested += Close;
        shell.ToneChanged += Recolour;
        Content = shell;
        Recolour();
    }

    private void Recolour() => Theme.Apply(this, Shell.Tone);

    private void Minimize() => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Rounded corners, as in the pictures (Windows 11; older Windows ignores the request).
        const int cornerPreference = 33, round = 2;
        int value = round;
        var handle = new WindowInteropHelper(this).Handle;
        _ = DwmSetWindowAttribute(handle, cornerPreference, ref value, sizeof(int));
        HwndSource.FromHwnd(handle)?.AddHook(OnMessage);
    }

    // B96: a window without the system frame is maximized over the whole screen, taskbar and all, and its foot went under the taskbar. Windows asks here where a maximized window goes.
    // Not marked handled: WPF still puts its own smallest size into the same answer.
    private static IntPtr OnMessage(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int getMinMaxInfo = 0x24;
        if (message != getMinMaxInfo) return IntPtr.Zero;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(window, 2), ref info)) return IntPtr.Zero;
        var (x, y, width, height) = MaximizedPlace((info.Screen.Left, info.Screen.Top), (info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom));
        // MINMAXINFO: ptReserved, ptMaxSize, ptMaxPosition, ...
        Marshal.WriteInt32(l, 8, width);
        Marshal.WriteInt32(l, 12, height);
        Marshal.WriteInt32(l, 16, x);
        Marshal.WriteInt32(l, 20, y);
        return IntPtr.Zero;
    }

    /// <summary>Where a maximized window goes: exactly the work area (the screen without the taskbar), told from the corner of its screen.</summary>
    public static (int X, int Y, int Width, int Height) MaximizedPlace((int Left, int Top) screen, (int Left, int Top, int Right, int Bottom) work) =>
        (work.Left - screen.Left, work.Top - screen.Top, work.Right - work.Left, work.Bottom - work.Top);

    [StructLayout(LayoutKind.Sequential)]
    private struct Box { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Box Screen, Work; public int Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
