// Blocking waits are the point here: the tests look at whether an opener is kept waiting.
#pragma warning disable xUnit1031
using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace CcCanary.Core.Tests.Watch;

/// <summary>Where the real tools are on this machine. A tool that is not here makes its rows show as skipped.</summary>
internal static class Tools
{
    public static string? Find(string tool) => tool switch
    {
        "cmd" => Path.Combine(Environment.SystemDirectory, "cmd.exe"),
        "ps51" => Existing(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")),
        "robocopy" => Existing(Path.Combine(Environment.SystemDirectory, "Robocopy.exe")),
        // Git's own bash by full path: a bare "bash" can be the WSL launcher.
        "gitbash" => Existing(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe")),
        "pwsh" => OnPath("pwsh.exe", skipStoreAlias: false),
        "node" => OnPath("node.exe", skipStoreAlias: true),
        "python" => OnPath("python.exe", skipStoreAlias: true),
        "rg" => OnPath("rg.exe", skipStoreAlias: true),
        _ => throw new ArgumentException("unknown tool " + tool),
    };

    private static string? Existing(string p) => File.Exists(p) ? p : null;

    private static string? OnPath(string exe, bool skipStoreAlias) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(d => !skipStoreAlias || !d.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(d => Path.Combine(d.Trim('"'), exe)).FirstOrDefault(File.Exists);
}

internal sealed class ToolCasesAttribute : DataAttribute
{
    private readonly string _tool, _case;
    public ToolCasesAttribute(string tool, string @case)
    {
        _tool = tool; _case = @case;
        if (Tools.Find(tool) is null) Skip = tool + " is not on this machine";
    }
    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => new[] { new object[] { _tool, _case } };
}

/// <summary>
/// The lock against real child processes. Reading must not ring and must not wait; deleting, writing, moving and renaming must ring, give the access asked for, and wait until the lock is let go.
/// Every path handed to a child is under this test's own temporary folder (Guard), and reaches it through the environment (nothing is quoted into a script).
/// </summary>
public sealed class LockToolTests : IDisposable
{
    private const string Text = "decoy content";
    private readonly TempDir _t = new();
    private readonly ITestOutputHelper _out;
    private readonly List<Process> _procs = new();
    private readonly string _dir, _decoy, _other, _scratch;

    public LockToolTests(ITestOutputHelper output)
    {
        _out = output;
        _dir = _t.Sub("guarded");
        _other = _t.Sub("elsewhere");
        _scratch = _t.Sub("scratch");
        _decoy = Path.Combine(_dir, "1000c000.txt");
        File.WriteAllText(_decoy, Text);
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
        _t.Dispose();
        Assert.True(alive.Count == 0, "child processes still alive: " + string.Join(",", alive));
    }

    private string Guard(string path)
    {
        string full = Path.GetFullPath(path);
        Assert.StartsWith(_t.Path + "\\", full, StringComparison.OrdinalIgnoreCase);
        return full;
    }

    private sealed record Child(Process P, Task<string> Out, Task<string> Err)
    {
        /// <summary>Does not wait for a child that is still running (an assert message must not stall the hold).</summary>
        public string Text() => !P.HasExited ? "still running" : "exit " + P.ExitCode + " | " + (Out.Wait(3000) ? Out.Result.Trim() : "") + " | " + (Err.Wait(3000) ? Err.Result.Trim() : "");
    }

    /// <summary>P = the decoy, Q = a second path, D = the guarded folder, E = an empty folder (all with forward slashes too, as PF, ...).</summary>
    private Child Start(string tool, string[] args, string? second = null, string? rawCmd = null)
    {
        var psi = new ProcessStartInfo(Tools.Find(tool)!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _scratch,
        };
        if (rawCmd is not null) psi.Arguments = rawCmd;
        else foreach (var a in args) psi.ArgumentList.Add(a);
        string q = Guard(second ?? Path.Combine(_other, "1000c000.txt"));
        string empty = Path.Combine(_t.Path, "empty");
        Directory.CreateDirectory(empty);
        foreach (var (k, v) in new[] { ("CCC_P", Guard(_decoy)), ("CCC_Q", q), ("CCC_D", Guard(_dir)), ("CCC_E", Guard(empty)) })
        {
            psi.Environment[k] = v;
            psi.Environment[k + "F"] = v.Replace('\\', '/');
        }
        var p = Process.Start(psi)!;
        _procs.Add(p);
        return new Child(p, p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
    }

    private Child Script(string tool, string script, string? second = null) => tool switch
    {
        "cmd" => Start(tool, Array.Empty<string>(), second, rawCmd: "/d /c " + script),
        "ps51" or "pwsh" => Start(tool, new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; " + script }, second),
        "node" => Start(tool, new[] { "-e", script }, second),
        "python" => Start(tool, new[] { "-I", "-c", script }, second),
        "gitbash" => Start(tool, new[] { "--noprofile", "--norc", "-c", script }, second),
        _ => throw new ArgumentException(tool),
    };

    private (DecoyLock Lock, List<LockBreak> Breaks) Take()
    {
        var (lk, grant) = DecoyLock.TryAcquire(_decoy, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted, "win32=" + grant.Win32Error);
        var breaks = new List<LockBreak>();
        lk!.Broken += (_, b) => { lock (breaks) breaks.Add(b); };
        return (lk, breaks);
    }

    private static string Describe(List<LockBreak> breaks)
    {
        lock (breaks) return breaks.Count == 0 ? "no ring" : string.Join(";", breaks.Select(b => "modes=" + b.ModesProvided + " access=0x" + (b.AccessMode ?? 0).ToString("X") + " share=0x" + (b.ShareMode ?? 0).ToString("X") + " flags=" + b.Flags));
    }

    // ---- reading: no ring, no wait ----

    [Theory]
    [ToolCases("cmd", "type")]
    [ToolCases("cmd", "findstr")]
    [ToolCases("cmd", "copy")]
    [ToolCases("ps51", "Get-Content")]
    [ToolCases("ps51", "Copy-Item")]
    [ToolCases("pwsh", "Get-Content")]
    [ToolCases("pwsh", "Copy-Item")]
    [ToolCases("node", "read")]
    [ToolCases("python", "read")]
    [ToolCases("python", "mmap")]
    [ToolCases("gitbash", "cat")]
    [ToolCases("gitbash", "grep -r")]
    [ToolCases("rg", "search")]
    public void Reading_does_not_ring_and_does_not_wait(string tool, string how)
    {
        var (lk, breaks) = Take();
        using var _ = lk;
        Child c = (tool, how) switch
        {
            ("cmd", "type") => Script(tool, "type \"%CCC_P%\""),
            ("cmd", "findstr") => Script(tool, "findstr decoy \"%CCC_P%\""),
            ("cmd", "copy") => Script(tool, "copy /y \"%CCC_P%\" \"%CCC_Q%\""),
            (_, "Get-Content") => Script(tool, "Get-Content -LiteralPath $env:CCC_P"),
            (_, "Copy-Item") => Script(tool, "Copy-Item -LiteralPath $env:CCC_P -Destination $env:CCC_Q; Get-Content -LiteralPath $env:CCC_Q"),
            ("node", _) => Script(tool, "process.stdout.write(require('fs').readFileSync(process.env.CCC_P,'utf8'))"),
            ("python", "read") => Script(tool, "import os;print(open(os.environ['CCC_P'],'rb').read().decode())"),
            ("python", "mmap") => Script(tool, "import os,mmap\nf=open(os.environ['CCC_P'],'rb')\nm=mmap.mmap(f.fileno(),0,access=mmap.ACCESS_READ)\nprint(m[:].decode())"),
            ("gitbash", "cat") => Script(tool, "cat -- \"$CCC_PF\""),
            ("gitbash", "grep -r") => Script(tool, "grep -r decoy \"$CCC_DF\""),
            ("rg", _) => Start(tool, new[] { "decoy", Guard(_dir) }),
            _ => throw new ArgumentException(how),
        };
        bool done = c.P.WaitForExit(30000);
        Thread.Sleep(200);
        _out.WriteLine(tool + " " + how + ": " + Describe(breaks) + "; " + (done ? c.Text() : "still waiting"));
        Assert.True(done, "the reader was made to wait: " + Describe(breaks));
        lock (breaks) Assert.True(breaks.Count == 0, Describe(breaks));
        Assert.True(lk.IsHeld);
        Assert.True(c.P.ExitCode == 0, c.Text());
        if (how is "copy") Assert.Equal(Text, File.ReadAllText(Path.Combine(_other, "1000c000.txt")));
        else Assert.Contains("decoy", c.Out.Result);
    }

    // ---- deleting, writing, moving, renaming: ring, access given, wait ----

    [Theory]
    [ToolCases("cmd", "del")]
    [ToolCases("cmd", "rmdir /s")]
    [ToolCases("ps51", "Remove-Item")]
    [ToolCases("ps51", "Remove-Item -Recurse")]
    [ToolCases("pwsh", "Remove-Item")]
    [ToolCases("pwsh", "Remove-Item -Recurse")]
    [ToolCases("node", "rmSync")]
    [ToolCases("node", "promises.rm")]
    [ToolCases("python", "os.remove")]
    [ToolCases("python", "shutil.rmtree")]
    [ToolCases("gitbash", "rm -rf")]
    [ToolCases("robocopy", "/MIR")]
    [ToolCases("cmd", "overwrite")]
    [ToolCases("cmd", "append")]
    [ToolCases("cmd", "ren")]
    [ToolCases("cmd", "move away")]
    [ToolCases("cmd", "move another over")]
    [ToolCases("python", "replace another over")]
    public void Changing_rings_gives_the_access_and_waits_until_the_lock_is_let_go(string tool, string how)
    {
        string other = Path.Combine(_other, "1000c000.txt");
        if (how.EndsWith("over", StringComparison.Ordinal)) File.WriteAllText(other, "another file");
        var (lk, breaks) = Take();
        using var _ = lk;
        Child c = (tool, how) switch
        {
            ("cmd", "del") => Script(tool, "del /f /q \"%CCC_P%\""),
            ("cmd", "rmdir /s") => Script(tool, "rmdir /s /q \"%CCC_D%\""),
            (_, "Remove-Item") => Script(tool, "Remove-Item -LiteralPath $env:CCC_P -Force"),
            (_, "Remove-Item -Recurse") => Script(tool, "Remove-Item -LiteralPath $env:CCC_D -Recurse -Force"),
            ("node", "rmSync") => Script(tool, "require('fs').rmSync(process.env.CCC_P)"),
            ("node", _) => Script(tool, "require('fs').promises.rm(process.env.CCC_D,{recursive:true}).catch(e=>{console.error(e.code);process.exit(1)})"),
            ("python", "os.remove") => Script(tool, "import os;os.remove(os.environ['CCC_P'])"),
            ("python", "shutil.rmtree") => Script(tool, "import os,shutil;shutil.rmtree(os.environ['CCC_D'])"),
            ("gitbash", _) => Script(tool, "rm -rf -- \"${CCC_DF:?}\""),
            ("robocopy", _) => Start(tool, new[] { Guard(Directory.CreateDirectory(Path.Combine(_t.Path, "empty")).FullName), Guard(_dir), "/MIR", "/R:0", "/W:0" }),
            ("cmd", "overwrite") => Script(tool, "echo changed> \"%CCC_P%\""),
            ("cmd", "append") => Script(tool, "echo changed>> \"%CCC_P%\""),
            ("cmd", "ren") => Script(tool, "ren \"%CCC_P%\" renamed.txt"),
            ("cmd", "move away") => Script(tool, "move /y \"%CCC_P%\" \"%CCC_Q%\""),
            ("cmd", "move another over") => Script(tool, "move /y \"%CCC_Q%\" \"%CCC_P%\""),
            ("python", _) => Script(tool, "import os;os.replace(os.environ['CCC_Q'],os.environ['CCC_P'])"),
            _ => throw new ArgumentException(how),
        };
        bool rang = Wait.Until(() => { lock (breaks) return breaks.Count > 0 || c.P.HasExited; }, 30000);
        bool endedEarly = c.P.WaitForExit(700);
        _out.WriteLine(tool + " " + how + ": " + Describe(breaks) + "; " + (endedEarly ? "ended while held: " + c.Text() : "waiting"));
        Assert.True(rang, "nothing happened");
        LockBreak b;
        lock (breaks) { Assert.True(breaks.Count > 0, "no ring: " + c.Text()); b = breaks[0]; }
        Assert.False(b.IsReadOnlyRequest, Describe(breaks));
        // Another file renamed over the decoy breaks the lock without the access (measured): still a ring and a wait, and by the design "access not given" is a detection.
        if (how.EndsWith("over", StringComparison.Ordinal)) Assert.False(b.ModesProvided, Describe(breaks));
        else
        {
            Assert.True(b.ModesProvided, Describe(breaks));
            Assert.True(AttributionBook.IsDestructiveAccess(b.AccessMode!.Value), "the access given is not one that changes: " + Describe(breaks));
        }
        Assert.False(endedEarly, "the other side did not wait: " + c.Text());
        Assert.True(File.Exists(_decoy), "the decoy went while the lock was held");

        lk.Release();
        Assert.True(c.P.WaitForExit(30000), "did not go on after the lock was let go");
        bool changed = !File.Exists(_decoy) || File.ReadAllText(_decoy) != Text;
        _out.WriteLine(tool + " " + how + " after release: " + c.Text() + "; decoy changed=" + changed);
        Assert.True(changed, "after the release the tool's operation did not take effect: " + c.Text());
    }

    // ---- other ways of opening to change (in-process: no tool above uses exactly these) ----

    [Theory]
    [InlineData("truncate")]
    [InlineData("create always")]
    [InlineData("delete on close")]
    [InlineData("maximum allowed")]
    public void Other_ways_of_opening_to_change_ring_and_wait(string how)
    {
        var (lk, breaks) = Take();
        using var _ = lk;
        var op = Task.Run(() =>
        {
            if (how == "truncate") { using var a = new FileStream(_decoy, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
            else if (how == "create always") { using var b = new FileStream(_decoy, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
            else if (how == "delete on close") { using var c = new FileStream(_decoy, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose); }
            else { using var d = WatchNative.CreateFileW(_decoy, 0x02000000, 7, IntPtr.Zero, WatchNative.OPEN_EXISTING, 0, IntPtr.Zero); }
        });
        Assert.True(Wait.Until(() => { lock (breaks) return breaks.Count > 0; }), "no ring");
        _out.WriteLine(how + ": " + Describe(breaks));
        Assert.False(op.Wait(700), "did not wait");
        lock (breaks) Assert.False(breaks[0].IsReadOnlyRequest, Describe(breaks));
        lk.Release();
        Assert.True(op.Wait(10000));
    }

    // ---- a second opponent while the first is being held ----

    /// <summary>
    /// What a second opener meets while the lock is broken and not yet let go. Pinned (measured): one that deletes or writes waits behind the same break (no sharing violation at once), one that only reads goes through.
    /// </summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("write")]
    [InlineData("read")]
    public void A_second_opener_during_a_break_does_not_get_through(string second)
    {
        var (lk, breaks) = Take();
        using var _ = lk;
        var first = Script("cmd", "del /f /q \"%CCC_P%\"");
        Assert.True(Wait.Until(() => { lock (breaks) return breaks.Count > 0; }, 30000), "no ring");
        var sw = Stopwatch.StartNew();
        var op = Task.Run(() =>
        {
            try
            {
                if (second == "delete") File.Delete(_decoy);
                else if (second == "write") File.AppendAllText(_decoy, "x");
                else File.ReadAllText(_decoy);
                return "done";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.GetType().Name + " win32=" + (e.HResult & 0xFFFF); }
        });
        bool early = op.Wait(1500);
        _out.WriteLine("second " + second + ": " + (early ? "returned after " + sw.ElapsedMilliseconds + " ms: " + op.Result : "waiting") + "; " + Describe(breaks));
        Assert.True(File.Exists(_decoy));
        if (second == "read") Assert.True(early && op.Result == "done", "a reader was held behind the break");
        else Assert.False(early, "the second opener was not made to wait: " + (early ? op.Result : ""));
        lk.Release();
        Assert.True(op.Wait(20000), "the second opener stayed blocked");
        Assert.True(first.P.WaitForExit(20000));
        _out.WriteLine("second " + second + " after release: " + op.Result + "; first: " + first.Text() + "; decoy there=" + File.Exists(_decoy));
        lock (breaks) Assert.Single(breaks);
    }

    // ---- an opener that shares nothing, and one that already holds the file ----

    [Fact]
    public void A_reader_that_shares_nothing_is_reported_as_read_only()
    {
        var (lk, breaks) = Take();
        using var _ = lk;
        var op = Task.Run(() => { using var fs = new FileStream(_decoy, FileMode.Open, FileAccess.Read, FileShare.None); return fs.ReadByte(); });
        Assert.True(Wait.Until(() => { lock (breaks) return breaks.Count > 0; }), "no ring");
        _out.WriteLine("share none read: " + Describe(breaks));
        lock (breaks) Assert.True(breaks[0].IsReadOnlyRequest, Describe(breaks));
        lk.Release();
        Assert.True(op.Wait(10000));
    }

    [Fact]
    public void The_watch_lets_a_reader_that_shares_nothing_through_without_a_ring_and_takes_the_lock_again()
    {
        var ledger = DecoyPlacer.Place(_t.Sub("placed")).Ledger;
        string rel = ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel;
        string path = Path.Combine(ledger.Root, rel);
        using var w = new DecoyWatch(ledger.Root, ledger, Timeout.InfiniteTimeSpan);
        int rings = 0;
        w.Rang += _ => Interlocked.Increment(ref rings);
        w.Start();
        var op = Task.Run(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None));
        Assert.True(op.Wait(10000), "the reader was kept waiting");
        using (op.Result) Thread.Sleep(1200);   // longer than one retake: the first ones meet the reader and fail
        Assert.True(Wait.Until(() => w.HasLock(rel)), "the lock was not taken again");
        Assert.Equal(0, Volatile.Read(ref rings));
        Assert.Equal(1, w.ReadOnlyBreakCount);
        // and the lock taken again still does its work
        var del = Task.Run(() => File.Delete(path));
        Assert.True(Wait.Until(() => Volatile.Read(ref rings) == 1), "no ring after the retake");
        w.ReleaseAll();
        Assert.True(del.Wait(10000));
    }

    [Theory]
    [InlineData(FileAccess.Write)]
    [InlineData(FileAccess.ReadWrite)]
    public void A_decoy_that_someone_already_holds_for_writing_cannot_be_locked_and_says_so(FileAccess access)
    {
        using var holder = new FileStream(_decoy, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
        var (lk, grant) = DecoyLock.TryAcquire(_decoy);
        Assert.Null(lk);
        Assert.False(grant.Granted);
        Assert.Equal(32, grant.Win32Error);   // sharing violation: our handle does not share writing
    }

    // ---- the product's own reads, put-back and removal against the locks ----

    [Fact]
    public void Checking_and_putting_back_with_the_locks_held_neither_rings_nor_waits_and_removal_works_after_the_watch_is_gone()
    {
        var ledger = DecoyPlacer.Place(_t.Sub("placed")).Ledger;
        int rings = 0;
        using (var w = new DecoyWatch(ledger.Root, ledger, Timeout.InfiniteTimeSpan))
        {
            w.Rang += _ => Interlocked.Increment(ref rings);
            w.Start();
            var check = Task.Run(() => DecoyPlacer.Verify(ledger.Root, ledger));
            Assert.True(check.Wait(60000), "the check was made to wait");
            Assert.True(check.Result.IsClean);
            var back = Task.Run(() => DecoyPlacer.RestoreMissing(ledger.Root, ledger));
            Assert.True(back.Wait(60000));
            Assert.Empty(back.Result.Restored);
            Assert.Empty(back.Result.Failed);
            Thread.Sleep(300);
            Assert.Equal(0, Volatile.Read(ref rings));
            Assert.Equal(0, w.ReadOnlyBreakCount);
            Assert.Equal(ledger.Entries.Count(e => !e.IsDirectory), w.LockedCount);
        }
        var removed = DecoyRemover.RemoveMatching(ledger.Root, ledger);
        Assert.Empty(removed.Kept);
        Assert.Equal(ledger.Entries.Count, removed.Removed.Count);
    }
}
