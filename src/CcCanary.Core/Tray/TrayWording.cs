using CcCanary.Core.Language;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

// Words the tray shows (design doc "状態と画面" whole-state table).
public static class TrayWording
{
    public static string For(ServiceCondition c) => c switch
    {
        ServiceCondition.Watching => Words.T("見張り中"),
        ServiceCondition.Partial => Words.T("一部見張れていない"),
        ServiceCondition.Alert => Words.T("警戒中"),
        ServiceCondition.Confirming => Words.T("確認中"),
        ServiceCondition.Allowing => Words.T("許し中"),
        ServiceCondition.Cleaning => Words.T("片付け中"),
        ServiceCondition.Paused => Words.T("停止中"),
        ServiceCondition.Disconnected => Words.T("止まっている"),
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    // NotifyIcon.Text accepts at most 127 characters.
    public static string TooltipFor(ServiceCondition c) => "CC Canary: " + For(c);

    public static string ForLostConnection => For(ServiceCondition.Disconnected);
}
