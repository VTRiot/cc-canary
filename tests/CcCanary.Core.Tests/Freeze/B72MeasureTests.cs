using System.Diagnostics;
using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace CcCanary.Core.Tests.Freeze;

/// <summary>
/// B72 step 1: what the OS does with a frozen job once every handle to it is closed (the service died), and which ways can still move or end the process.
/// The product's own code is not used: only the OS calls. Only PING processes this test starts itself are touched.
/// </summary>
[Collection("RealFreeze")]
public class B72MeasureTests
{
    private const string Why = "B72 measurement of the OS (about a minute, timing): run by hand";

    private readonly ITestOutputHelper _out;
    public B72MeasureTests(ITestOutputHelper output) => _out = output;

    private const uint JobAll = 0x1F001F, ProcAll = 0x1FFFFF;
    private const int ClsFreeze = 18;

    /// <summary>A ping that answers once a second: "does it move" = "do new lines arrive".</summary>
    private sealed class Ping : IDisposable
    {
        public Process P { get; }
        private int _lines;
        public Ping()
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 300 127.0.0.1")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            P = Process.Start(psi)!;
            P.OutputDataReceived += (_, _) => Interlocked.Increment(ref _lines);
            P.BeginOutputReadLine();
        }
        public bool Moves(int ms = 2600)
        {
            Thread.Sleep(300);   // lines already in the pipe come in first
            int before = Volatile.Read(ref _lines);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (Volatile.Read(ref _lines) > before) return true; Thread.Sleep(20); }
            return false;
        }
        public void Dispose()
        {
            try { if (!P.HasExited) P.Kill(); } catch (InvalidOperationException) { }
            bool ended = P.WaitForExit(5000);
            P.Dispose();
            Assert.True(ended, "a ping of this test is still alive");
        }
    }

    private static IntPtr NewJob(string? name)
    {
        IntPtr j = CreateJobObjectW(IntPtr.Zero, name);
        Assert.True(j != IntPtr.Zero, "CreateJobObject " + Marshal.GetLastWin32Error());
        return j;
    }

    private static (bool Ok, int Error) SetFreeze(IntPtr job, bool freeze)
    {
        var b = new byte[16];
        b[0] = 1; b[4] = (byte)(freeze ? 1 : 0);
        bool ok = SetInformationJobObject(job, ClsFreeze, b, b.Length);
        return (ok, ok ? 0 : Marshal.GetLastWin32Error());
    }

    private static (IntPtr Job, int Error) Open(string name)
    {
        IntPtr j = OpenJobObjectW(JobAll, false, name);
        return (j, j == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0);
    }

    private static string NewName() => "CcCanary.B72.measure." + Guid.NewGuid().ToString("N");

    private static void FreezeThenCloseAll(Ping ping, string? name)
    {
        IntPtr j = NewJob(name);
        Assert.True(AssignProcessToJobObject(j, ping.P.Handle), "assign " + Marshal.GetLastWin32Error());
        Assert.True(SetFreeze(j, true).Ok);
        Assert.False(ping.Moves(), "the freeze did not take");
        Assert.True(CloseHandle(j));
    }

    [Fact(Skip = Why)]
    public void Q1_Q2a_Q2b_after_every_handle_is_closed_the_process_stays_frozen_and_neither_name_nor_a_new_job_brings_it_back()
    {
        using var ping = new Ping();
        Assert.True(ping.Moves());
        string name = NewName();
        FreezeThenCloseAll(ping, name);
        bool moves1 = ping.Moves();
        _out.WriteLine("Q1 moves after all handles closed: " + moves1);

        var (reopened, err) = Open(name);
        _out.WriteLine("Q2a OpenJobObject by name: handle=" + (reopened != IntPtr.Zero) + " error=" + err);

        IntPtr j2 = NewJob(null);
        bool assigned = AssignProcessToJobObject(j2, ping.P.Handle);
        _out.WriteLine("Q2b new job assign: " + assigned + " error=" + (assigned ? 0 : Marshal.GetLastWin32Error()));
        var f = SetFreeze(j2, true); var u = SetFreeze(j2, false);
        bool moves2 = ping.Moves();
        _out.WriteLine("Q2b new job freeze ok=" + f.Ok + "(" + f.Error + ") unfreeze ok=" + u.Ok + "(" + u.Error + ") moves=" + moves2);
        CloseHandle(j2);

        Assert.False(moves1);
        Assert.True(reopened == IntPtr.Zero);
        Assert.Equal(2, err);
        Assert.False(moves2);
    }

    [Fact(Skip = Why)]
    public void Q2c_resuming_threads_does_not_undo_a_job_freeze()
    {
        using var ping = new Ping();
        Assert.True(ping.Moves());
        FreezeThenCloseAll(ping, null);
        var answers = new List<int>();
        for (int i = 0; i < 4; i++) answers.Add(NtResumeProcess(ping.P.Handle));
        bool afterProcess = ping.Moves();
        _out.WriteLine("Q2c NtResumeProcess x4: status=" + string.Join(",", answers) + " moves=" + afterProcess);
        int s = NtSuspendProcess(ping.P.Handle), r = NtResumeProcess(ping.P.Handle);
        bool afterPair = ping.Moves();
        _out.WriteLine("Q2c NtSuspendProcess+NtResumeProcess: status=" + s + "," + r + " moves=" + afterPair);
        ping.P.Refresh();
        int threads = 0, resumed = 0;
        foreach (ProcessThread t in ping.P.Threads)
        {
            IntPtr h = OpenThread(0x0002 /* SUSPEND_RESUME */, false, t.Id);
            if (h == IntPtr.Zero) continue;
            threads++;
            if (ResumeThread(h) >= 0) resumed++;
            CloseHandle(h);
        }
        bool afterThreads = ping.Moves();
        _out.WriteLine("Q2c ResumeThread on " + threads + " thread(s), accepted " + resumed + ": moves=" + afterThreads);
        Assert.False(afterProcess);
        Assert.False(afterPair);
        Assert.False(afterThreads);
    }

    [Fact(Skip = Why)]
    public void Q2d_a_frozen_process_with_no_handle_left_can_be_ended()
    {
        using var ping = new Ping();
        Assert.True(ping.Moves());
        FreezeThenCloseAll(ping, null);
        bool ok = TerminateProcess(ping.P.Handle, 1);
        bool ended = ping.P.WaitForExit(5000);
        _out.WriteLine("Q2d TerminateProcess=" + ok + " ended=" + ended);
        Assert.True(ok);
        Assert.True(ended);
    }

    [Theory(Skip = Why)]
    [InlineData(false, true)]    // another process holds a handle with the same access
    [InlineData(false, false)]   // another process holds a handle with NO access rights
    [InlineData(true, false)]    // the frozen process itself holds a handle with no access rights
    public void Q3_a_handle_in_a_process_keeps_the_name_and_the_job_can_be_reopened(bool inTarget, bool sameAccess)
    {
        using var ping = new Ping();
        using var other = inTarget ? null : new Ping();
        var holder = other ?? ping;
        Assert.True(ping.Moves());
        string name = NewName();
        IntPtr j = NewJob(name);
        Assert.True(AssignProcessToJobObject(j, ping.P.Handle));
        Assert.True(SetFreeze(j, true).Ok);
        Assert.False(ping.Moves());
        Assert.True(DuplicateHandle(GetCurrentProcess(), j, holder.P.Handle, out _, 0, false, sameAccess ? 2u : 0u), "duplicate " + Marshal.GetLastWin32Error());
        CloseHandle(j);
        Assert.False(ping.Moves());

        var (j2, err) = Open(name);
        bool member = false;
        if (j2 != IntPtr.Zero) IsProcessInJob(ping.P.Handle, j2, out member);
        var u = j2 != IntPtr.Zero ? SetFreeze(j2, false) : (false, err);
        bool moves = ping.Moves();
        _out.WriteLine("Q3 holder=" + (inTarget ? "target itself" : "another process") + " access=" + (sameAccess ? "same" : "none") +
            ": reopen=" + (j2 != IntPtr.Zero) + " error=" + err + " member=" + member + " unfreeze=" + u.Item1 + " moves=" + moves);
        Assert.True(j2 != IntPtr.Zero);
        Assert.True(member);
        Assert.True(moves);
        CloseHandle(j2);
    }

    [Fact(Skip = Why)]
    public void Q3_the_name_is_lost_when_the_holder_ends()
    {
        using var ping = new Ping();
        var holder = new Ping();
        string name = NewName();
        IntPtr j = NewJob(name);
        Assert.True(AssignProcessToJobObject(j, ping.P.Handle));
        Assert.True(SetFreeze(j, true).Ok);
        Assert.True(DuplicateHandle(GetCurrentProcess(), j, holder.P.Handle, out _, 0, false, 0));
        CloseHandle(j);
        holder.Dispose();
        var (j2, err) = Open(name);
        bool moves = ping.Moves();
        _out.WriteLine("Q3 holder ended: reopen=" + (j2 != IntPtr.Zero) + " error=" + err + " target moves=" + moves);
        Assert.True(j2 == IntPtr.Zero);
        Assert.False(moves);
    }

    [Fact(Skip = Why)]
    public void A_kill_on_close_job_does_not_end_its_member_while_the_member_holds_a_handle()
    {
        using var ping = new Ping();
        IntPtr j = NewJob(NewName());
        var limit = new byte[144];
        BitConverter.GetBytes(0x2000).CopyTo(limit, 16);   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        Assert.True(SetInformationJobObject(j, 9, limit, limit.Length));
        Assert.True(AssignProcessToJobObject(j, ping.P.Handle));
        Assert.True(DuplicateHandle(GetCurrentProcess(), j, ping.P.Handle, out _, 0, false, 0));
        CloseHandle(j);
        bool ended = ping.P.WaitForExit(2000);
        _out.WriteLine("kill-on-close with a handle in the member: ended=" + ended);
        Assert.False(ended);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attrs, string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenJobObjectW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int cls, byte[] info, int len);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(IntPtr fromProcess, IntPtr handle, IntPtr toProcess, out IntPtr copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResumeThread(IntPtr thread);
    [DllImport("ntdll.dll")] private static extern int NtResumeProcess(IntPtr process);
    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr process);
}
