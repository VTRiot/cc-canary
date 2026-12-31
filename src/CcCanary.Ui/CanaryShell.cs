using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using CcCanary.Core.Language;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace CcCanary.Ui;

/// <summary>One entry of the left column. An entry with nowhere to go should not be listed.</summary>
public sealed record NavItem(Glyph Icon, string Name, Action? Click = null, bool Selected = false);

/// <summary>
/// The inside of a window: title bar with the smoke and the three buttons, left column, then
/// header (headline or steps) with the canary at the top right, body (takes the rest), footer (the large buttons).
/// It is an ordinary element, so it can be drawn to a picture without a window. <see cref="CanaryWindow"/> puts it in one.
/// </summary>
public sealed class CanaryShell : Border
{
    private readonly Border _frame = new() { BorderThickness = new Thickness(Metrics.Line), CornerRadius = new CornerRadius(Metrics.FrameRadius) };
    private readonly System.Windows.Controls.Image _smoke = Kit.Picture(Art.Smoke(CanaryTone.Normal), 70);
    private readonly Border _band = new() { Height = 7, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(14, 0, 14, 0) };
    private readonly TextBlock _title = Kit.Text("CC Canary", Metrics.TitleText, bold: true);
    private readonly TextBlock _version = Kit.Text(ProductVersion, Metrics.TitleText - 6, Keys.Muted);
    private readonly StackPanel _nav = new() { Margin = new Thickness(0, Metrics.NavTop, 0, 0) };
    private readonly Border _navColumn = new()
    {
        BorderThickness = new Thickness(0, 0, Metrics.Line, 0),
        CornerRadius = new CornerRadius(0, 0, 0, Metrics.FrameRadius - Metrics.Line),    // a Border does not clip its children
    };
    private readonly Border _header = new() { Margin = new Thickness(Metrics.HeaderIndent, 0, 0, Metrics.HeaderLift) };
    private readonly Border _corner = new() { Margin = new Thickness(Metrics.Gap, 6, Metrics.CanaryCornerRight - Metrics.SideMargin, 4), VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _headerRow = new() { MinHeight = Metrics.HeaderHeight };
    private readonly Border _body = new();
    private readonly Border _footer = new() { Margin = new Thickness(0, Metrics.Gap, 0, 0) };
    private CanaryTone _tone;
    private bool _bandShown;

    public event Action? MinimizeRequested;
    public event Action? MaximizeRequested;
    public event Action? CloseRequested;
    /// <summary>The colour set was changed (the window this stands in follows it).</summary>
    public event Action? ToneChanged;

    /// <summary>The version of the build (Directory.Build.props), without the "+commit" the SDK may add. Shown beside the name in the title bar.</summary>
    public static string ProductVersion { get; } =
        typeof(CanaryShell).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    /// <summary>The three buttons of the title bar, in order: minimize, maximize, close.</summary>
    public IReadOnlyList<Button> CaptionButtons { get; }

    public CanaryShell(CanaryTone tone = CanaryTone.Normal)
    {
        var title = new Grid { Height = Metrics.TitleBar };
        _smoke.VerticalAlignment = VerticalAlignment.Top;
        _smoke.HorizontalAlignment = HorizontalAlignment.Stretch;
        _smoke.Stretch = Stretch.Fill;
        _smoke.Height = Metrics.TitleBar;
        _smoke.IsHitTestVisible = false;
        title.Children.Add(_smoke);
        _band.SetResourceReference(BackgroundProperty, Keys.Band);
        title.Children.Add(_band);
        var name = Kit.Line(0, _title, _version);
        _version.Margin = new Thickness(14, 0, 0, 2);
        _version.VerticalAlignment = VerticalAlignment.Bottom;   // after Kit.Line, which centers text: the two stand on one line
        name.Margin = new Thickness(36, 0, 0, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.HorizontalAlignment = HorizontalAlignment.Left;
        title.Children.Add(name);
        CaptionButtons =
        [
            Caption(Glyph.Minimize, () => MinimizeRequested?.Invoke()),
            Caption(Glyph.Maximize, () => MaximizeRequested?.Invoke()),
            Caption(Glyph.Close, () => CloseRequested?.Invoke()),
        ];
        Relabel();
        var captions = Kit.Line(0, [.. CaptionButtons]);
        captions.HorizontalAlignment = HorizontalAlignment.Right;
        captions.VerticalAlignment = VerticalAlignment.Center;
        captions.Margin = new Thickness(0, 0, 8, 0);
        title.Children.Add(captions);
        var titleRule = new Border { BorderThickness = new Thickness(0, 0, 0, Metrics.Line), Child = title };
        titleRule.SetResourceReference(BorderBrushProperty, Keys.Line);

        _navColumn.Width = Metrics.NavWidth;
        _navColumn.Child = _nav;
        _navColumn.SetResourceReference(BackgroundProperty, Keys.Nav);
        _navColumn.SetResourceReference(BorderBrushProperty, Keys.Line);
        _navColumn.Visibility = Visibility.Collapsed;

        _headerRow.ColumnDefinitions.Add(new ColumnDefinition());
        _headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _headerRow.Children.Add(_header);
        Grid.SetColumn(_corner, 1);
        _headerRow.Children.Add(_corner);

        var content = new DockPanel { Margin = new Thickness(Metrics.SideMargin, 0, Metrics.SideMargin, Metrics.BottomMargin) };
        DockPanel.SetDock(_headerRow, Dock.Top);
        content.Children.Add(_headerRow);
        DockPanel.SetDock(_footer, Dock.Bottom);
        content.Children.Add(_footer);
        content.Children.Add(_body);

        var whole = new DockPanel();
        DockPanel.SetDock(titleRule, Dock.Top);
        whole.Children.Add(titleRule);
        DockPanel.SetDock(_navColumn, Dock.Left);
        whole.Children.Add(_navColumn);
        whole.Children.Add(content);
        _frame.Child = whole;
        _frame.SetResourceReference(BackgroundProperty, Keys.Ground);
        _frame.SetResourceReference(BorderBrushProperty, Keys.Line);
        _frame.LayoutTransform = new ScaleTransform(Metrics.Scale, Metrics.Scale);
        _frame.UseLayoutRounding = false;
        Child = _frame;

        _corner.Child = Kit.Canary(CanaryPose.Stand);
        Tone = tone;
    }

    public CanaryTone Tone
    {
        get => _tone;
        set
        {
            _tone = value;
            Theme.Apply(this, value);
            _smoke.Source = Art.Smoke(value);
            _band.Visibility = _bandShown ? Visibility.Visible : Visibility.Collapsed;
            ToneChanged?.Invoke();
        }
    }

    /// <summary>The plain yellow line at the top instead of the smoke (scenes 05 / 07 / 10, where the canary speaks).</summary>
    public bool ShowBand
    {
        get => _bandShown;
        set
        {
            _bandShown = value;
            _band.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            _smoke.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public string Title { get => _title.Text; set => _title.Text = value; }

    /// <summary>The version as the title bar shows it.</summary>
    public TextBlock VersionMark => _version;

    /// <summary>Design units to WPF units. Smaller only when the screen cannot hold the window.</summary>
    public double ContentScale
    {
        get => ((ScaleTransform)_frame.LayoutTransform).ScaleX;
        set => _frame.LayoutTransform = new ScaleTransform(value, value);
    }

    /// <summary>The headline or the step marks. Null together with a null <see cref="Corner"/> removes the whole top row.</summary>
    public UIElement? Header { get => _header.Child; set { _header.Child = value; FitHeader(); } }
    /// <summary>The top-right picture (a standing canary unless changed). Null: none.</summary>
    public UIElement? Corner { get => _corner.Child; set { _corner.Child = value; FitHeader(); } }
    public UIElement? Body { get => _body.Child; set => _body.Child = value; }
    /// <summary>The large buttons at the bottom left, e.g. Kit.Line(Metrics.ButtonGap, ...).</summary>
    public UIElement? Footer { get => _footer.Child; set { _footer.Child = value; _footer.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible; } }

    private void FitHeader()
    {
        bool empty = _header.Child is null && _corner.Child is null;
        _headerRow.MinHeight = empty ? 0 : Metrics.HeaderHeight;
        _headerRow.Margin = new Thickness(0, 0, 0, empty ? Metrics.SideMargin : 0);
    }

    /// <summary>The left column. An empty list removes the column.</summary>
    public void SetNavigation(params NavItem[] items)
    {
        _nav.Children.Clear();
        foreach (var item in items) _nav.Children.Add(NavButton(item));
        _navColumn.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The buttons of the left column, top to bottom.</summary>
    public IReadOnlyList<Button> NavigationButtons => [.. _nav.Children.OfType<Button>()];

    private static Button NavButton(NavItem item)
    {
        var content = new Grid { Width = Metrics.NavItemWidth, Height = Metrics.NavItemHeight };
        if (item.Selected)
        {
            var back = new Border { CornerRadius = new CornerRadius(12) };
            back.SetResourceReference(BackgroundProperty, Keys.NavSelected);
            content.Children.Add(back);
            var bar = new Border { Width = 6, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
            bar.SetResourceReference(BackgroundProperty, Keys.Accent);
            content.Children.Add(bar);
        }
        content.Children.Add(Kit.Icon(item.Icon, Metrics.NavIcon));
        var button = new Button { Content = content, ToolTip = item.Name, Margin = new Thickness(0, 0, 0, Metrics.NavGap), HorizontalAlignment = HorizontalAlignment.Center };
        button.SetResourceReference(StyleProperty, "Cc.Button.Flat");
        System.Windows.Automation.AutomationProperties.SetName(button, item.Name);
        if (item.Click is { } click) button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The names of the three buttons, in the language of now (also after it was changed).</summary>
    public void Relabel()
    {
        string[] names = [Words.T("最小化"), Words.T("最大化"), Words.T("閉じる")];
        for (int i = 0; i < names.Length; i++)
        {
            CaptionButtons[i].ToolTip = names[i];
            System.Windows.Automation.AutomationProperties.SetName(CaptionButtons[i], names[i]);
        }
    }

    private static Button Caption(Glyph glyph, Action click)
    {
        var button = new Button { Content = Kit.Icon(glyph, 24), Width = Metrics.CaptionButton, Height = 46 };
        button.SetResourceReference(StyleProperty, "Cc.Button.Flat");
        // inside the window's title area, where clicks would otherwise move the window
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        button.Click += (_, _) => click();
        return button;
    }
}
