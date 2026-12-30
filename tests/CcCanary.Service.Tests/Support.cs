using System.Diagnostics;

namespace CcCanary.Service.Tests;

/// <summary>A scratch folder under the system temp folder. The test deletes only what it created itself.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cccanary_svc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Sub(string name)
    {
        string p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(p);
        return p;
    }

    public void Dispose()
    {
        // The delete runs on its own thread with a limit: when a test failed and its engine was (rightly) not disposed, the engine still holds the decoys and the folder, and a delete of such a folder can wait
        // for ever on Windows. A test that failed must end as a failure, not hang the run: the folder is then left in the temp directory (the next runs do not use it: the name is new each time).
        // The 15 s limit is the limit of THIS wait only, not of the delete: after it the delete can still start (the pool had no thread yet), go on, or stay stuck on its pool thread, and finish later or never; it then
        // overlaps the next tests only through the pool (they use other folders). A delete that fails for another reason must not replace the failure of the test body that is being disposed: the wait's exception is dropped.
        // One try is not enough: a virus scanner reading a file just written, or a last record line of an engine that is going down, makes it fail (313 folders with only the settings in them were found left).
        var del = Task.Run(() => Remove(Path, 14000));
        try { del.Wait(15000); } catch (AggregateException) { }
        if (Directory.Exists(Path)) Left.Add(Path);
    }

    private static readonly System.Collections.Concurrent.ConcurrentBag<string> Left = new();
    // The ones still held then (or written into again since) get one more try when the run ends: the engines are gone by then.
    static TempDir() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (string p in Left) Remove(p, 200); };

    private static void Remove(string path, int limitMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try { Directory.Delete(path, true); }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!Directory.Exists(path) || sw.ElapsedMilliseconds >= limitMs) return;
            Thread.Sleep(100);
        }
    }
}

/// <summary>Child processes the test starts itself (cmd.exe). Every one is ended at the end, and the test fails if one is still alive.</summary>
internal sealed class ChildSet : IDisposable
{
    private readonly List<Process> _procs = new();

    public Process Delete(string path)
    {
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c del /f /q \"" + path + "\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var p = Process.Start(psi)!;
        _procs.Add(p);
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    /// <summary>Opens the file for appending and writes nothing (cmd redirect of an empty file): breaks the lock like a writer does, leaves the file as it was.</summary>
    public Process Touch(string path)
    {
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c type nul >> \"" + path + "\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var p = Process.Start(psi)!;
        _procs.Add(p);
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    /// <summary>A harmless process that lives for a while (ping to the local machine, no window). Ended with the set.</summary>
    public Process Sleeper()
    {
        var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 120 127.0.0.1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var p = Process.Start(psi)!;
        _procs.Add(p);
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    public void Dispose()
    {
        foreach (var p in _procs)
        {
            try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { }
            p.WaitForExit(5000);
        }
        var alive = _procs.Where(p => !p.HasExited).Select(p => p.Id).ToList();
        foreach (var p in _procs) p.Dispose();
        Assert.True(alive.Count == 0, "child processes still alive: " + string.Join(",", alive));
    }
}

internal static class Wait
{
    public static bool Until(Func<bool> cond, int ms = 10000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
        return cond();
    }
}
