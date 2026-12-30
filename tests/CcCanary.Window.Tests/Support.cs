using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CcCanary.Core.Ipc;

namespace CcCanary.Setup.Tests;

// No window is ever shown here and no pipe of the product is used: every pipe name is made for the test.
internal static class Ui
{
    /// <summary>Runs on an STA thread with a dispatcher, so that awaited work comes back to it.</summary>
    public static void Sta(Action body)
    {
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { body(); }
            catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    public static void Until(Func<bool> done, string what, int seconds = 30)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < end, "waited too long for: " + what);
            Pump();
            Thread.Sleep(5);
        }
        Pump();
    }

    public static IEnumerable<T> All<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) yield break;
        if (root is T hit) yield return hit;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var found in All<T>(child))
                yield return found;
    }

    public static string NameOf(Button b) => AutomationProperties.GetName(b) is { Length: > 0 } n ? n : b.Content as string ?? "";

    public static Button Find(DependencyObject root, string name) => All<Button>(root).Single(b => NameOf(b) == name);

    public static void Click(DependencyObject root, string name)
    {
        var button = Find(root, name);
        Assert.True(button.IsEnabled, "not pressable: " + name);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    public static string Words(DependencyObject root) => string.Join("\n", All<TextBlock>(root).Select(t => t.Text));
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cccanary_win_" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(string name) => Directory.CreateDirectory(System.IO.Path.Combine(Path, name)).FullName;

    // only the folder this test made
    public void Dispose()
    {
        var delete = Task.Run(() => { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } });
        try { delete.Wait(15000); } catch (AggregateException) { }
    }
}

internal static class Names
{
    public static string Pipe() => "CcCanaryWindowTest." + Guid.NewGuid().ToString("N");
}
