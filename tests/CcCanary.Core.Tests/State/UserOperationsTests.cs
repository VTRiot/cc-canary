using CcCanary.Core.State;
using static CcCanary.Core.State.Availability;
using static CcCanary.Core.State.ServiceCondition;
using static CcCanary.Core.State.UserOperation;

namespace CcCanary.Core.Tests.State;

public class UserOperationsTests
{
    // The design doc's table "全体の状態 ＼ 操作", all 8 rows x 5 columns, written out cell by cell.
    // Column order: Stop, Resume, AddPlace, RemovePlace, Uninstall.
    private static readonly Dictionary<ServiceCondition, Availability[]> Expected = new()
    {
        [Watching]     = [Allowed, NotApplicable, Allowed, Allowed, Allowed],
        [Partial]      = [Allowed, NotApplicable, Allowed, Allowed, Allowed],
        [Paused]       = [AllowedReselectLimit, Allowed, AllowedPlacesOnly, Allowed, Allowed],
        [Allowing]     = [Refused, NotApplicable, Allowed, AllowedExceptAllowingPlaces, Allowed],
        [Alert]        = [Refused, NotApplicable, Allowed, AllowedOnlyFailedPlaces, AllowedAfterHumanConfirmation],
        [Confirming]   = [WaitsThenDecide, NotApplicable, Waits, Waits, WaitsThenDecide],
        [Disconnected] = [Refused, Refused, Refused, Refused, AllowedWithoutService],
        [Cleaning]     = [Waits, NotApplicable, Waits, Waits, Waits],
    };

    public static TheoryData<ServiceCondition, UserOperation, Availability> Cells()
    {
        var d = new TheoryData<ServiceCondition, UserOperation, Availability>();
        var ops = new[] { StopWatching, ResumeWatching, AddPlace, RemovePlace, Uninstall };
        foreach (var (c, row) in Expected)
            for (int i = 0; i < ops.Length; i++) d.Add(c, ops[i], row[i]);
        return d;
    }

    [Theory, MemberData(nameof(Cells))]
    public void EveryCellOfTheOperationTable(ServiceCondition c, UserOperation op, Availability expected) =>
        Assert.Equal(expected, UserOperations.Check(c, op));

    [Fact]
    public void TableCoversEveryConditionAndOperation()
    {
        Assert.Equal(Enum.GetValues<ServiceCondition>().Length, Expected.Count);
        Assert.All(Expected.Values, row => Assert.Equal(Enum.GetValues<UserOperation>().Length, row.Length));
        Assert.Equal(40, Cells().Count());
    }

    [Fact]
    public void StopWaitsForTheStartupInspection()
    {
        Assert.Equal(Waits, UserOperations.Check(Partial, StopWatching, startupInspectionPending: true));
        Assert.Equal(Allowed, UserOperations.Check(Partial, StopWatching, startupInspectionPending: false));
    }

    [Fact]
    public void ResumeDuringACleanupStartedWhilePausedCancelsTheCleanup()
    {
        Assert.Equal(CancelsCleanupAndResumes, UserOperations.Check(Cleaning, ResumeWatching, cleaningStartedWhilePaused: true));
        Assert.Equal(NotApplicable, UserOperations.Check(Cleaning, ResumeWatching, cleaningStartedWhilePaused: false));
    }

    public static TheoryData<ServiceCondition, PlaceState, bool> RemoveCases() => new()
    {
        { Watching, PlaceState.P2Watching, true },
        { Partial, PlaceState.P3PartialGap, true },
        { Partial, PlaceState.P7Unknown, true },
        { Paused, PlaceState.P4CannotPlace, true },
        { Watching, PlaceState.P0NotListed, false },
        { Watching, PlaceState.P5Allowing, false },
        { Watching, PlaceState.P6RangCleaning, false },
        { Allowing, PlaceState.P2Watching, true },
        { Allowing, PlaceState.P5Allowing, false },
        { Allowing, PlaceState.P6RangCleaning, false },
        { Alert, PlaceState.P4CannotPlace, true },
        { Alert, PlaceState.P7Unknown, true },
        { Alert, PlaceState.P2Watching, false },
        { Alert, PlaceState.P3PartialGap, false },
        { Alert, PlaceState.P6RangCleaning, false },
        { Confirming, PlaceState.P4CannotPlace, false },
        { Cleaning, PlaceState.P2Watching, false },
        { Disconnected, PlaceState.P2Watching, false },
    };

    [Theory, MemberData(nameof(RemoveCases))]
    public void CanRemovePlace(ServiceCondition c, PlaceState p, bool expected) =>
        Assert.Equal(expected, UserOperations.CanRemovePlace(c, p));
}
