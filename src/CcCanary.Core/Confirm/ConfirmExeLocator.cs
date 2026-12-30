namespace CcCanary.Core.Confirm;

/// <summary>
/// Finds the exe of the confirmation windows (CcCanary.Window.exe) for the tray. Order: next to the tray's own exe (the installed layout), then, for a development tree, the build output of
/// src\CcCanary.Window found by walking up to the folder that holds CcCanary.slnx. PROVISIONAL: the design wants the exe to run only from its own fixed place
/// (checked by the service); the installed place does not exist yet.
/// </summary>
public static class ConfirmExeLocator
{
    public const string ExeName = "CcCanary.Window.exe";

    public static string? Find(string baseDirectory, Func<string, bool> fileExists)
    {
        string next = Path.Combine(baseDirectory, ExeName);
        if (fileExists(next)) return next;
        string? dir = baseDirectory.TrimEnd('\\', '/');
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++, dir = Path.GetDirectoryName(dir))
        {
            if (!fileExists(Path.Combine(dir, "CcCanary.slnx"))) continue;
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                string dev = Path.Combine(dir, "src", "CcCanary.Window", "bin", cfg, "net10.0-windows", ExeName);
                if (fileExists(dev)) return dev;
            }
            return null;
        }
        return null;
    }
}
