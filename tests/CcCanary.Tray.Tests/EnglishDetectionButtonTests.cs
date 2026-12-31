using System.Windows;
using System.Windows.Controls.Primitives;
using CcCanary.Core.Confirm;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using Button = System.Windows.Controls.Button;

namespace CcCanary.Tray.Tests;

// 1.6.0: what a button of the detection window does never depends on its words, also when the language changes under an open window.
// Nothing is shown and nothing is started (the window takes its launcher from here).
public class EnglishDetectionButtonTests
{
    private static void OnSta(Action body)
    {
        Exception? failed = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failed = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failed != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
    }

    private static IEnumerable<Button> Buttons(DependencyObject part) => part is Button b ? [b]
        : LogicalTreeHelper.GetChildren(part).OfType<DependencyObject>().SelectMany(Buttons);

    private static string[] Names(DetectionWindow w) => Buttons((DependencyObject)w.Shell.Footer!).Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();

    private static string?[] PressAll(IEnumerable<Button> buttons, List<string?> passed)
    {
        passed.Clear();
        foreach (var b in buttons) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return [.. passed];
    }

    private static readonly string[] English = ["End process (all targeted)", "False alarm: unfreeze", "More options"];
    private static readonly string?[] Arguments = [ConfirmArgs.Terminate, ConfirmArgs.Unfreeze, null];

    private static DetectionViewModel View() => DetectionViewModel.From(
        new DetectionFacts(1, 1, DateTimeOffset.UnixEpoch, default, DateTimeOffset.UnixEpoch, null, null, []), TimeZoneInfo.Utc);

    [Theory]
    [InlineData(UiLanguage.Japanese, UiLanguage.English)]
    [InlineData(UiLanguage.English, UiLanguage.Japanese)]
    public void Each_button_keeps_its_operation_when_the_language_changes(UiLanguage first, UiLanguage second) => OnSta(() =>
    {
        var passed = new List<string?>();
        using var outer = Words.Use(first);
        var w = new DetectionWindow { Launch = a => { passed.Add(a); return null; } };
        var vm = View();
        w.Update(vm);
        var before = Buttons((DependencyObject)w.Shell.Footer!).ToList();
        if (first == UiLanguage.English) Assert.Equal(English, Names(w));
        Assert.Equal(Arguments, PressAll(before, passed));

        using var inner = Words.Use(second);
        Assert.Equal(Arguments, PressAll(before, passed));   // the old buttons, pressed after the change
        w.Update(vm);                                       // the same view, made before the change
        if (second == UiLanguage.English) Assert.Equal(English, Names(w));
        else Assert.Equal([DetectionViewModel.TerminateButton, DetectionViewModel.UnfreezeButton, DetectionViewModel.ConfirmButton], Names(w));
        Assert.Equal(Arguments, PressAll(Buttons((DependencyObject)w.Shell.Footer!).ToList(), passed));
    });
}
