using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CcCanary.Core.Freeze;

/// <summary>
/// A process named by PID AND its start time (FILETIME, 100 ns ticks since 1601-01-01 UTC). A PID alone is reused by Windows; the pair is not (design: "対象は PID でなく、ハンドルと開始時刻で持つ").
/// </summary>
public readonly record struct ProcessIdentity(int Pid, long StartFileTime);

/// <summary>What a check of a ProcessIdentity against the live system found.</summary>
public enum IdentityCheck
{
    /// <summary>The PID is alive and its start time is the one recorded.</summary>
    Same,
    /// <summary>The PID is alive but started at another time: the PID was reused. Never act on it.</summary>
    Different,
    /// <summary>There is no such running process.</summary>
    Gone,
    /// <summary>It could not be said (access denied, a failed call). Not "Same": the caller must not act.</summary>
    Unknown,
}

/// <summary>Reads and compares process identities. The start time is read from an opened handle, so the answer belongs to one process object (the handle keeps it from being reused).</summary>
public static class ProcessProbe
{
    private const uint ProcessQueryLimitedInformation = 0x1000, Synchronize = 0x00100000;   // Synchronize: needed to ask "has it ended" on the handle
    private const uint WaitObject0 = 0, WaitTimeout = 258;
    private const int ErrorInvalidParameter = 87;

    /// <summary>The identity of a running process, or null when it is not running / cannot be read.</summary>
    public static ProcessIdentity? TryGetIdentity(int pid)
    {
        var (check, id) = Read(pid);
        return check == IdentityCheck.Unknown || check == IdentityCheck.Gone ? null : id;
    }

    /// <summary>Is the process named by <paramref name="expected"/> the one running now under that PID?</summary>
    public static IdentityCheck Verify(ProcessIdentity expected)
    {
        var (check, id) = Read(expected.Pid);
        if (check != IdentityCheck.Same) return check;   // Gone / Unknown
        return id.StartFileTime == expected.StartFileTime ? IdentityCheck.Same : IdentityCheck.Different;
    }

    /// <summary>Same = "alive, and here is its identity" (the caller compares). Gone / Unknown as above.</summary>
    internal static (IdentityCheck, ProcessIdentity) Read(int pid)
    {
        IntPtr h = FreezeNative.OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return (err == ErrorInvalidParameter ? IdentityCheck.Gone : IdentityCheck.Unknown, default);
        }
        try { return ReadFromHandle(h, pid); }
        finally { FreezeNative.CloseHandle(h); }
    }

    internal static (IdentityCheck, ProcessIdentity) ReadFromHandle(IntPtr h, int pid)
    {
        // an exited process whose handle is still held somewhere has a start time too; it is not "running"
        uint ended = FreezeNative.WaitForSingleObject(h, 0);
        if (ended == WaitObject0) return (IdentityCheck.Gone, default);
        if (ended != WaitTimeout) return (IdentityCheck.Unknown, default);   // B63-2: the question itself failed: not an answer
        if (!FreezeNative.GetProcessTimes(h, out long created, out _, out _, out _)) return (IdentityCheck.Unknown, default);
        return (IdentityCheck.Same, new ProcessIdentity(pid, created));
    }

    internal static Win32Exception Err(string what) => new(Marshal.GetLastWin32Error(), what);
}
