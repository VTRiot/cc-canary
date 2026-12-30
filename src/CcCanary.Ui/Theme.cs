using System.Windows;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;

namespace CcCanary.Ui;

/// <summary>The two colour sets: everyday (charcoal) and warning (dark red).</summary>
public enum CanaryTone { Normal, Alert }

/// <summary>Names of the colours. Parts look them up by name, so the same part takes the colours of the frame it stands in.</summary>
public static class Keys
{
    public const string Ground = "Cc.Ground";
    public const string Nav = "Cc.Nav";
    public const string NavSelected = "Cc.NavSelected";
    public const string Line = "Cc.Line";
    public const string Card = "Cc.Card";
    public const string CardLine = "Cc.CardLine";
    public const string Button = "Cc.Button";
    public const string ButtonLine = "Cc.ButtonLine";
    public const string Primary = "Cc.Primary";
    public const string Field = "Cc.Field";
    public const string FieldLine = "Cc.FieldLine";
    public const string Text = "Cc.Text";
    public const string Muted = "Cc.Muted";
    public const string Accent = "Cc.Accent";
    public const string Good = "Cc.Good";
    public const string Caution = "Cc.Caution";
    public const string Danger = "Cc.Danger";
    public const string Band = "Cc.Band";
    public const string Bubble = "Cc.Bubble";
    public const string BubbleText = "Cc.BubbleText";
}

public static class Theme
{
    public static readonly FontFamily Font = new("Noto Sans JP, Yu Gothic UI, Meiryo UI, Segoe UI");

    // name, everyday, warning (sampled from design/gui/v3 01 / 06 / 07 and v4 03)
    private static readonly (string Key, string Normal, string Alert)[] Colours =
    [
        (Keys.Ground, "#1E1E1C", "#3D0508"),
        (Keys.Nav, "#1B1B19", "#330407"),
        (Keys.NavSelected, "#512F1E", "#6A200E"),
        (Keys.Line, "#3C3C3A", "#5C2A29"),
        (Keys.Card, "#2D2C29", "#4A1718"),
        (Keys.CardLine, "#454542", "#733634"),
        (Keys.Button, "#32312E", "#4E1E1D"),
        (Keys.ButtonLine, "#4C4B48", "#7A403B"),
        (Keys.Field, "#252522", "#350A0C"),
        (Keys.FieldLine, "#8A8988", "#A87A72"),
        (Keys.Text, "#F5EFE4", "#F8ECE2"),
        (Keys.Muted, "#B9B5AC", "#D9B9B0"),
        (Keys.Accent, "#F6682B", "#F4601F"),
        (Keys.Good, "#9AE363", "#9AE363"),
        (Keys.Caution, "#FFC928", "#FFD21A"),
        (Keys.Danger, "#F0533D", "#FF6A4D"),
        (Keys.Band, "#FCD304", "#FCD304"),
        (Keys.Bubble, "#F8E6D3", "#F8E6D3"),
        (Keys.BubbleText, "#2A130D", "#2A130D"),
    ];

    public static SolidColorBrush Solid(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    /// <summary>The brush of a name in one colour set (for drawing outside a frame).</summary>
    public static Brush BrushOf(string key, CanaryTone tone)
    {
        if (key == Keys.Primary)
        {
            var g = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#F06529"), (Color)ColorConverter.ConvertFromString("#E05023"), new Point(0, 0), new Point(0, 1));
            g.Freeze();
            return g;
        }
        var c = Colours.Single(x => x.Key == key);
        return Solid(tone == CanaryTone.Alert ? c.Alert : c.Normal);
    }

    /// <summary>
    /// Puts the colours, the font and the control styles on <paramref name="root"/>. CanaryShell does this for itself;
    /// call it only for something shown outside a shell (a tray menu, a notification card).
    /// Calling it again with the other tone recolours everything under it.
    /// </summary>
    public static void Apply(FrameworkElement root, CanaryTone tone)
    {
        if (!root.Resources.Contains(Keys.Text))
        {
            root.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(Styles.Xaml));
        }
        foreach (var c in Colours) root.Resources[c.Key] = BrushOf(c.Key, tone);
        root.Resources[Keys.Primary] = BrushOf(Keys.Primary, tone);
        root.SetResourceReference(TextElement.ForegroundProperty, Keys.Text);
        root.SetValue(TextElement.FontFamilyProperty, Font);
        root.SetValue(TextElement.FontSizeProperty, Metrics.Text);
    }
}
