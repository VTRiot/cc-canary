using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

// Builds DetectionFacts from the service's answer (StatusResponse.Stopped / Attribution).
// Provisional choices (no field carries them yet):
//  - ConfirmedAt / CountedUntil = AnsweredAt (the answer has no separate confirmation time).
//  - Count = "件数不明" (the service sends no counts yet), MaxPerSecond = null, Classification = null.
//  - An opponent whose freeze was not confirmed is an UnstoppableSubject with reason Unknown; its Note goes along and NoteWording turns it into the words shown.
//  - The same process (Pid + StartedAt) listed twice counts once; a row that is not settled wins over a settled one (B63-2: one that rang again is not hidden behind its earlier settled row), then a frozen one over a not-frozen one.
//  - An opponent a person already settled (ended / unfrozen, StoppedParty.Resolution) is still listed as a line but is not counted as found / frozen / unstoppable:
//    the counts and the "cannot stop" cards are about what still needs a person.
// Returns null when the service has handled no ring (Stopped empty and Attribution null).
public static class DetectionFactsReader
{
    public static DetectionFacts? From(StatusResponse? r)
    {
        if (r == null) return null;
        var parties = (r.Stopped ?? [])
            .GroupBy(p => (p.Pid, p.StartedAt))
            .Select(g => g.OrderBy(p => p.IsSettled).ThenByDescending(p => p.Frozen).First())
            .ToList();
        var totals = r.StoppedTotals;   // rows were left out of the answer: the counts come from the service
        if (parties.Count == 0 && totals is null && string.IsNullOrWhiteSpace(r.Attribution)) return null;

        var active = parties.Where(p => !p.IsSettled).ToList();
        var unstoppable = active.Where(p => !p.Frozen)
            .Select(p => new UnstoppableSubject(p.Name, UnstoppableReason.Unknown, p.Note)).ToList();
        return new DetectionFacts(
            totals?.Open ?? active.Count, totals?.OpenFrozen ?? active.Count(p => p.Frozen), r.AnsweredAt,
            new CountRecord(false, false, 0, 0, null), r.AnsweredAt, null, null, unstoppable,
            parties, string.IsNullOrWhiteSpace(r.Attribution) ? null : r.Attribution, totals, r.OpenedOnly == true, IsOver(r));
    }

    /// <summary>1.5.1: nothing is left for a person to do. One place for the tray, the detection window and the confirmation: not "警戒中" / "確認中" / "片付け中", no unsettled opponent, no place waiting to be cleaned (P6).</summary>
    public static bool IsOver(StatusResponse r) =>
        r.Condition is ServiceCondition.Watching or ServiceCondition.Partial or ServiceCondition.Paused or ServiceCondition.Allowing
        && !(r.Stopped ?? []).Any(p => !p.IsSettled) && r.StoppedTotals is not { Open: > 0 }
        && r.Places.All(p => p.State != PlaceState.P6RangCleaning);
}
