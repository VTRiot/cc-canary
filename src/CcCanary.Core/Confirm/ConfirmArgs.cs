namespace CcCanary.Core.Confirm;

/// <summary>The command line the tray gives the confirmation exe: the answers to a detection, the password, "場所を足す" / "場所を外す" (what to do and which folder, never a password itself).</summary>
public static class ConfirmArgs
{
    public const string Terminate = "終了";
    public const string Unfreeze = "解凍";
    public const string Password = "パスワード";

    public static string ForPlace(ConfirmMode mode, string folder)
    {
        if (mode is not (ConfirmMode.AddPlace or ConfirmMode.RemovePlace)) throw new ArgumentException("not a place operation", nameof(mode));
        // A folder is sent without its trailing backslash. A drive root keeps one: "Q:" would mean the current folder of that drive.
        string f = folder.TrimEnd('\\');
        if (f.Length < folder.Length && (f.Length == 0 || f.EndsWith(':'))) f = folder[..(f.Length + 1)];
        // A folder name cannot hold a quote itself.
        if (f.Contains('"')) throw new ArgumentException("a folder name cannot hold a quote", nameof(folder));
        // Backslashes right before the closing quote are doubled, or the last one would turn the quote into a character of the folder.
        string doubled = new('\\', f.Length - f.TrimEnd('\\').Length);
        return (mode == ConfirmMode.AddPlace ? "場所を足す" : "場所を外す") + " \"" + f + doubled + "\"";
    }

    /// <summary>"照合の幅を変える" with the two widths and the deadline (milliseconds). Out-of-range values are refused here, so the tray never starts an elevation for them.</summary>
    public static string ForAttribution(int beforeMs, int afterMs, int deadlineMs)
    {
        if (CcCanary.Core.Settings.AttributionSettings.Problem(beforeMs, afterMs, deadlineMs) is { } p) throw new ArgumentException(p);
        return ConfirmFlow.SetAttributionWord + " " + beforeMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + afterMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + deadlineMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>"照合の幅を戻す" (back to the defaults).</summary>
    public static string ForAttributionReset() => ConfirmFlow.ResetAttributionWord;
}
