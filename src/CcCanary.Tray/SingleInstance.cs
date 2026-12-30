using CcCanary.Core.Ipc;

namespace CcCanary.Tray;

/// <summary>
/// One tray per logon session. The first one holds a named handle; a second one finds it, asks the first to show its status window, and ends.
/// The wait for that request ends when this object is disposed (or with the process).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle show) { _mutex = mutex; _show = show; }

    /// <summary>The name for a pipe. A hand check on another pipe neither blocks nor wakes the installed tray.</summary>
    public static string NameFor(string pipe) =>
        @"Local\CcCanary.Tray" + (pipe == IpcProtocol.DefaultPipeName ? "" : "." + pipe.Replace('\\', '_'));

    /// <summary>Null when a tray of this name is already running; it has then been asked to show itself.</summary>
    public static SingleInstance? TryStart(string name) => TryStart(name, out _);

    /// <param name="asked">False when a tray is running but could not be asked (it runs with more privilege).</param>
    public static SingleInstance? TryStart(string name, out bool asked)
    {
        asked = true;
        // Only the existence of the named mutex counts (it is never owned), so it does not matter which thread disposes it.
        try
        {
            var mutex = new Mutex(false, name, out bool first);
            var show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".show");
            if (first) return new SingleInstance(mutex, show);
            show.Set();
            show.Dispose();
            mutex.Dispose();
            return null;
        }
        // The first one runs with more privilege than this one (an installer started it): it is there, it just cannot be asked.
        catch (UnauthorizedAccessException)
        {
            asked = false;
            return null;
        }
    }

    /// <summary>Calls <paramref name="onShow"/> (on a pool thread) each time a second tray was started.</summary>
    public void Listen(Action onShow) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        _mutex.Dispose();
    }
}
