using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CcCanary.Core.Language;
using System.Windows.Shapes;
using CcCanary.Core.State;
using CcCanary.Ui;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace CcCanary.Tray;

/// <summary>One row of the tray menu.</summary>
public sealed record TrayMenuItem(Glyph Icon, string Name, Action Click);

/// <summary>The entries of the tray menu, top to bottom.</summary>
public static class TrayMenuEntries
{
    public static string MainWindow => Words.T("メインウィンドウ");

    public static IReadOnlyList<TrayMenuItem> Make(
        bool detection, bool setupLeft, Action open, Action showDetection, Action history, Action guide, Action detail, Action quit) =>
    [
        new(Glyph.Folder, MainWindow, open),
        // only while there is something to show: the red window with nothing in it looks like an alarm
        .. detection ? [new TrayMenuItem(Glyph.Octagon, PageNav.Detection, showDetection)] : Array.Empty<TrayMenuItem>(),
        new(Glyph.History, PageNav.History, history),
        // only until the password and the first place are set; afterwards it is on the settings screen (the password too)
        .. setupLeft ? [new TrayMenuItem(Glyph.Signal, StatusWindow.Tutorial, guide)] : Array.Empty<TrayMenuItem>(),
        new(Glyph.Gear, PageNav.Detail, detail),
        new(Glyph.Close, Words.T("アイコンを消す（見張りは続く）"), quit),
    ];
}

/// <summary>Scene 02: the card above the tray icon: the whole state, the last checked time, then the entries. Drawn here; <see cref="TrayMenuWindow"/> shows it.</summary>
public sealed class TrayMenuCard : Grid
{
    public const double DesignWidth = 620;
    private const double Tail = 34;
    private readonly Polygon _tail = new();

    public TrayMenuCard(ServiceCondition condition, string headline, string lastChecked, IReadOnlyList<TrayMenuItem> items)
    {
        var tone = condition is ServiceCondition.Alert or ServiceCondition.Confirming ? CanaryTone.Alert : CanaryTone.Normal;
        Theme.Apply(this, tone);
        Width = DesignWidth;
        LayoutTransform = new ScaleTransform(Metrics.Scale, Metrics.Scale);

        var (icon, colour) = StatusWindow.Mark(condition);
        var head = Kit.Headline(icon, headline, colour);
        head.MaxHeight = 96;
        var rows = Kit.Column(10, [.. items.Select(i => (UIElement)Row(i))]);
        var body = Kit.Column(18, head, Kit.IconLine(Glyph.Calendar, lastChecked, Metrics.SmallText + 4), rows);
        body.Margin = new Thickness(34, 40, 34, 30);

        var inside = new Grid();
        var smoke = Kit.Picture(Art.Smoke(tone), 34);
        smoke.Stretch = Stretch.Fill;
        smoke.VerticalAlignment = VerticalAlignment.Top;
        smoke.Margin = new Thickness(14, 1, 14, 0);
        inside.Children.Add(smoke);
        inside.Children.Add(body);
        var card = new Border { CornerRadius = new CornerRadius(26), BorderThickness = new Thickness(Metrics.Line), Child = inside };
        card.SetResourceReference(Border.BackgroundProperty, Keys.Ground);
        card.SetResourceReference(Border.BorderBrushProperty, Keys.CardLine);

        _tail.Points = [new Point(0, 0), new Point(2 * Tail, 0), new Point(Tail, Tail)];
        _tail.SetResourceReference(Shape.FillProperty, Keys.Ground);
        _tail.HorizontalAlignment = HorizontalAlignment.Left;
        _tail.Margin = new Thickness(DesignWidth / 2 - Tail, -Metrics.Line, 0, 0);

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(card);
        SetRow(_tail, 1);
        Children.Add(_tail);
    }

    /// <summary>Puts the point under the card at this place (design units from the card's left edge). Null: no point (the card is not above the icon).</summary>
    public void PointAt(double? x)
    {
        _tail.Visibility = x is null ? Visibility.Hidden : Visibility.Visible;
        if (x is { } at) _tail.Margin = new Thickness(Math.Clamp(at - Tail, 30, DesignWidth - 30 - 2 * Tail), -Metrics.Line, 0, 0);
    }

    /// <summary>
    /// Where the card goes for a click at <paramref name="click"/>: centred above it, kept inside the work area; below it when there is no room above.
    /// TailX (WPF units from the card's left edge) is null when the card is not above the click.
    /// </summary>
    public static (Point TopLeft, double? TailX) Place(Point click, Size card, Rect area)
    {
        double left = Math.Max(area.Left, Math.Min(click.X - card.Width / 2, area.Right - card.Width));
        double bottom = Math.Min(click.Y, area.Bottom);
        if (bottom - card.Height >= area.Top) return (new Point(left, bottom - card.Height), click.X - left);
        return (new Point(left, Math.Max(area.Top, Math.Min(click.Y, area.Bottom - card.Height))), null);
    }

    private static Button Row(TrayMenuItem item)
    {
        var grid = new Grid { Height = 66 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = Kit.Icon(item.Icon, 38);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(icon);
        var name = Kit.Text(item.Name, Metrics.Text);
        name.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(name, 1);
        grid.Children.Add(name);
        var chevron = Kit.Icon(Glyph.ChevronRight, 30);
        SetColumn(chevron, 2);
        grid.Children.Add(chevron);
        var button = new Button { Content = grid, Height = 70, Padding = new Thickness(24, 0, 18, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        button.SetResourceReference(FrameworkElement.StyleProperty, "Cc.Button.Secondary");
        // The shared button centres its content; a fixed width lets the row fill it.
        grid.Width = DesignWidth - 2 * 34 - 24 - 18;
        System.Windows.Automation.AutomationProperties.SetName(button, item.Name);
        button.Click += (_, _) => item.Click();
        return button;
    }
}

/// <summary>The borderless window that holds the menu card. It closes when anything else is clicked, on Esc, or after an entry was chosen.</summary>
internal sealed class TrayMenuWindow : Window
{
    private bool _closing;

    public TrayMenuWindow(ServiceCondition condition, string headline, string lastChecked, IReadOnlyList<TrayMenuItem> items)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Topmost = true;
        Title = "CC Canary";
        var card = new TrayMenuCard(condition, headline, lastChecked,
            [.. items.Select(i => i with { Click = () => { CloseOnce(); i.Click(); } })]);
        Content = card;
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => CloseOnce();
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) CloseOnce(); };
    }

    /// <summary>Shows the card at the mouse pointer.</summary>
    public void ShowAtPointer()
    {
        var pixels = System.Windows.Forms.Cursor.Position;
        Left = Top = -10000;   // shown once off the screen to learn the size and the screen's scale
        Show();
        var toUnits = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var (at, tail) = TrayMenuCard.Place(toUnits.Transform(new Point(pixels.X, pixels.Y)), new Size(ActualWidth, ActualHeight), SystemParameters.WorkArea);
        ((TrayMenuCard)Content).PointAt(tail / Metrics.Scale);
        (Left, Top) = (at.X, at.Y);
        Activate();
    }

    public void CloseOnce()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }
}
