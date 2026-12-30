using System.Runtime.InteropServices;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Attribution;

/// <summary>
/// B65: a delete made inside WSL reaches a Windows folder through one process only, the DllHost.exe that serves WSL's files (docs/03 sections 19 and 20).
/// Its parents do not lead to whoever ran the command, so it is told apart here and the AI agent is looked for above the running wsl.exe instead.
/// </summary>
internal static class WslRelay
{
    /// <summary>The COM AppID of WSL's file server (Plan9FileSystem). WSL's other DllHost (devices) has another one and is not the relay.</summary>
    internal const string AppId = "{DFB65C4C-B34F-435D-AFE9-A86218684AA8}";

    internal const string ClientImageName = "wsl.exe";

    /// <summary>What the lists and the records call it ("DllHost.exe" alone says nothing to a person).</summary>
    public const string ShownName = "WSL の受け渡し役（DllHost.exe）";

    /// <summary>All three must hold: the name, the whole path (%SystemRoot%\System32\dllhost.exe), and the AppID on the command line. A path or command line that could not be read = not told apart.
    /// The command line is asked for only when the name and the path already hold.</summary>
    internal static bool Is(string name, string? imagePath, Func<string?> commandLine)
    {
        if (!string.Equals(name, "dllhost.exe", StringComparison.OrdinalIgnoreCase) || imagePath is null) return false;
        string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "dllhost.exe");
        if (!string.Equals(imagePath, system, StringComparison.OrdinalIgnoreCase)) return false;
        return commandLine()?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(t => t.Equals("/Processid:" + AppId, StringComparison.OrdinalIgnoreCase)) == true;
    }

    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr info, int len, out int returned);

    /// <summary>The command line of a running process as the OS has it (null when it cannot be read).</summary>
    internal static string? CommandLineOf(int pid)
    {
        IntPtr h = FreezeNative.OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        IntPtr buf = IntPtr.Zero;
        try
        {
            const int size = 70000;   // a UNICODE_STRING (its length is 16 bits) followed by its text
            buf = Marshal.AllocHGlobal(size);
            if (NtQueryInformationProcess(h, 60, buf, size, out _) < 0) return null;   // ProcessCommandLineInformation
            IntPtr text = Marshal.ReadIntPtr(buf, IntPtr.Size);   // the Buffer field: after the two lengths and their padding
            return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, (ushort)Marshal.ReadInt16(buf) / 2);
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            FreezeNative.CloseHandle(h);
        }
    }
}
