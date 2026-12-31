using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CcCanary.Core.Decoys;
using CcCanary.Ui;

namespace CcCanary.Tray.Tests;

/// <summary>
/// 1.6.0: how a screen is drawn to a picture and read in English, without ever being shown.
/// A picture goes to CCC_UI_SHOTS (or %TEMP%\ccc-ui-shots) as "en_name.png", beside the Japanese ones.
/// </summary>
internal static class EnglishScreens
{
    public static string Folder => Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots");

    private static string PathOf(string name) => Path.Combine(Folder, "en_" + name + ".png");

    /// <summary>A screen of the tray: draws it, then every word of it (also the left column, the title bar, hover texts and the window's title).</summary>
    public static List<string> Draw(PageView page, string name)
    {
        Offscreen.SaveShell(page.Shell, PathOf(name));
        return [page.Title, .. Said(page.Shell)];
    }

    /// <summary>A card (the tray menu, the detection card): drawn at the size it asks for.</summary>
    public static List<string> Draw(FrameworkElement card, double width, string name)
    {
        card.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        var size = card.DesiredSize;
        Offscreen.SavePng(card, size.Width, size.Height, PathOf(name));
        return Said(card);
    }

    // Both trees: the logical one has what is folded away, the visual one has what the templates make.
    public static List<string> Said(DependencyObject root)
    {
        var found = new List<string>();
        var seen = new HashSet<DependencyObject>();
        void Walk(DependencyObject o)
        {
            if (!seen.Add(o)) return;
            void Take(object? said) { if (said is string { Length: > 0 } s) found.Add(s); }
            if (o is TextBlock text) Take(text.Text);
            if (o is System.Windows.Controls.TextBox box) Take(box.Text);
            if (o is ContentControl control) Take(control.Content);
            if (o is FrameworkElement element) Take(element.ToolTip);
            Take(System.Windows.Automation.AutomationProperties.GetName(o));
            foreach (var child in LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>()) Walk(child);
            if (o is Visual)
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) Walk(VisualTreeHelper.GetChild(o, i));
        }
        Walk(root);
        return found;
    }

    /// <summary>
    /// No Japanese in any of these words. The exceptions are the name of a decoy, which has a full width letter whatever the language,
    /// and the Japanese language's own name on the button that chooses it (that whole text only).
    /// </summary>
    public static void AssertNoJapanese(IEnumerable<string> words)
    {
        var japanese = words.Where(w => w != DetailSettingsWindow.JapaneseButton && w.Replace(DecoyPlan.TailName, "").Any(c => (int)c is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF)).Distinct().ToList();
        Assert.True(japanese.Count == 0, "Japanese on an English screen: " + string.Join(" | ", japanese));
    }

    public static void OnSta(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body();
            }
            catch (Exception e) { failed = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
    }

    public static void Wait(Task task)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!task.IsCompleted && DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
        Assert.True(task.IsCompleted, "did not end");
        task.GetAwaiter().GetResult();
    }
}
