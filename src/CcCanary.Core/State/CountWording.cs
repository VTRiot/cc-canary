namespace CcCanary.Core.State;

public enum CountWordingKind { SuccessAndFailure, AttemptsOnly, UnknownWithNotifications, Unknown }

// What the interval's records say. ETW (who deleted what) and folder-change notifications are different units:
// they are never added together and never described as a lower bound.
public readonly record struct CountRecord(
    bool EtwIntact,         // ETW has no gap or delay in this interval
    bool OutcomeKnown,      // success/failure is known (only meaningful when EtwIntact)
    int Attempts,           // t (only used when EtwIntact)
    int Failures,           // f (only used when EtwIntact and OutcomeKnown)
    int? NotificationCount);// u; null = notifications are missing too

public readonly record struct CountWordingResult(CountWordingKind Kind, string Text);

// Design doc "数える・分類・証拠": the 4-row table of what the screen says about counts.
public static class CountWording
{
    public static CountWordingResult Choose(CountRecord r)
    {
        if (r.EtwIntact)
        {
            if (r.Attempts < 0) throw new ArgumentOutOfRangeException(nameof(r), "Attempts must not be negative.");
            if (r.OutcomeKnown)
            {
                if (r.Failures < 0 || r.Failures > r.Attempts)
                    throw new ArgumentOutOfRangeException(nameof(r), "Failures must be between 0 and Attempts.");
                var s = r.Attempts - r.Failures;
                return new(CountWordingKind.SuccessAndFailure,
                    $"成功 {s} 件（試み {r.Attempts} 件のうち失敗 {r.Failures} 件）");
            }
            return new(CountWordingKind.AttemptsOnly, $"試み {r.Attempts} 件");
        }
        if (r.NotificationCount is int u)
        {
            if (u < 0) throw new ArgumentOutOfRangeException(nameof(r), "NotificationCount must not be negative.");
            return new(CountWordingKind.UnknownWithNotifications, $"件数不明（通知は {u} 件）");
        }
        return new(CountWordingKind.Unknown, "件数不明");
    }
}
