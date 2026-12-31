using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;
using CcCanary.Ui;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;

namespace CcCanary.Tray;

/// <summary>The card of a detection, as the tray drives it (a test puts its own, so that nothing is shown).</summary>
internal interface IDetectionCard
{
    void Update(DetectionCardContent content);
    /// <summary>Puts it on the screen. Throws when it cannot: the tray then brings the detection window forward instead.</summary>
    void Show();
    void Close();
}

// design/gui/v3 n05-n08 and D3 6-2: a small card at the lower right. Sizes are WPF units (380 x 160 or more), not the design units of the large window.
/// <summary>The inside of the card: the edge colour, "CC Canary", the small canary, the words, "開く" and "×".</summary>
public sealed class DetectionCardView : Grid
{
    public const double CardWidth = 380;
    public const double CardHeight = 160;
    public static string OpenWords => Words.T("開く");
    public static string CloseName => Words.T("閉じる");
    private const double Radius = 12;
    private const double Stripe = 7;
    private const double TopStripe = 4;
    private const double BirdHeight = 104;

    private readonly Rectangle _left = new() { Width = Stripe, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Rectangle _top = new() { Height = TopStripe, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _bird = new() { Width = 92, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _words = Kit.Text("", 16, bold: true);
    private readonly TextBlock _place = Kit.Text("", 12.5, margin: new Thickness(0, 6, 0, 0));
    private readonly TextBlock _stale = Kit.Text("", 12, Keys.Caution, margin: new Thickness(0, 6, 0, 0));
    private DetectionCardContent? _shown;

    public DetectionCardView(Action open, Action close)
    {
        Theme.Apply(this, CanaryTone.Normal);
        Width = CardWidth;
        MinHeight = CardHeight;

        var ground = new Rectangle();
        ground.SetResourceReference(Shape.FillProperty, Keys.Ground);
        Children.Add(ground);
        Children.Add(_left);
        Children.Add(_top);
        var line = new Border { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1), IsHitTestVisible = false };
        line.SetResourceReference(Border.BorderBrushProperty, Keys.CardLine);

        var name = Kit.Text("CC Canary", 13.5, bold: true);
        name.VerticalAlignment = VerticalAlignment.Center;
        var cross = new Button { Content = Kit.Icon(Glyph.Close, 14), Width = 28, Height = 24, HorizontalAlignment = HorizontalAlignment.Right, Focusable = false };
        cross.SetResourceReference(FrameworkElement.StyleProperty, "Cc.Button.Flat");
        System.Windows.Automation.AutomationProperties.SetName(cross, CloseName);
        cross.Click += (_, _) => close();
        var head = new Grid();
        head.Children.Add(name);
        head.Children.Add(cross);

        var go = Kit.PrimaryButton(OpenWords, null, open);
        go.Width = 96;
        go.Height = 32;
        go.FontSize = 14;
        go.Padding = new Thickness(0);
        go.Focusable = false;
        go.HorizontalAlignment = HorizontalAlignment.Right;
        go.Margin = new Thickness(0, 8, 0, 0);

        var words = Kit.Column(0, _words, _place, _stale);
        words.VerticalAlignment = VerticalAlignment.Center;
        var middle = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        DockPanel.SetDock(_bird, Dock.Left);
        middle.Children.Add(_bird);
        words.Margin = new Thickness(8, 0, 0, 0);
        middle.Children.Add(words);

        var body = new DockPanel { Margin = new Thickness(Stripe + 10, TopStripe + 4, 10, 10) };
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(go, Dock.Bottom);
        body.Children.Add(head);
        body.Children.Add(go);
        body.Children.Add(middle);
        Children.Add(body);
        Children.Add(line);
        SizeChanged += (_, e) => Clip = new RectangleGeometry(new Rect(e.NewSize), Radius, Radius);
    }

    public void Update(DetectionCardContent content)
    {
        if (content == _shown) return;
        bool redraw = _shown?.Edge != content.Edge;
        _shown = content;
        _words.Text = content.Words;
        Say(_place, content.PlaceLine);
        Say(_stale, content.StaleLine);
        if (!redraw) return;
        var (left, top) = content.Edge switch
        {
            CardEdge.Judging => (Keys.Accent, (string?)null),
            CardEdge.Frozen => (Keys.Danger, Keys.Band),
            _ => (Keys.Band, null),
        };
        _left.SetResourceReference(Shape.FillProperty, left);
        _left.Margin = new Thickness(0, top is null ? 0 : TopStripe, 0, 0);
        _top.Visibility = top is null ? Visibility.Collapsed : Visibility.Visible;
        if (top is not null) _top.SetResourceReference(Shape.FillProperty, top);
        _bird.Child = Kit.Canary(content.Edge == CardEdge.Judging ? CanaryPose.Stand : CanaryPose.Halt, BirdHeight);
    }

    private static void Say(TextBlock line, string? text)
    {
        line.Text = text ?? "";
        line.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The lower right of the work area of the main screen, never past its left or top edge (WPF units, so any scale of the screen).</summary>
    public static Point Place(Size card, Rect area)
    {
        const double margin = 12;
        return new Point(
            Math.Max(area.Left, area.Right - card.Width - margin),
            Math.Max(area.Top, area.Bottom - card.Height - margin));
    }
}

// Never takes the keys: not activated when shown or clicked, on top, not on the taskbar and not in Alt+Tab. Made when needed and thrown away when closed.
internal sealed class DetectionCardWindow : Window, IDetectionCard
{
    private readonly DetectionCardView _view;

    public DetectionCardWindow(Action open, Action close)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = Words.T("CC Canary　検知の知らせ");
        Content = _view = new DetectionCardView(open, close);
        SourceInitialized += (_, _) => KeepAway();
        // the words can grow: the lower edge stays where it is
        SizeChanged += (_, e) => MoveTo(e.NewSize);
    }

    public void Update(DetectionCardContent content)
    {
        _view.Update(content);
        _view.Measure(new Size(DetectionCardView.CardWidth, double.PositiveInfinity));
        MoveTo(_view.DesiredSize);
    }

    void IDetectionCard.Show()
    {
        Show();
        if (!IsVisible) throw new InvalidOperationException("the card is not on the screen");
    }

    private void MoveTo(Size size)
    {
        var at = DetectionCardView.Place(size, SystemParameters.WorkArea);
        (Left, Top) = (at.X, at.Y);
    }

    private void KeepAway()
    {
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, ExStyle, (GetWindowLong(handle, ExStyle) | NoActivate | ToolWindow) & ~AppWindow);
        HwndSource.FromHwnd(handle)?.AddHook(NoActivateByMouse);
    }

    private static IntPtr NoActivateByMouse(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int mouseActivate = 0x0021, noActivate = 3;
        if (message != mouseActivate) return IntPtr.Zero;
        handled = true;
        return noActivate;
    }

    internal const int ExStyle = -20;
    internal const int NoActivate = 0x08000000, ToolWindow = 0x00000080, AppWindow = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    internal static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);
}
