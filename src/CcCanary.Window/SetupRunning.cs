namespace CcCanary.Setup;

/// <summary>
/// Whether CC Canary is being installed or removed now. The installer looks for this exe before it changes anything, and this exe looks for
/// the installer's names when it starts: whichever comes second gives way.
/// </summary>
public static class SetupRunning
{
    // The same names as in tools/install/CcCanary.iss
    public static readonly string[] Names = ["CcCanarySetupMutex", "CcCanaryUninstallMutex"];
    public const string Title = "インストーラが動いています";
    public const string Words = "CC Canary を入れる画面か、外す画面が開いているので、何もしませんでした。そちらを終えてから、右下のアイコンから開き直してください。";

    public static bool IsNow(IEnumerable<string>? names = null) => (names ?? Names).Any(Exists);

    private static bool Exists(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var found)) return false;
            found.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }
}
