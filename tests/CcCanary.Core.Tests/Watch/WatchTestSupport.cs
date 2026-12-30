using System.Diagnostics;

namespace CcCanary.Core.Tests.Watch;

/// <summary>Child processes the test starts itself (cmd.exe). Every one is ended at the end, and the test fails if one is still alive.</summary>
internal sealed class ChildSet : IDisposable
{
    private readonly List<Process> _procs = new();

    public Process Run(string cmdArguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c " + cmdArguments)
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

    public Process Delete(string path) => Run("del /f /q \"" + path + "\"");
    public Process Append(string path, string text) => Run("echo " + text + ">> \"" + path + "\"");
    public Process Overwrite(string path, string text) => Run("echo " + text + "> \"" + path + "\"");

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

    /// <summary>
    /// Waits for the ring the other process is to cause. A process that is over without one is a real miss, said as such; one that has neither rung nor ended gets a minute (on a loaded machine it can take more than 10 s to begin).
    /// </summary>
    public static void Rang(Func<bool> rang, Process other)
    {
        Until(() => rang() || other.HasExited, 60000);
        if (rang()) return;
        if (other.HasExited) Assert.True(Until(rang, 5000), "MISSED: the other process is over (exit " + other.ExitCode + ") and there was no ring");
        else Assert.Fail("no ring in 60 s and the other process is still there (it never got that far, or it waits on the lock and the ring was lost); its CPU time: " + other.TotalProcessorTime.TotalMilliseconds + " ms");
    }
}
