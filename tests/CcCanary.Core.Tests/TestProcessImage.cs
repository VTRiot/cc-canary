using System.Diagnostics;

namespace CcCanary.Core.Tests;

/// <summary>
/// B36 (2026-12-16): the image path of a process a test has just started. Process.MainModule read right after the start can be the first module the loader mapped (ntdll.dll) or have no file name:
/// measured here, 1 in 300 starts gave ntdll.dll and about 1 in 20 gave an empty name. A record made with "ntdll.dll" as its image is not "cmd.exe" to the registry, so a test's registered agent was
/// sometimes not one (the T10 U7 / M3 and Round3 (d) failures). This reads again until the name is an .exe, for up to about a second, and gives null if it never is (the record then falls back to its image name).
/// </summary>
internal static class TestProcessImage
{
    public static string? PathOf(Process c)
    {
        for (int i = 0; i < 50; i++)
        {
            try
            {
                c.Refresh();
                string? f = c.MainModule?.FileName;
                if (!string.IsNullOrEmpty(f) && f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return f;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            Thread.Sleep(20);
        }
        return null;
    }
}
