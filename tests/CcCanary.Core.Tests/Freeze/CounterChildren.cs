using System.Diagnostics;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Decoys;

namespace CcCanary.Core.Tests.Freeze;

/// <summary>
/// Starts the test's own child processes (a counter that keeps appending to a temp file, and a grandchild it starts on request) and guarantees they are gone when the test ends.
/// The test touches nothing but what it starts here: no process is found by name or PID search.
/// </summary>
internal sealed class CounterChildren : IDisposable
{
    private const string Script = @"
param([string]$Out, [string]$GoFile, [string]$GrandOut)
$started = $false
while ($true) {
  Add-Content -LiteralPath $Out -Value 'x'
  if ($GoFile -and -not $started -and (Test-Path -LiteralPath $GoFile)) {
    $started = $true
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""' + $PSCommandPath + '"" -Out ""' + $GrandOut + '""'
    $psi.CreateNoWindow = $true
    $psi.UseShellExecute = $false
    [void][System.Diagnostics.Process]::Start($psi)
  }
  Start-Sleep -Milliseconds 20
}
";

    private readonly TempDir _dir = new();
    private readonly List<Process> _roots = new();
    private readonly List<ProcessIdentity> _seen = new();
    public FreezeJob Job { get; } = FreezeJob.Create(killOnClose: true);   // safety net: closing the job ends whatever is still in it
    public string ScriptPath { get; }
    public string GoFile { get; }
    public string ChildOut { get; }
    public string GrandOut { get; }

    public CounterChildren()
    {
        ScriptPath = Path.Combine(_dir.Path, "counter.ps1");
        File.WriteAllText(ScriptPath, Script);
        GoFile = Path.Combine(_dir.Path, "go.flag");
        ChildOut = Path.Combine(_dir.Path, "child.txt");
        GrandOut = Path.Combine(_dir.Path, "grand.txt");
    }

    /// <summary>Starts the counter child. withGrandchild: after the GoFile appears it starts one more counter writing GrandOut.</summary>
    public Process StartChild(bool withGrandchild)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", ScriptPath, "-Out", ChildOut })
            psi.ArgumentList.Add(a);
        if (withGrandchild)
        {
            foreach (var a in new[] { "-GoFile", GoFile, "-GrandOut", GrandOut }) psi.ArgumentList.Add(a);
        }
        var p = Process.Start(psi)!;
        _roots.Add(p);
        var id = ProcessProbe.TryGetIdentity(p.Id);
        if (id != null) _seen.Add(id.Value);
        return p;
    }

    public ProcessIdentity IdentityOf(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child already gone");

    /// <summary>Remember every process now in the job so Dispose can check each is gone.</summary>
    public void NoteJobMembers()
    {
        foreach (int pid in Job.ProcessIds() ?? Array.Empty<int>())
        {
            var id = ProcessProbe.TryGetIdentity(pid);
            if (id != null && !_seen.Contains(id.Value)) _seen.Add(id.Value);
        }
    }

    public static long Size(string path) { try { return new FileInfo(path).Length; } catch (IOException) { return -1; } }

    /// <summary>Waits until the file is longer than it was (true) or the time is up (false).</summary>
    public static bool WaitGrows(string path, long than, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (Size(path) > than) return true; Thread.Sleep(20); }
        return false;
    }

    /// <summary>Waits until the file exists and has some content.</summary>
    public static bool WaitStarted(string path, int ms) => WaitGrows(path, 0, ms);

    public void Dispose()
    {
        NoteJobMembers();
        Job.Terminate(5000);
        Job.Dispose();   // kill-on-close
        foreach (var p in _roots) { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
        var left = new List<string>();
        var sw = Stopwatch.StartNew();
        foreach (var id in _seen)
        {
            while (ProcessProbe.Verify(id) == IdentityCheck.Same && sw.ElapsedMilliseconds < 8000) Thread.Sleep(20);
            if (ProcessProbe.Verify(id) == IdentityCheck.Same) left.Add(id.Pid.ToString());
        }
        foreach (var p in _roots) p.Dispose();
        _dir.Dispose();
        if (left.Count > 0) throw new InvalidOperationException("test children still running: " + string.Join(",", left));
    }
}
