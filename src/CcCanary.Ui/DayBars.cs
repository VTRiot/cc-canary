using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CcCanary.Core.Tray;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Ui;

/// <summary>
/// 1.4: one column per day, in two tiers: the records (a bar and its number, or words) and below it the band of the watched time.
/// Everything is also written as words, so nothing hangs on the colour. No number is drawn over a day without a record, and there is no axis.
/// </summary>
public static class DayBars
{
    private const double BarRoom = 92, BandHeight = 14;

    public static FrameworkElement Make(IReadOnlyList<HistoryDay> days)
    {
        var grid = new UniformGrid { Rows = 1, Columns = days.Count };
        int most = Math.Max(1, days.Max(d => d.Count));
        double room = days.Any(d => d.Extra.Count > 0) ? 62 : 0;   // the same on every day, so the dates and the bands stay level
        foreach (var day in days) grid.Children.Add(Column(day, most, room));
        return grid;
    }

    private static UIElement Column(HistoryDay day, int most, double extraRoom)
    {
        var upper = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        upper.Children.Add(Words(day.Main, day.MainKind, day.Count > 0 ? Metrics.SmallText + 2 : Metrics.SmallText - 5, day.Count > 0 ? Keys.Text : Keys.Muted, day.Count > 0));
        if (day.Count > 0)
        {
            var bar = new Border
            {
                Height = Math.Max(10, (BarRoom - 42) * day.Count / most),
                Width = 40,
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 2, 0, 0),
            };
            bar.SetResourceReference(Border.BackgroundProperty, Keys.Accent);
            bar.SetResourceReference(Border.BorderBrushProperty, Keys.Text);
            upper.Children.Add(bar);
        }
        var baseline = new Border { BorderThickness = new Thickness(0, 0, 0, 2), MinHeight = BarRoom, Child = upper };
        baseline.SetResourceReference(Border.BorderBrushProperty, Keys.FieldLine);

        var extra = new StackPanel { MinHeight = extraRoom, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (line, kind) in day.Extra.Zip(day.ExtraKinds)) extra.Children.Add(Words(line, kind, Metrics.SmallText - 6, Keys.Caution, false));

        var column = new StackPanel { Margin = new Thickness(3, 0, 3, 0) };
        column.Children.Add(baseline);
        column.Children.Add(Words(day.Date, DayWords.Other, Metrics.SmallText - 3, Keys.Text, false));
        column.Children.Add(extra);
        if (day.Watched is { } watched)
        {
            // an outlined track, filled by the share of the day
            var parts = new Grid();
            parts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(day.WatchedShare, GridUnitType.Star) });
            parts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - day.WatchedShare, GridUnitType.Star) });
            var fill = new Border();
            fill.SetResourceReference(Border.BackgroundProperty, Keys.Text);
            if (day.WatchedShare > 0) parts.Children.Add(fill);
            var track = new Border { Height = BandHeight, BorderThickness = new Thickness(1.5), Child = parts };
            track.SetResourceReference(Border.BorderBrushProperty, Keys.FieldLine);
            column.Children.Add(track);
            column.Children.Add(Words(watched, day.WatchedKind, Metrics.SmallText - 5, day.WatchedShare > 0 ? Keys.Text : Keys.Muted, false));
        }
        return column;
    }

    private static TextBlock Words(string text, DayWords kind, double size, string colour, bool bold)
    {
        // a column is narrow: these break between words, not in the middle of one
        var t = Kit.Text(kind switch
        {
            DayWords.NotShown => CcCanary.Core.Language.Words.T("出して\nいません"),
            DayWords.More => CcCanary.Core.Language.Words.T("ほかにも\nあります"),
            DayWords.NotWatched => CcCanary.Core.Language.Words.T("見張りの\n記録なし"),
            DayWords.Carried => CcCanary.Core.Language.Words.T("前の検知\nの続き"),
            _ => text,
        }, size, colour, bold);
        t.TextAlignment = TextAlignment.Center;
        t.HorizontalAlignment = HorizontalAlignment.Center;
        return t;
    }
}
