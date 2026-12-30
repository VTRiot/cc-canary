using CcCanary.Core.State;
using static CcCanary.Core.State.PlaceState;

namespace CcCanary.Core.Tests.State;

public class OverallStatusCalculatorTests
{
    private static PlaceSnapshot[] Ps(params PlaceState[] s) => s.Select(x => new PlaceSnapshot(x)).ToArray();
    private static readonly ServiceFacts Normal = new();

    [Fact]
    public void AllPlacesWatching_IsS3WithWatchingTray()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching, P2Watching), Normal);
        Assert.Equal(new OverallStatus(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching), r);
    }

    [Theory]
    [InlineData(P3PartialGap)]
    [InlineData(P4CannotPlace)]
    [InlineData(P7Unknown)]
    [InlineData(P1Inspecting)] // startup / new place: not yet known
    public void AnyPlaceNotWatching_IsS4WithCautionTray(PlaceState bad)
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching, bad), Normal);
        Assert.Equal(new OverallStatus(OverallState.S4PartiallyWatching, ServiceCondition.Partial, TrayIcon.Caution), r);
    }

    [Fact]
    public void PlacesNotListedAreIgnored()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching, P0NotListed), Normal);
        Assert.Equal(ServiceCondition.Watching, r.Condition);
    }

    [Fact]
    public void NoPlacesAtAll_IsPartialNotWatching_Provisional()
    {
        var r = OverallStatusCalculator.Compute(Ps(), Normal);
        Assert.Equal(ServiceCondition.Partial, r.Condition);
    }

    [Theory]
    [InlineData(P2Watching, P2Watching)]
    [InlineData(P3PartialGap, P3PartialGap)]
    public void RecheckKeepsThePreviousStateOfThatPlace(PlaceState prior, PlaceState expectedLike)
    {
        // docs/10 S2: periodic/redo inspection keeps the previous state.
        var places = new[] { new PlaceSnapshot(P2Watching), new PlaceSnapshot(P1Inspecting, prior) };
        var r = OverallStatusCalculator.Compute(places, Normal);
        Assert.Equal(expectedLike == P2Watching ? ServiceCondition.Watching : ServiceCondition.Partial, r.Condition);
    }

    [Theory]
    [InlineData(P4CannotPlace)]
    [InlineData(P7Unknown)]
    [InlineData(null)]
    public void RecheckWithoutAWatchedPriorIsUnknown(PlaceState? prior)
    {
        var places = new[] { new PlaceSnapshot(P2Watching), new PlaceSnapshot(P1Inspecting, prior) };
        Assert.Equal(ServiceCondition.Partial, OverallStatusCalculator.Compute(places, Normal).Condition);
    }

    [Fact]
    public void StartupInspectionRunning_IsS2AndCautionEvenIfEverythingLooksFine()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { StartupInspectionRunning = true });
        Assert.Equal(new OverallStatus(OverallState.S2Inspecting, ServiceCondition.Partial, TrayIcon.Caution), r);
    }

    [Fact]
    public void PlaceInP6_IsS5Alert()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching, P6RangCleaning), Normal);
        Assert.Equal(new OverallStatus(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert), r);
    }

    [Fact]
    public void UnfinishedSubjectsKeepAlertEvenWhenOnlyAllowanceRemains()
    {
        var r = OverallStatusCalculator.Compute(Ps(P5Allowing), Normal with { UnfinishedSubjects = true });
        Assert.Equal(ServiceCondition.Alert, r.Condition);
    }

    [Fact]
    public void ResidualCleanupAfterRestart_IsAlert()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { CleanupResidual = true });
        Assert.Equal(ServiceCondition.Alert, r.Condition);
    }

    [Fact]
    public void OnlyAllowanceRemaining_IsAllowingS5WithCautionTray()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching, P5Allowing), Normal);
        Assert.Equal(new OverallStatus(OverallState.S5Alert, ServiceCondition.Allowing, TrayIcon.Caution), r);
    }

    [Fact]
    public void Judging_IsConfirmingS5WithAlertTray()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { JudgingDetection = true });
        Assert.Equal(new OverallStatus(OverallState.S5Alert, ServiceCondition.Confirming, TrayIcon.Alert), r);
    }

    [Fact]
    public void Paused_IsS6StoppedTray()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { PausedWithinLimit = true });
        Assert.Equal(new OverallStatus(OverallState.S6Paused, ServiceCondition.Paused, TrayIcon.Stopped), r);
    }

    [Fact]
    public void ScreenNotConnected_IsS7StoppedTray()
    {
        var r = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { ScreenConnected = false });
        Assert.Equal(new OverallStatus(OverallState.S7Disconnected, ServiceCondition.Disconnected, TrayIcon.Stopped), r);
    }

    [Fact]
    public void CleaningIsCautionAndKeepsTheUnderlyingSId()
    {
        var watching = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { CleanupRunning = true });
        Assert.Equal(new OverallStatus(OverallState.S3Watching, ServiceCondition.Cleaning, TrayIcon.Caution), watching);
        var paused = OverallStatusCalculator.Compute(Ps(P2Watching), Normal with { CleanupRunning = true, PausedWithinLimit = true });
        Assert.Equal(new OverallStatus(OverallState.S6Paused, ServiceCondition.Cleaning, TrayIcon.Caution), paused);
    }

    // The table is applied top to bottom, first hit wins.
    [Fact]
    public void RowOrder_DisconnectedBeatsCleaningBeatsPausedBeatsAlertBeatsConfirmingBeatsAllowing()
    {
        var places = Ps(P6RangCleaning, P5Allowing, P3PartialGap);
        var all = new ServiceFacts { CleanupRunning = true, PausedWithinLimit = true, UnfinishedSubjects = true, JudgingDetection = true };
        Assert.Equal(ServiceCondition.Cleaning, OverallStatusCalculator.ComputeCondition(places, all));
        Assert.Equal(ServiceCondition.Disconnected, OverallStatusCalculator.ComputeCondition(places, all with { ScreenConnected = false }));
        Assert.Equal(ServiceCondition.Paused, OverallStatusCalculator.ComputeCondition(places, all with { CleanupRunning = false }));
        Assert.Equal(ServiceCondition.Alert, OverallStatusCalculator.ComputeCondition(places, all with { CleanupRunning = false, PausedWithinLimit = false }));
        Assert.Equal(ServiceCondition.Confirming,
            OverallStatusCalculator.ComputeCondition(Ps(P5Allowing, P3PartialGap), new ServiceFacts { JudgingDetection = true }));
        Assert.Equal(ServiceCondition.Allowing, OverallStatusCalculator.ComputeCondition(Ps(P5Allowing, P3PartialGap), Normal));
    }

    [Theory]
    [InlineData(ServiceCondition.Watching, TrayIcon.Watching)]
    [InlineData(ServiceCondition.Partial, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Allowing, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Cleaning, TrayIcon.Caution)]
    [InlineData(ServiceCondition.Alert, TrayIcon.Alert)]
    [InlineData(ServiceCondition.Confirming, TrayIcon.Alert)]
    [InlineData(ServiceCondition.Paused, TrayIcon.Stopped)]
    [InlineData(ServiceCondition.Disconnected, TrayIcon.Stopped)]
    public void TrayMatchesTheTable(ServiceCondition c, TrayIcon expected) =>
        Assert.Equal(expected, OverallStatusCalculator.TrayFor(c));
}
