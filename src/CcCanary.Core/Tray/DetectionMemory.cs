using System.Globalization;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

// What the detection window shows while the service does not answer (1.3.4, U2): the last known facts stay, with the buttons, and the time they were true is said.
// Only an answer can take them away: one that came and has no detection. A "確認中" answer that lists nobody does not throw away the ones stopped before.
public sealed class DetectionMemory
{
    public const string WaitingWords = "見張りのサービスの答えを待っています";
    public const string ConfirmingWords = "見張りのサービスは確認中です";

    private DetectionFacts? _facts;
    private string? _old;   // why the kept facts may be old (null: they are the latest answer)

    /// <summary>There is something of a detection to show (also while no answer comes).</summary>
    public bool IsKeeping => _facts is not null;

    /// <summary>Takes one poll: the answer, or that none came (null or not Ok).</summary>
    public void Take(StatusReadResult? r)
    {
        if (r is not { IsOk: true })
        {
            _old = WaitingWords;
            return;
        }
        var answer = r.Response!;
        if (answer.Condition == ServiceCondition.Confirming && answer.Stopped is null or { Count: 0 } && answer.StoppedTotals is null && _facts is { Found: > 0 })
        {
            _old = ConfirmingWords;
            if (answer.OpenedOnly != true) _facts = _facts with { OpenedOnly = false };   // 1.4.1: the kept facts must not go on saying "only opened" when the answer no longer does
            return;
        }
        _facts = DetectionFactsReader.From(answer);
        _old = null;
    }

    /// <summary>The detection is over and its screen is closed: nothing is kept (T79).</summary>
    public void Forget() => (_facts, _old) = (null, null);

    /// <summary>What the window shows now (nothing is changed by asking).</summary>
    public DetectionViewModel View(TimeZoneInfo tz)
    {
        var vm = DetectionViewModel.From(_facts, tz);
        if (_facts is null || _old is null) return vm;
        var at = TimeZoneInfo.ConvertTime(_facts.ConfirmedAt, tz).ToString("HH:mm", CultureInfo.InvariantCulture);
        return vm with { StaleLine = _old + "（" + at + " の時点の内容です）" };
    }
}
