using System.Runtime.InteropServices;

namespace CcCanary.Setup;

/// <summary>Whether this process runs as the person who is signed in to this desktop session (elevation can be given with another account).</summary>
internal static class SessionUser
{
    private const int UserName = 5, DomainName = 7, CurrentSession = -1;

    public static bool IsMe() =>
        Read(UserName) is { } name && Read(DomainName) is { } domain
        && string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(domain, Environment.UserDomainName, StringComparison.OrdinalIgnoreCase);

    private static string? Read(int what)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, CurrentSession, what, out var text, out _)) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { WTSFreeMemory(text); }
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr text, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
