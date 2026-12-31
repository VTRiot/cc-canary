using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Ui;

namespace CcCanary.Tray;

/// <summary>Which of the four faces the notification area shows and what its tooltip says, decided from the service's answer.</summary>
public sealed record TrayLook(TrayIcon Icon, string Tooltip)
{
    public static string NoPlaceTooltip => Words.T("CC Canary: まだ守る場所がありません");

    // Any failure to read (not connected, late, bad reply) is shown as "止まっている" (S7).
    public static TrayLook From(StatusReadResult? r)
    {
        if (r is not { IsOk: true }) return new(TrayIcon.Stopped, TrayWording.TooltipFor(ServiceCondition.Disconnected));
        var s = r.Response!;
        // Only where "一部見張れていない" would be said anyway: an alert or a cleanup stays in the words even with no place.
        bool noPlace = s.Places.Count == 0 && s.Condition is ServiceCondition.Partial or ServiceCondition.Watching;
        return new(s.Tray, noPlace ? NoPlaceTooltip : TrayWording.TooltipFor(s.Condition));
    }

    /// <summary>Whether the detection window has anything to say now.</summary>
    public static bool HasDetection(StatusReadResult? r) =>
        r is { IsOk: true } && (r.Response!.Condition is ServiceCondition.Alert or ServiceCondition.Confirming || DetectionFactsReader.From(r.Response) != null);

    /// <summary>The icon file of a state at the size the notification area asks for.</summary>
    public static System.Drawing.Icon Load(TrayIcon state, System.Drawing.Size size)
    {
        using var stream = Art.TrayIconStream(state);
        return new System.Drawing.Icon(stream, size);
    }
}
