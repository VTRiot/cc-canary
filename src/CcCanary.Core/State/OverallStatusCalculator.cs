namespace CcCanary.Core.State;

// Design doc "状態と画面": the whole-product state in the doc's own words (8 rows), applied top to bottom.
public enum ServiceCondition
{
    Disconnected,   // 止まっている (the screen cannot reach the service)
    Cleaning,       // 片付け中 (remove-place / uninstall running)
    Paused,         // 停止中
    Alert,          // 警戒中
    Confirming,     // 確認中
    Allowing,       // 許し中
    Partial,        // 一部見張れていない
    Watching,       // 見張り中
}

public enum TrayIcon { Watching, Caution, Alert, Stopped }

// PriorState: for a place being re-inspected (P1) during a periodic/redo inspection, the state it had before.
// docs/10 S2: "定期・やり直しの時は前の状態のまま". A P1 without a prior P2/P3 (startup, new place) counts as unknown.
public readonly record struct PlaceSnapshot(PlaceState State, PlaceState? PriorState = null);

public sealed record ServiceFacts
{
    public bool ScreenConnected { get; init; } = true;
    public bool CleanupRunning { get; init; }
    public bool PausedWithinLimit { get; init; }
    // Some opponent (frozen process etc.) is not yet "済み".
    public bool UnfinishedSubjects { get; init; }
    // A detection's cleanup survives from before (e.g. after a restart), with no place in P6 to show it.
    public bool CleanupResidual { get; init; }
    // A decoy rang and the detection is being judged (up to 3 s).
    public bool JudgingDetection { get; init; }
    // The startup inspection (S2 at boot) has not finished.
    public bool StartupInspectionRunning { get; init; }
}

public readonly record struct OverallStatus(OverallState Id, ServiceCondition Condition, TrayIcon Tray);

public static class OverallStatusCalculator
{
    public static OverallStatus Compute(IReadOnlyCollection<PlaceSnapshot> places, ServiceFacts facts)
    {
        var condition = ComputeCondition(places, facts);
        // Cleaning is a transient state between S3..S6: its S-ID is the one underneath.
        var idCondition = condition == ServiceCondition.Cleaning
            ? ComputeCondition(places, facts with { CleanupRunning = false })
            : condition;
        var id = idCondition switch
        {
            ServiceCondition.Disconnected => OverallState.S7Disconnected,
            ServiceCondition.Paused => OverallState.S6Paused,
            ServiceCondition.Alert or ServiceCondition.Confirming or ServiceCondition.Allowing => OverallState.S5Alert,
            ServiceCondition.Partial => facts.StartupInspectionRunning ? OverallState.S2Inspecting : OverallState.S4PartiallyWatching,
            ServiceCondition.Watching => OverallState.S3Watching,
            _ => OverallState.S4PartiallyWatching,
        };
        return new OverallStatus(id, condition, TrayFor(condition));
    }

    public static ServiceCondition ComputeCondition(IReadOnlyCollection<PlaceSnapshot> places, ServiceFacts facts)
    {
        var eff = places.Where(p => p.State != PlaceState.P0NotListed).Select(Effective).ToList();

        if (!facts.ScreenConnected) return ServiceCondition.Disconnected;
        if (facts.CleanupRunning) return ServiceCondition.Cleaning;
        if (facts.PausedWithinLimit) return ServiceCondition.Paused;
        if (facts.UnfinishedSubjects || facts.CleanupResidual || eff.Contains(PlaceState.P6RangCleaning))
            return ServiceCondition.Alert;
        if (facts.JudgingDetection) return ServiceCondition.Confirming;
        if (eff.Contains(PlaceState.P5Allowing)) return ServiceCondition.Allowing;
        // Provisional: with no place at all nothing is watched, so it is "partial", not "watching".
        if (facts.StartupInspectionRunning || eff.Count == 0
            || eff.Any(s => s is PlaceState.P1Inspecting or PlaceState.P3PartialGap
                              or PlaceState.P4CannotPlace or PlaceState.P7Unknown))
            return ServiceCondition.Partial;
        return ServiceCondition.Watching;
    }

    public static TrayIcon TrayFor(ServiceCondition c) => c switch
    {
        ServiceCondition.Watching => TrayIcon.Watching,
        ServiceCondition.Alert or ServiceCondition.Confirming => TrayIcon.Alert,
        ServiceCondition.Disconnected or ServiceCondition.Paused => TrayIcon.Stopped,
        _ => TrayIcon.Caution, // Cleaning, Allowing, Partial
    };

    private static PlaceState Effective(PlaceSnapshot p) =>
        p.State == PlaceState.P1Inspecting && p.PriorState is PlaceState.P2Watching or PlaceState.P3PartialGap
            ? p.PriorState!.Value
            : p.State;
}
