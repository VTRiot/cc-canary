using System.Windows;
using CcCanary.Ui;

namespace CcCanary.Tray;

// What the tray's windows do in common. The look itself is in CcCanary.Ui.
internal static class UiKit
{
    public static void BringToFront(Window w)
    {
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Show();
        w.Activate();
        // Topmost for a moment, so a window opened from the tray really comes in front of other windows.
        w.Topmost = true;
        w.Topmost = false;
    }

    // A wrapping sentence that may shrink to nothing but keeps to one line, with the whole of it on hover (long paths).
    public static System.Windows.Controls.TextBlock OneLine(string text, double size, string colour = Keys.Text, bool bold = false)
    {
        var t = Kit.Text(text, size, colour, bold);
        t.TextWrapping = TextWrapping.NoWrap;
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        t.ToolTip = text;
        return t;
    }

    // Lets a row of buttons break into two lines instead of running out of the window.
    public static System.Windows.Controls.WrapPanel Wrap(IEnumerable<System.Windows.Controls.Button> buttons)
    {
        var panel = new System.Windows.Controls.WrapPanel();
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(0, 0, Metrics.ButtonGap, 8);
            b.Padding = new Thickness(28, 0, 28, 0);
            b.FontSize = 26;
            panel.Children.Add(b);
        }
        return panel;
    }
}
