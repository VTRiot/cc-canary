using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CcCanary.Core.Confirm;
using CcCanary.Core.Language;

namespace CcCanary.Tray;

// Starts CcCanary.Window.exe elevated: Windows shows its own confirmation (UAC) for the "runas" verb. The tray never sees the password:
// it is typed in the exe's own window. Returns a message when the exe could not be started, else null.
public static class ConfirmLauncher
{
    /// <summary>The argument that opens the first-run guide ("はじめの案内"); the other arguments are ConfirmArgs.</summary>
    public const string GuideArgument = "案内";

    private const int ErrorCancelled = 1223;   // the person said no at the Windows confirmation

    // Everything the tray starts goes through here. --lang always goes with it: the elevated side may be another account, with another setting.
    // It goes first, so that nothing at the end of the other arguments (a folder's quoting) can swallow it.
    internal static ProcessStartInfo StartInfo(string exe, string? arguments)
    {
        var language = LanguageChoice.Argument + " " + Words.Code(Words.Current);
        return new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = string.IsNullOrEmpty(arguments) ? language : language + " " + arguments,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
    }

    /// <summary>Starts the exe elevated with these arguments (null: none; the exe then asks what to do).</summary>
    public static string? Start(string? arguments)
    {
        var exe = ConfirmExeLocator.Find(AppContext.BaseDirectory, File.Exists);
        if (exe is null) return Words.T("確認ウィンドウの exe（{0}）が見つかりません", ConfirmExeLocator.ExeName);
        try
        {
            using var p = Process.Start(StartInfo(exe, arguments));
            return null;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
        {
            return Words.T("昇格が取り消されました。確認は始めていません");
        }
        catch (Win32Exception e)
        {
            return Words.T("確認ウィンドウを起動できませんでした（{0}）", e.Message);
        }
    }
}
