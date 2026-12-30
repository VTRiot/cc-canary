namespace CcCanary.Core.State;

public enum OverallEvent
{
    Install,                // S0 -> S1
    PlacesDecided,          // S1 -> S2 (places chosen, decoys placed)
    InspectionPassed,       // S2 -> S3
    InspectionHasGaps,      // S2 -> S4
    RecheckRequested,       // every 10 minutes (provisional) or "inspect again"
    DecoyTriggered,         // a decoy rang and a detection was made
    CleanupFinished,        // cleanup after a detection ended
    RestartCleanupPending,  // after a restart, cleanup from before is still pending
    StopWatching,           // user stops watching (also "stop again" to re-choose the limit)
    ResumeRequested,        // user resumes
    StopLimitReached,       // the stop time limit passed
    MachineRestarted,       // PC restarted / service restarted
    Uninstall,
    ConnectionLost,         // the screen lost the service
}

// Pure transition rules for the whole-product state. Source: docs/10 section 1 (figure + the table
// "figures not drawn") and the user-operation table in the design doc.
public static class OverallTransitions
{
    private static readonly Dictionary<(OverallState, OverallEvent), OverallState> Table = Build();

    private static Dictionary<(OverallState, OverallEvent), OverallState> Build()
    {
        var t = new Dictionary<(OverallState, OverallEvent), OverallState>();
        void Add(OverallState from, OverallEvent ev, OverallState to) => t.Add((from, ev), to);

        // --- the figure ---
        Add(OverallState.S0NotInstalled, OverallEvent.Install, OverallState.S1FirstSetup);
        Add(OverallState.S1FirstSetup, OverallEvent.PlacesDecided, OverallState.S2Inspecting);
        Add(OverallState.S2Inspecting, OverallEvent.InspectionPassed, OverallState.S3Watching);
        Add(OverallState.S2Inspecting, OverallEvent.InspectionHasGaps, OverallState.S4PartiallyWatching);
        Add(OverallState.S3Watching, OverallEvent.RecheckRequested, OverallState.S2Inspecting);
        Add(OverallState.S4PartiallyWatching, OverallEvent.RecheckRequested, OverallState.S2Inspecting);
        Add(OverallState.S3Watching, OverallEvent.DecoyTriggered, OverallState.S5Alert);
        Add(OverallState.S4PartiallyWatching, OverallEvent.DecoyTriggered, OverallState.S5Alert);
        Add(OverallState.S5Alert, OverallEvent.CleanupFinished, OverallState.S2Inspecting);
        Add(OverallState.S2Inspecting, OverallEvent.RestartCleanupPending, OverallState.S5Alert);
        Add(OverallState.S3Watching, OverallEvent.StopWatching, OverallState.S6Paused);
        Add(OverallState.S6Paused, OverallEvent.ResumeRequested, OverallState.S2Inspecting);
        Add(OverallState.S6Paused, OverallEvent.StopLimitReached, OverallState.S2Inspecting);

        // --- the table "figures not drawn" ---
        Add(OverallState.S4PartiallyWatching, OverallEvent.StopWatching, OverallState.S6Paused);
        Add(OverallState.S6Paused, OverallEvent.StopWatching, OverallState.S6Paused); // re-choose the limit
        foreach (var s in new[] { OverallState.S2Inspecting, OverallState.S3Watching, OverallState.S4PartiallyWatching,
                                  OverallState.S5Alert, OverallState.S6Paused })
            Add(s, OverallEvent.MachineRestarted, OverallState.S2Inspecting);
        foreach (var s in new[] { OverallState.S2Inspecting, OverallState.S3Watching, OverallState.S4PartiallyWatching,
                                  OverallState.S5Alert, OverallState.S6Paused, OverallState.S7Disconnected })
            Add(s, OverallEvent.Uninstall, OverallState.S0NotInstalled);

        // --- S7: arrows not drawn in docs/10 (provisional: S7 is entered from any state that has a running service) ---
        foreach (var s in new[] { OverallState.S2Inspecting, OverallState.S3Watching, OverallState.S4PartiallyWatching,
                                  OverallState.S5Alert, OverallState.S6Paused })
            Add(s, OverallEvent.ConnectionLost, OverallState.S7Disconnected);

        // --- provisional (docs gap): detections are accepted while the service is watching.
        // S2 during a periodic/redo inspection keeps watching ("見張りを続けたまま確かめる"), and S5 accepts new detections.
        // During the startup inspection nothing watches, so the caller never sends this event there.
        Add(OverallState.S2Inspecting, OverallEvent.DecoyTriggered, OverallState.S5Alert);
        Add(OverallState.S5Alert, OverallEvent.DecoyTriggered, OverallState.S5Alert);
        return t;
    }

    public static Transition<OverallState> Next(OverallState current, OverallEvent ev) =>
        Table.TryGetValue((current, ev), out var next)
            ? Transition<OverallState>.Ok(next)
            : Transition<OverallState>.Rejected(current);

    // The screen got its connection back and asks the service for the state. The service's reported state is
    // adopted. Provisional: docs/10 draws no arrow out of S7; only a state that has a running service is accepted.
    public static Transition<OverallState> Reconnect(OverallState current, OverallState reported)
    {
        if (current != OverallState.S7Disconnected) return Transition<OverallState>.Rejected(current);
        return reported is OverallState.S2Inspecting or OverallState.S3Watching or OverallState.S4PartiallyWatching
                or OverallState.S5Alert or OverallState.S6Paused
            ? Transition<OverallState>.Ok(reported)
            : Transition<OverallState>.Rejected(current);
    }
}
