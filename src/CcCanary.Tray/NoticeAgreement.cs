using System.IO;

namespace CcCanary.Tray;

/// <summary>
/// "承知しました" to the notice about UAC (1.4.2): kept for this user, so the first screen does not say it again. Only whether to show a notice hangs on it, nothing of the watching.
/// It is dropped when the setting asks again, so that a later change back is said anew.
/// </summary>
/// <param name="path">The file whose being there means "agreed"; null = remembered only while the program runs (tests).</param>
public sealed class NoticeAgreement(string? path)
{
    private bool _agreed = path is not null && File.Exists(path);

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CC Canary", "uac_notice_agreed.txt");

    public bool Agreed => _agreed;

    public void Agree()
    {
        _agreed = true;
        Try(p =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "");
        });
    }

    public void Forget()
    {
        if (!_agreed) return;
        _agreed = false;
        Try(File.Delete);
    }

    // A file that cannot be written only means that the notice comes again at the next start.
    private void Try(Action<string> act)
    {
        if (path is null) return;
        try { act(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
