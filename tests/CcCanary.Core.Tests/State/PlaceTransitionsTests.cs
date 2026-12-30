using CcCanary.Core.State;
using static CcCanary.Core.State.PlaceState;
using static CcCanary.Core.State.PlaceEvent;

namespace CcCanary.Core.Tests.State;

public class PlaceTransitionsTests
{
    private static readonly (PlaceState From, PlaceEvent Ev, PlaceState To)[] DocEdges =
    [
        // figure
        (P0NotListed, AddPlace, P1Inspecting),
        (P1Inspecting, InspectionPassed, P2Watching),
        (P1Inspecting, InspectionHasGaps, P3PartialGap),
        (P1Inspecting, InspectionCannotPlace, P4CannotPlace),
        (P2Watching, RecheckRequested, P1Inspecting),
        (P3PartialGap, RecheckRequested, P1Inspecting),
        (P2Watching, DecoyTriggered, P6RangCleaning),
        (P6RangCleaning, AllowIntendedDeletion, P5Allowing),
        (P5Allowing, AllowEnded, P1Inspecting),
        (P6RangCleaning, DecoysReplaced, P1Inspecting),
        // table "figures not drawn": remove (P1-P4, P7 -> P0)
        (P1Inspecting, RemovePlace, P0NotListed),
        (P2Watching, RemovePlace, P0NotListed),
        (P3PartialGap, RemovePlace, P0NotListed),
        (P4CannotPlace, RemovePlace, P0NotListed),
        (P7Unknown, RemovePlace, P0NotListed),
        // P2-P6 -> P7
        (P2Watching, PlaceVanished, P7Unknown),
        (P3PartialGap, PlaceVanished, P7Unknown),
        (P4CannotPlace, PlaceVanished, P7Unknown),
        (P5Allowing, PlaceVanished, P7Unknown),
        (P6RangCleaning, PlaceVanished, P7Unknown),
        // P3 -> P6
        (P3PartialGap, DecoyTriggered, P6RangCleaning),
        // P1-P7 stay as they were when a removal cleanup aborts
        (P1Inspecting, RemoveAborted, P1Inspecting),
        (P2Watching, RemoveAborted, P2Watching),
        (P3PartialGap, RemoveAborted, P3PartialGap),
        (P4CannotPlace, RemoveAborted, P4CannotPlace),
        (P5Allowing, RemoveAborted, P5Allowing),
        (P6RangCleaning, RemoveAborted, P6RangCleaning),
        (P7Unknown, RemoveAborted, P7Unknown),
    ];

    private static readonly (PlaceState From, PlaceEvent Ev, PlaceState To)[] ProvisionalEdges =
    [
        (P4CannotPlace, RecheckRequested, P1Inspecting),
        (P7Unknown, RecheckRequested, P1Inspecting),
        (P1Inspecting, DecoyTriggered, P6RangCleaning),
        (P6RangCleaning, DecoyTriggered, P6RangCleaning),
        (P1Inspecting, PlaceVanished, P7Unknown),
        (P4CannotPlace, DecoyTriggered, P6RangCleaning),
    ];

    public static TheoryData<PlaceState, PlaceEvent, PlaceState> DocData()
    {
        var d = new TheoryData<PlaceState, PlaceEvent, PlaceState>();
        foreach (var e in DocEdges) d.Add(e.From, e.Ev, e.To);
        return d;
    }

    public static TheoryData<PlaceState, PlaceEvent, PlaceState> ProvisionalData()
    {
        var d = new TheoryData<PlaceState, PlaceEvent, PlaceState>();
        foreach (var e in ProvisionalEdges) d.Add(e.From, e.Ev, e.To);
        return d;
    }

    [Theory, MemberData(nameof(DocData))]
    public void EveryArrowInDocs10Passes(PlaceState from, PlaceEvent ev, PlaceState to)
    {
        var r = PlaceTransitions.Next(from, ev);
        Assert.True(r.Accepted);
        Assert.Equal(to, r.State);
    }

    [Theory, MemberData(nameof(ProvisionalData))]
    public void ProvisionalArrowsPass(PlaceState from, PlaceEvent ev, PlaceState to)
    {
        var r = PlaceTransitions.Next(from, ev);
        Assert.True(r.Accepted);
        Assert.Equal(to, r.State);
    }

    [Fact]
    public void EveryPairNotInTheTableIsRejectedAndLeavesTheStateAlone()
    {
        var all = DocEdges.Concat(ProvisionalEdges).ToArray();
        Assert.Equal(all.Length, all.Select(e => (e.From, e.Ev)).Distinct().Count());
        var allowed = all.Select(e => (e.From, e.Ev)).ToHashSet();
        int rejected = 0;
        foreach (var s in Enum.GetValues<PlaceState>())
            foreach (var ev in Enum.GetValues<PlaceEvent>())
            {
                if (allowed.Contains((s, ev))) continue;
                var r = PlaceTransitions.Next(s, ev);
                Assert.False(r.Accepted, $"{s} + {ev} must be rejected");
                Assert.Equal(s, r.State);
                rejected++;
            }
        Assert.Equal(8 * 12 - all.Length, rejected);
    }

    [Theory]
    [InlineData(P5Allowing)]
    [InlineData(P6RangCleaning)]
    public void AllowingAndCleaningPlacesCannotBeRemoved(PlaceState s) =>
        Assert.False(PlaceTransitions.Next(s, RemovePlace).Accepted);

    [Fact]
    public void ListedPlaceCannotBeAddedAgain() =>
        Assert.False(PlaceTransitions.Next(P2Watching, AddPlace).Accepted);

    [Fact]
    public void AllowEndedGoesBackToInspectionNotWatching()
    {
        // P5 -> P2 has no arrow: the decoys are checked again after an allowance.
        Assert.Equal(P1Inspecting, PlaceTransitions.Next(P5Allowing, AllowEnded).State);
        Assert.False(PlaceTransitions.Next(P5Allowing, InspectionPassed).Accepted);
    }
}
