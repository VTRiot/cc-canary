using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

public class SettledOpponentTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private static StatusResponse Answer(params StoppedParty[] parties) =>
        new(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, [], "t", T0, parties, "Unique");

    private static StoppedParty Party(int pid, bool frozen, string? resolution = null) =>
        new("rm.exe", pid, T0, "主", frozen, null, resolution);

    [Fact]
    public void A_settled_opponent_is_not_counted_as_found_frozen_or_unstoppable()
    {
        var f = DetectionFactsReader.From(Answer(Party(1, true), Party(2, false, StoppedParty.ResolvedTerminated), Party(3, false)))!;
        Assert.Equal(2, f.Found);       // 1 and 3 still need a person
        Assert.Equal(1, f.Frozen);
        Assert.Single(f.Unstoppable);   // 3 only
        Assert.Equal(3, f.Stopped!.Count);   // all three still appear as lines
    }

    [Fact]
    public void The_opponent_line_says_how_it_was_settled_and_not_that_it_is_frozen()
    {
        var lines = DetectionViewModel.BuildOpponents([Party(1, false, StoppedParty.ResolvedUnfrozen), Party(2, true)], TimeZoneInfo.Utc);
        Assert.Contains("フリーズを解除しました", lines[0]);
        Assert.DoesNotContain("フリーズを確認", lines[0]);
        Assert.Contains("フリーズを確認しました", lines[1]);
    }

    [Fact]
    public void IsSettled_follows_Resolution()
    {
        Assert.False(Party(1, true).IsSettled);
        Assert.True(Party(1, false, StoppedParty.ResolvedGone).IsSettled);
    }

    [Fact]
    public void The_confirm_button_is_the_one_the_window_offers_when_everything_is_frozen()
    {
        var f = DetectionFactsReader.From(Answer(Party(1, true)))!;
        var vm = DetectionViewModel.From(f, TimeZoneInfo.Utc);
        Assert.Contains(DetectionViewModel.ConfirmButton, vm.Buttons);
    }
}
