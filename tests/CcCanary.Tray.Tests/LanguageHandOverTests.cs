using System.Runtime.InteropServices;
using System.Windows.Controls;
using CcCanary.Core.Confirm;
using CcCanary.Core.Language;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray.Tests;

// 1.6.0 stage 1b: what the tray starts carries the language, and the history's columns break lines by kind.
public class LanguageHandOverTests
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static string[] Split(string arguments)   // as the started exe gets them
    {
        var p = CommandLineToArgvW("x.exe " + arguments, out int n);
        try { return Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(p); }
    }

    [Theory]
    [InlineData(UiLanguage.Japanese, "ja")]
    [InlineData(UiLanguage.English, "en")]
    public void Everything_the_tray_starts_says_the_language(UiLanguage language, string code)
    {
        using var _ = Words.Use(language);
        string?[] all =
        [
            null, ConfirmLauncher.GuideArgument, ConfirmArgs.Terminate, ConfirmArgs.Unfreeze, ConfirmArgs.Password,
            ConfirmArgs.ForPlace(ConfirmMode.AddPlace, @"C:\My Data\"), ConfirmArgs.ForPlace(ConfirmMode.RemovePlace, @"D:\"),
            "照合の幅を変える 1000 2000 3000", "照合の幅を戻す",
        ];
        foreach (var arguments in all)
        {
            var info = ConfirmLauncher.StartInfo(@"C:\app\CcCanary.Window.exe", arguments);
            Assert.Equal("runas", info.Verb);
            var (said, rest) = LanguageChoice.TakeArgument(Split(info.Arguments));
            Assert.Equal(code, said);
            Assert.Equal(arguments is null ? [] : Split(arguments), rest);
        }
    }

    [Fact]
    public void The_history_breaks_its_long_lines_by_their_kind_not_their_words()
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                var day = new HistoryDay("12/31", 0, "a", ["b"], "c", 0) { MainKind = DayWords.NotShown, ExtraKinds = [DayWords.More], WatchedKind = DayWords.NotWatched };
                var carried = day with { Date = "12/30", MainKind = DayWords.Carried };
                var seen = new List<string>();
                void Walk(object o)
                {
                    if (o is TextBlock t) seen.Add(t.Text);
                    if (o is System.Windows.DependencyObject d) foreach (var c in System.Windows.LogicalTreeHelper.GetChildren(d)) Walk(c);
                }
                Walk(DayBars.Make([day, carried]));
                foreach (var s in new[] { "出して\nいません", "ほかにも\nあります", "見張りの\n記録なし", "前の検知\nの続き" }) Assert.Contains(s, seen);
            }
            catch (Exception e) { failed = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failed);
    }

    [Fact]
    public void The_history_columns_in_English_are_two_short_lines()
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var _ = Words.Use(UiLanguage.English);
                var day = new HistoryDay("12/31", 0, "a", ["b"], "c", 0) { MainKind = DayWords.NotShown, ExtraKinds = [DayWords.More], WatchedKind = DayWords.NotWatched };
                var carried = day with { Date = "12/30", MainKind = DayWords.Carried };
                var seen = new List<string>();
                void Walk(object o)
                {
                    if (o is TextBlock t) seen.Add(t.Text);
                    if (o is System.Windows.DependencyObject d) foreach (var c in System.Windows.LogicalTreeHelper.GetChildren(d)) Walk(c);
                }
                Walk(DayBars.Make([day, carried]));
                foreach (var s in new[] { "Not\nshown", "Plus\nmore", "No watch\nrecord", "Still\nongoing" }) Assert.Contains(s, seen);
            }
            catch (Exception e) { failed = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failed);
    }
}
