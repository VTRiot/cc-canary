namespace CcCanary.Core.State;

public enum PlaceEvent
{
    AddPlace,               // P0 -> P1
    InspectionPassed,       // P1 -> P2
    InspectionHasGaps,      // P1 -> P3
    InspectionCannotPlace,  // P1 -> P4
    RecheckRequested,       // every 10 minutes / "inspect again"
    DecoyTriggered,         // a decoy rang
    AllowIntendedDeletion,  // P6 -> P5
    AllowEnded,             // P5 -> P1
    DecoysReplaced,         // P6 -> P1 (cleanup re-placed the decoys)
    RemovePlace,            // remove from the list -> P0
    PlaceVanished,          // the place was deleted/moved or the drive went away -> P7
    RemoveAborted,          // the removal cleanup stopped: the place stays in the list as it was
}

// Pure transition rules for one place. Source: docs/10 section 2 (figure + the table "figures not drawn").
public static class PlaceTransitions
{
    private static readonly Dictionary<(PlaceState, PlaceEvent), PlaceState> Table = Build();

    private static Dictionary<(PlaceState, PlaceEvent), PlaceState> Build()
    {
        var t = new Dictionary<(PlaceState, PlaceEvent), PlaceState>();
        void Add(PlaceState from, PlaceEvent ev, PlaceState to) => t.Add((from, ev), to);

        // --- the figure ---
        Add(PlaceState.P0NotListed, PlaceEvent.AddPlace, PlaceState.P1Inspecting);
        Add(PlaceState.P1Inspecting, PlaceEvent.InspectionPassed, PlaceState.P2Watching);
        Add(PlaceState.P1Inspecting, PlaceEvent.InspectionHasGaps, PlaceState.P3PartialGap);
        Add(PlaceState.P1Inspecting, PlaceEvent.InspectionCannotPlace, PlaceState.P4CannotPlace);
        Add(PlaceState.P2Watching, PlaceEvent.RecheckRequested, PlaceState.P1Inspecting);
        Add(PlaceState.P3PartialGap, PlaceEvent.RecheckRequested, PlaceState.P1Inspecting);
        Add(PlaceState.P2Watching, PlaceEvent.DecoyTriggered, PlaceState.P6RangCleaning);
        Add(PlaceState.P6RangCleaning, PlaceEvent.AllowIntendedDeletion, PlaceState.P5Allowing);
        Add(PlaceState.P5Allowing, PlaceEvent.AllowEnded, PlaceState.P1Inspecting);
        Add(PlaceState.P6RangCleaning, PlaceEvent.DecoysReplaced, PlaceState.P1Inspecting);

        // --- the table "figures not drawn" ---
        foreach (var s in new[] { PlaceState.P1Inspecting, PlaceState.P2Watching, PlaceState.P3PartialGap,
                                  PlaceState.P4CannotPlace, PlaceState.P7Unknown })
            Add(s, PlaceEvent.RemovePlace, PlaceState.P0NotListed);
        // P5 and P6 cannot be removed (no entry).
        foreach (var s in new[] { PlaceState.P2Watching, PlaceState.P3PartialGap, PlaceState.P4CannotPlace,
                                  PlaceState.P5Allowing, PlaceState.P6RangCleaning })
            Add(s, PlaceEvent.PlaceVanished, PlaceState.P7Unknown);
        Add(PlaceState.P3PartialGap, PlaceEvent.DecoyTriggered, PlaceState.P6RangCleaning);
        foreach (var s in new[] { PlaceState.P1Inspecting, PlaceState.P2Watching, PlaceState.P3PartialGap,
                                  PlaceState.P4CannotPlace, PlaceState.P5Allowing, PlaceState.P6RangCleaning,
                                  PlaceState.P7Unknown })
            Add(s, PlaceEvent.RemoveAborted, s);

        // --- provisional (docs gap) ---
        // P4 and P7 recover through an inspection (a transient failure must not strand a place until the user removes it).
        Add(PlaceState.P4CannotPlace, PlaceEvent.RecheckRequested, PlaceState.P1Inspecting);
        Add(PlaceState.P7Unknown, PlaceEvent.RecheckRequested, PlaceState.P1Inspecting);
        // A decoy can ring while a place is being re-inspected (the watch continues), and a new detection
        // in a place already cleaning stays cleaning ("途中で新しい検知").
        Add(PlaceState.P1Inspecting, PlaceEvent.DecoyTriggered, PlaceState.P6RangCleaning);
        Add(PlaceState.P6RangCleaning, PlaceEvent.DecoyTriggered, PlaceState.P6RangCleaning);
        // The place was found gone while it was being inspected (P1 is where every inspection starts, including the startup one).
        Add(PlaceState.P1Inspecting, PlaceEvent.PlaceVanished, PlaceState.P7Unknown);
        // A place that failed its inspection (e.g. became unwritable) may still hold working decoys: a ring there is still a detection.
        Add(PlaceState.P4CannotPlace, PlaceEvent.DecoyTriggered, PlaceState.P6RangCleaning);
        return t;
    }

    public static Transition<PlaceState> Next(PlaceState current, PlaceEvent ev) =>
        Table.TryGetValue((current, ev), out var next)
            ? Transition<PlaceState>.Ok(next)
            : Transition<PlaceState>.Rejected(current);
}
