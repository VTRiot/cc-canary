using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CcCanary.Core.Language;
using CcCanary.Ui;

namespace CcCanary.Setup;

/// <summary>Parts only these windows need.</summary>
internal static class Parts
{
    /// <summary>Says that something is going on (the window stays alive meanwhile).</summary>
    public static FrameworkElement Working(string words)
    {
        var bar = new ProgressBar { IsIndeterminate = true, Height = 10, Width = 320, BorderThickness = new Thickness(0) };
        bar.SetResourceReference(Control.ForegroundProperty, Keys.Accent);
        bar.SetResourceReference(Control.BackgroundProperty, Keys.CardLine);
        var line = Kit.Line(24, Kit.Text(words), bar);
        AutomationProperties.SetName(line, words);
        return line;
    }

    /// <summary>The paper bag of the pictures, marked as a decoy.</summary>
    public static FrameworkElement DecoyBag(double height)
    {
        var paper = Theme.Solid("#F8ECDC");
        var shade = Theme.Solid("#D9C3A6");
        var red = Theme.Solid("#D63A1E");
        var canvas = new Canvas { Width = 150, Height = 160 };
        canvas.Children.Add(new Path { Fill = shade, Data = Geometry.Parse("M36,6 H106 L104,30 H36 Z M122,22 L140,150 L122,154 Z") });
        canvas.Children.Add(new Path { Fill = paper, Data = Geometry.Parse("M18,22 H122 L132,154 H6 Z") });
        var ring = new Ellipse { Width = 88, Height = 88, Stroke = red, StrokeThickness = 6 };
        Canvas.SetLeft(ring, 25);
        Canvas.SetTop(ring, 46);
        canvas.Children.Add(ring);
        var said = Words.T("おとり");
        // a longer word than the Japanese one is set smaller, to stay inside the ring
        var word = new TextBlock { Text = said, FontSize = said.Length > 3 ? 22 : 27, FontWeight = FontWeights.Black, Foreground = red, Width = 88, TextAlignment = TextAlignment.Center };
        Canvas.SetLeft(word, 25);
        Canvas.SetTop(word, 72);
        canvas.Children.Add(word);
        return new Viewbox { Child = canvas, Height = height, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>
    /// The buttons of a question that has just appeared cannot be pressed for a short while, so that a key or a click meant for
    /// what was there before does not answer it (the black window throws away what was typed before the question).
    /// </summary>
    public static void Arm(TimeSpan delay, Action ready)
    {
        if (delay <= TimeSpan.Zero) { ready(); return; }
        var timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) => { timer.Stop(); ready(); };
        timer.Start();
    }
}
