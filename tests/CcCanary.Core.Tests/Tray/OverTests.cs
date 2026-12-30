using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// 1.5.1: a detection that is over offers no button and says so.
public class OverTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 10, 0, 0, TimeSpan.Zero);

    private static DetectionViewModel View(ServiceCondition condition, string? resolution, PlaceState place = PlaceState.P2Watching) =>
        DetectionViewModel.From(DetectionFactsReader.From(new StatusResponse(default, condition, default, [new PlaceStatus("p", place)], "t", T0,
            [new StoppedParty("rm.exe", 7, T0, "主", false, null, resolution)], "Unique")), TimeZoneInfo.Utc);

    [Fact]
    public void When_all_is_dealt_with_the_buttons_are_gone_and_the_words_are_final()
    {
        var vm = View(ServiceCondition.Watching, StoppedParty.ResolvedTerminated);
        Assert.Empty(vm.Buttons);
        Assert.Equal("片付きました。このウィンドウは閉じて構いません", vm.StopLine);
        var line = Assert.Single(vm.Opponents!);
        Assert.EndsWith("終了しました", line);
        Assert.DoesNotContain("人の確認", line);
    }

    [Theory]
    [InlineData(ServiceCondition.Alert, StoppedParty.ResolvedTerminated, PlaceState.P2Watching)]   // 警戒中 with nobody: the only way out of P6
    [InlineData(ServiceCondition.Confirming, StoppedParty.ResolvedTerminated, PlaceState.P2Watching)]
    [InlineData(ServiceCondition.Watching, StoppedParty.ResolvedTerminated, PlaceState.P6RangCleaning)]
    [InlineData(ServiceCondition.Watching, null, PlaceState.P2Watching)]
    public void Until_then_the_buttons_stay(ServiceCondition condition, string? resolution, PlaceState place) =>
        Assert.Equal(3, View(condition, resolution, place).Buttons.Count);
}
