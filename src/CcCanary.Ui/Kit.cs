using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using TextBox = System.Windows.Controls.TextBox;

namespace CcCanary.Ui;

public enum BubbleTail { Left, Bottom }

/// <summary>
/// The parts of the pictures. Sizes are design units (see <see cref="Metrics"/>); colours are names from <see cref="Keys"/>,
/// looked up where the part stands, so a part is right in both colour sets.
/// </summary>
public static class Kit
{
    public static TextBlock Text(string text, double size = Metrics.Text, string colour = Keys.Text, bool bold = false, Thickness margin = default)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            Margin = margin,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, colour);
        return t;
    }

    /// <summary>A line icon. Without a colour it takes the colour of the text around it (white on the orange button).</summary>
    public static FrameworkElement Icon(Glyph glyph, double size = 40, string? colour = null)
    {
        var path = new Path
        {
            Data = Geometry.Parse(GlyphPaths.Of(glyph)),
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        };
        if (colour != null) path.SetResourceReference(Shape.StrokeProperty, colour);
        else path.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding { Path = new PropertyPath(TextElement.ForegroundProperty), RelativeSource = RelativeSource.Self });
        var grid = new Canvas { Width = GlyphPaths.Grid, Height = GlyphPaths.Grid };
        grid.Children.Add(path);
        return new Viewbox { Width = size, Height = size, Child = grid, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>Children under each other with the same space between them.</summary>
    public static StackPanel Column(double gap, params UIElement?[] children) => Stack(Orientation.Vertical, gap, children);

    /// <summary>Children side by side with the same space between them.</summary>
    public static StackPanel Line(double gap, params UIElement?[] children) => Stack(Orientation.Horizontal, gap, children);

    private static StackPanel Stack(Orientation way, double gap, UIElement?[] children)
    {
        var panel = new StackPanel { Orientation = way };
        foreach (var child in children)
        {
            if (child is null) continue;           // a part with nothing to show is left out and the rest closes up
            if (way == Orientation.Horizontal && child is TextBlock words) words.VerticalAlignment = VerticalAlignment.Center;
            if (child is FrameworkElement f && panel.Children.Count > 0)
            {
                var m = f.Margin;
                f.Margin = way == Orientation.Vertical ? new Thickness(m.Left, m.Top + gap, m.Right, m.Bottom) : new Thickness(m.Left + gap, m.Top, m.Right, m.Bottom);
            }
            panel.Children.Add(child);
        }
        return panel;
    }

    public static Border Card(UIElement child, Thickness? padding = null)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(Metrics.CardRadius),
            BorderThickness = new Thickness(Metrics.Line),
            Padding = padding ?? new Thickness(28, 20, 28, 20),
            Child = child,
        };
        card.SetResourceReference(Border.BackgroundProperty, Keys.Card);
        card.SetResourceReference(Border.BorderBrushProperty, Keys.CardLine);
        return card;
    }

    /// <summary>A card with an icon and a title, and the content indented under the title (scene 03).</summary>
    public static Border Section(Glyph icon, string title, UIElement body)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var i = Icon(icon, 40);
        i.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(i);
        var head = Text(title, Metrics.TitleText, bold: true);
        Grid.SetColumn(head, 1);
        grid.Children.Add(head);
        var holder = new Border { Child = body, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetColumn(holder, 1);
        Grid.SetRow(holder, 1);
        grid.Children.Add(holder);
        return Card(grid);
    }

    /// <summary>A line in a card: an icon and a sentence that wraps (scene 06).</summary>
    public static Grid IconLine(Glyph icon, string text, double size = Metrics.Text, string? iconColour = null, double iconSize = 38)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(iconSize + 30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var i = Icon(icon, iconSize, iconColour);
        i.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(i);
        var t = Text(text, size);
        t.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(t, 1);
        grid.Children.Add(t);
        return grid;
    }

    public static Button PrimaryButton(string text, Glyph? icon = null, Action? click = null) => MakeButton("Cc.Button.Primary", text, icon, click);

    public static Button SecondaryButton(string text, Glyph? icon = null, Action? click = null) => MakeButton("Cc.Button.Secondary", text, icon, click);

    /// <summary>Red: ends the opponents (the answer that cannot be taken back).</summary>
    public static Button EndButton(string text, Action? click = null) => MakeButton("Cc.Button.End", text, null, click);

    /// <summary>Cyan: a false alarm, the freeze is taken off.</summary>
    public static Button LetGoButton(string text, Action? click = null) => MakeButton("Cc.Button.LetGo", text, null, click);

    /// <summary>The small grey button of a table row.</summary>
    public static Button SmallButton(string text, Action? click = null)
    {
        var b = MakeButton("Cc.Button.Secondary", text, null, click);
        b.Height = 46;
        b.FontSize = Metrics.SmallText;
        b.FontWeight = FontWeights.Normal;
        b.Padding = new Thickness(22, 0, 22, 0);
        return b;
    }

    // The button's words stay readable to code and screen readers through AutomationProperties.Name when an icon makes the content a panel.
    private static Button MakeButton(string style, string text, Glyph? icon, Action? click)
    {
        var b = new Button { Content = icon is { } g ? Line(20, Icon(g, 40), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }) : text };
        b.SetResourceReference(FrameworkElement.StyleProperty, style);
        System.Windows.Automation.AutomationProperties.SetName(b, text);
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    public static TextBox TextField(string text = "")
    {
        var box = new TextBox { Text = text };
        box.SetResourceReference(FrameworkElement.StyleProperty, "Cc.TextBox");
        return box;
    }

    /// <summary>A password field. There is no way to show what was typed; call Clear() when done with it.</summary>
    public static PasswordBox SecretField()
    {
        var box = new PasswordBox();
        box.SetResourceReference(FrameworkElement.StyleProperty, "Cc.PasswordBox");
        return box;
    }

    public static CheckBox Check(string text, double size = Metrics.Text)
    {
        var c = new CheckBox { Content = text, FontSize = size };
        c.SetResourceReference(FrameworkElement.StyleProperty, "Cc.CheckBox");
        return c;
    }

    /// <summary>A small framed count or label with an icon (scene 01: 見張れている 6).</summary>
    public static Border Chip(Glyph icon, string iconColour, string text)
    {
        var chip = new Border
        {
            CornerRadius = new CornerRadius(Metrics.FieldRadius),
            BorderThickness = new Thickness(Metrics.Line),
            Padding = new Thickness(14, 7, 16, 7),
            Child = Line(10, Icon(icon, 30, iconColour), Text(text, Metrics.SmallText)),
        };
        chip.SetResourceReference(Border.BackgroundProperty, Keys.Button);
        chip.SetResourceReference(Border.BorderBrushProperty, Keys.ButtonLine);
        return chip;
    }

    /// <summary>
    /// The large heading of a scene: icon, title with the orange line under it, and (when given) lines of facts beside it.
    /// </summary>
    public static Viewbox Headline(Glyph icon, string title, string iconColour = Keys.Accent, params (Glyph Icon, string Text)[] facts)
    {
        var words = Text(title, Metrics.HeadlineText, bold: true);
        words.TextWrapping = TextWrapping.NoWrap;
        var under = new Border { Height = 9, CornerRadius = new CornerRadius(4.5), Margin = new Thickness(0, 4, 0, 0) };
        under.SetResourceReference(Border.BackgroundProperty, Keys.Accent);
        var titled = Column(0, words, under);
        var mark = Icon(icon, 90, iconColour);
        var row = Line(24, mark, titled);
        if (facts.Length > 0)
        {
            var bar = new Border { Width = 2, Height = 96, VerticalAlignment = VerticalAlignment.Center };
            bar.SetResourceReference(Border.BackgroundProperty, Keys.CardLine);
            bar.Margin = new Thickness(20, 0, 0, 0);
            row.Children.Add(bar);
            var list = Column(10, [.. facts.Select(f => (UIElement)Line(22, Icon(f.Icon, 38), Text(f.Text, Metrics.FactText)))]);
            list.Margin = new Thickness(20, 0, 0, 0);
            list.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(list);
        }
        // a long title or long facts shrink instead of running under the canary
        return new Viewbox { Child = row, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>The step marks of the first-run scene: circles joined by lines, the current one orange.</summary>
    public static Grid Steps(int current, params (Glyph Icon, string Label)[] steps)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < steps.Length; i++)
        {
            if (i > 0)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 150 });
                var join = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(-30, Metrics.StepCircle / 2 - 1, -30, 0) };
                join.SetResourceReference(Border.BackgroundProperty, Keys.FieldLine);
                Grid.SetColumn(join, grid.ColumnDefinitions.Count - 1);
                grid.Children.Add(join);
            }
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Metrics.StepWidth) });
            bool here = i == current;
            var circle = new Border
            {
                Width = Metrics.StepCircle,
                Height = Metrics.StepCircle,
                CornerRadius = new CornerRadius(Metrics.StepCircle / 2),
                BorderThickness = new Thickness(2),
                Child = Icon(steps[i].Icon, 38),
            };
            circle.SetResourceReference(Border.BackgroundProperty, here ? Keys.Accent : Keys.Card);
            circle.SetResourceReference(Border.BorderBrushProperty, here ? Keys.Accent : Keys.FieldLine);
            var label = Text(steps[i].Label, Metrics.TitleText - 2, here ? Keys.Accent : Keys.Text, bold: true);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            var under = new Border { Height = 9, Width = 120, CornerRadius = new CornerRadius(4.5), Opacity = here ? 1 : 0 };
            under.SetResourceReference(Border.BackgroundProperty, Keys.Accent);
            var item = Column(6, circle, label, under);
            Grid.SetColumn(item, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(item);
        }
        return grid;
    }

    /// <summary>
    /// A table in a card: a header line and rows parted by thin lines. Give it a row of the screen (it scrolls inside).
    /// Cells are any element; a null cell stays empty.
    /// </summary>
    public static Border Table(GridLength[] columns, string[] headers, IEnumerable<UIElement?[]> rows)
    {
        var head = TableLine(columns, [.. headers.Select(h => (UIElement?)Text(h, Metrics.SmallText + 1, bold: true))], Metrics.TableHeadHeight, separators: false);
        var body = new StackPanel();
        foreach (var cells in rows)
        {
            var rule = new Border { BorderThickness = new Thickness(0, Metrics.Line, 0, 0), Child = TableLine(columns, cells, Metrics.TableRowHeight, separators: true) };
            rule.SetResourceReference(Border.BorderBrushProperty, Keys.CardLine);
            body.Children.Add(rule);
        }
        var dock = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        dock.Children.Add(Scroll(body));
        return Card(dock, new Thickness(16, 0, 16, 10));
    }

    private static Grid TableLine(GridLength[] columns, UIElement?[] cells, double height, bool separators)
    {
        var line = new Grid { MinHeight = height };
        for (int i = 0; i < columns.Length; i++)
        {
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = columns[i] });
            if (separators && i > 0)
            {
                var bar = new Border { Width = Metrics.Line, Height = height - 26, HorizontalAlignment = HorizontalAlignment.Left };
                bar.SetResourceReference(Border.BackgroundProperty, Keys.CardLine);
                Grid.SetColumn(bar, i);
                line.Children.Add(bar);
            }
            if (i >= cells.Length || cells[i] is not { } cell) continue;
            var holder = new Border { Child = cell, Padding = new Thickness(18, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(holder, i);
            line.Children.Add(holder);
        }
        return line;
    }

    /// <summary>A vertical scroll area with the dark thin bar.</summary>
    public static ScrollViewer Scroll(UIElement child) => new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Focusable = false,
        Content = child,
    };

    /// <summary>The ring beside "n／256": <paramref name="fraction"/> 1 is the whole circle.</summary>
    public static FrameworkElement Ring(double fraction, double size = 44, string colour = Keys.Accent)
    {
        const double stroke = 7;
        double r = (size - stroke) / 2, c = size / 2;
        var grid = new Grid { Width = size, Height = size };
        var track = new Ellipse { StrokeThickness = stroke };
        track.SetResourceReference(Shape.StrokeProperty, Keys.CardLine);
        grid.Children.Add(track);
        if (fraction >= 1)
        {
            var full = new Ellipse { StrokeThickness = stroke };
            full.SetResourceReference(Shape.StrokeProperty, colour);
            grid.Children.Add(full);
        }
        else if (fraction > 0)
        {
            double a = 2 * Math.PI * fraction;
            var figure = new PathFigure { StartPoint = new Point(c, c - r) };
            figure.Segments.Add(new ArcSegment(new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true));
            var arc = new Path { StrokeThickness = stroke, Data = new PathGeometry([figure]) };
            arc.SetResourceReference(Shape.StrokeProperty, colour);
            grid.Children.Add(arc);
        }
        return grid;
    }

    public static Image Picture(ImageSource source, double height)
    {
        var image = new Image { Source = source, Height = height, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    public static Image Canary(CanaryPose pose, double height = Metrics.CanaryCorner) => Picture(Art.Canary(pose), height);

    /// <summary>The canary of the warning scenes, with the red and yellow smoke beside it.</summary>
    public static Grid WarningCanary(CanaryPose pose, double height)
    {
        var grid = new Grid();
        grid.Children.Add(Picture(Art.Wisps, height));
        var bird = Canary(pose, height);
        bird.Margin = new Thickness(height * 0.1, 0, height * 0.1, 0);
        grid.Children.Add(bird);
        return grid;
    }

    /// <summary>What the canary says: the one most important sentence of a warning scene.</summary>
    public static Grid Bubble(string text, BubbleTail tail = BubbleTail.Left)
    {
        var words = Text(text, Metrics.BubbleText, Keys.BubbleText, bold: true);
        words.VerticalAlignment = VerticalAlignment.Center;
        var body = new Border { CornerRadius = new CornerRadius(40), Padding = new Thickness(40, 30, 36, 30), Child = words, MinHeight = 140 };
        body.SetResourceReference(Border.BackgroundProperty, Keys.Bubble);
        var point = new Path { Data = Geometry.Parse(tail == BubbleTail.Left ? "M42,0 L0,22 C16,22 30,28 42,40 Z" : "M0,0 H44 C30,14 18,30 8,46 C12,28 8,12 0,0 Z") };
        point.SetResourceReference(Shape.FillProperty, Keys.Bubble);
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (tail == BubbleTail.Left)
        {
            body.Margin = new Thickness(40, 0, 0, 0);
            point.HorizontalAlignment = HorizontalAlignment.Left;
            point.VerticalAlignment = VerticalAlignment.Center;
        }
        else
        {
            body.Margin = new Thickness(0, 0, 0, 44);
            point.HorizontalAlignment = HorizontalAlignment.Center;
            point.VerticalAlignment = VerticalAlignment.Bottom;
        }
        grid.Children.Add(body);
        grid.Children.Add(point);
        return grid;
    }
}
