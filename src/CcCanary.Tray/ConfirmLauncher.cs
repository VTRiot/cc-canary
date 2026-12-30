using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CcCanary.Core.Confirm;

namespace CcCanary.Tray;

// Starts CcCanary.Window.exe elevated: Windows shows its own confirmation (UAC) for the "runas" verb. The tray never sees the password:
// it is typed in the exe's own window. Returns a message when the exe could not be started, else null.
public static class ConfirmLauncher
{
    /// <summary>The argument that opens the first-run guide ("はじめの案内"); the other arguments are ConfirmArgs.</summary>
    public const string GuideArgument = "案内";

    private const int ErrorCancelled = 1223;   // the person said no at the Windows confirmation

    /// <summary>Starts the exe elevated with these arguments (null: none; the exe then asks what to do).</summary>
    public static string? Start(string? arguments)
    {
        var exe = ConfirmExeLocator.Find(AppContext.BaseDirectory, File.Exists);
        if (exe is null) return "確認ウィンドウの exe（" + ConfirmExeLocator.ExeName + "）が見つかりません";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = arguments ?? "",
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            });
            return null;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
        {
            return "昇格が取り消されました。確認は始めていません";
        }
        catch (Win32Exception e)
        {
            return "確認ウィンドウを起動できませんでした（" + e.Message + "）";
        }
    }
}
