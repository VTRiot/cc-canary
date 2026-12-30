using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

public class StatusViewModelTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset T1240 = new(2026, 12, 9, 12, 40, 0, TimeSpan.Zero);

    private static StatusResponse Resp(ServiceCondition c, params PlaceStatus[] places) =>
        new(OverallState.S3Watching, c, TrayIcon.Watching, places, "0.1", T1240.AddSeconds(5));

    [Fact]
    public void Scene01_Watching_ShowsHeadlineRowsAndCounts()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Watching,
            new PlaceStatus(@"C:\Projects", PlaceState.P2Watching, 256, 256, T1240),
            new PlaceStatus(@"D:\Work\Reports", PlaceState.P2Watching, 256, 256, T1240.AddMinutes(-3))), Utc);

        Assert.Equal("見張り中", vm.Headline);
        Assert.True(vm.Connected);
        Assert.Equal("最後に確かめた時刻: 12:40", vm.LastCheckedLine);
        Assert.Equal(new StateCounts(2, 0, 0, 0), vm.Counts);
        Assert.Empty(vm.Gaps);
        Assert.Equal("Projects", vm.Rows[0].Name);
        Assert.Equal("Reports", vm.Rows[1].Name);
        Assert.Equal("見張れている", vm.Rows[0].StateName);
        Assert.Equal("256／256", vm.Rows[0].DecoyText);
        Assert.Equal("12:37", vm.Rows[1].CheckedText);
    }

    [Fact]
    public void A_drive_root_is_named_beside_its_path_and_only_the_written_root_is_one()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Watching,
            new PlaceStatus(@"Q:\", PlaceState.P2Watching, 256, 256, T1240),
            new PlaceStatus(@"q:\Data", PlaceState.P2Watching, 256, 256, T1240)), Utc);
        Assert.Equal(["Q ドライブの直下", "Data"], vm.Rows.Select(r => r.Name));
        Assert.Equal(@"Q:\", vm.Rows[0].Path);
        Assert.Equal("Q ドライブの直下", StatusViewModel.PlaceName("q:/"));
        foreach (var other in new[] { "Q:", @"Q:\Data", @"\\server\share\", @"\", "Q:\\\\", "" }) Assert.False(StatusViewModel.IsDriveRoot(other), other);
    }

    [Fact]
    public void Scene14_Partial_ListsGapsWithWhatTheNumbersShow()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Partial,
            new PlaceStatus(@"C:\Projects", PlaceState.P2Watching, 256, 256, T1240),
            new PlaceStatus(@"D:\Data", PlaceState.P3PartialGap, 255, 256, T1240),
            new PlaceStatus(@"E:\", PlaceState.P7Unknown, 0, 0, null),
            new PlaceStatus(@"F:\Old", PlaceState.P4CannotPlace, 0, 0, T1240)), Utc);

        Assert.Equal("一部見張れていない", vm.Headline);
        Assert.Equal(new StateCounts(1, 1, 1, 1), vm.Counts);
        Assert.Equal(3, vm.Gaps.Count);
        Assert.Equal("一部欠け", vm.Gaps[0].StateName);
        Assert.Equal("使える囮が 255／256 です", vm.Gaps[0].GapReason);
        Assert.Equal("不明", vm.Gaps[1].StateName);
        Assert.Equal("E ドライブの直下", vm.Gaps[1].Name); // a drive root is named by its drive
        Assert.Equal("未確認", vm.Gaps[1].DecoyText);
        Assert.Equal("未確認", vm.Gaps[1].CheckedText);
        Assert.Equal("見張れていない", vm.Gaps[2].StateName);
    }

    [Fact]
    public void Scene14_PartialWithAllDecoysUsable_PointsToNotificationOrEtw()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Partial,
            new PlaceStatus(@"D:\Data", PlaceState.P3PartialGap, 256, 256, T1240)), Utc);
        Assert.Contains("ETW", vm.Gaps[0].GapReason);
    }

    [Fact]
    public void Scene14_Disconnected_SaysServiceUnreachable()
    {
        foreach (var vm in new[]
        {
            StatusViewModel.FromResult(null, Utc),
            StatusViewModel.FromResult(new StatusReadResult(StatusReadKind.NotConnected, null, "x"), Utc),
            StatusViewModel.FromResult(new StatusReadResult(StatusReadKind.Timeout, null, "x"), Utc),
        })
        {
            Assert.Equal("止まっている", vm.Headline);
            Assert.False(vm.Connected);
            Assert.Equal("見張りのサービスに繋がりません", vm.Note);
            Assert.Empty(vm.Rows);
        }
    }

    [Fact]
    public void AllowingAndCleaningPlaces_AreNotGaps()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Allowing,
            new PlaceStatus(@"C:\A", PlaceState.P5Allowing, 256, 256, T1240),
            new PlaceStatus(@"C:\B", PlaceState.P6RangCleaning, 200, 256, T1240)), Utc);
        Assert.Equal("許し中", vm.Headline);
        Assert.Empty(vm.Gaps);
        Assert.Equal(new StateCounts(0, 0, 0, 2), vm.Counts);
        Assert.Equal("許し中", vm.Rows[0].StateName);
        Assert.Equal("片付け中", vm.Rows[1].StateName);
    }

    [Fact]
    public void NoPlaceChecked_SaysNotCheckedYet_NotACurrentTime()
    {
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Partial), Utc);
        Assert.Equal("最後に確かめた時刻: まだ確かめていません", vm.LastCheckedLine);
        Assert.Equal("守る場所がまだありません", vm.Note);
    }

    [Fact]
    public void LastChecked_IsShownInTheGivenTimeZone()
    {
        var jst = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(9), "t", "t");
        var vm = StatusViewModel.FromResponse(Resp(ServiceCondition.Watching,
            new PlaceStatus(@"C:\P", PlaceState.P2Watching, 256, 256, T1240)), jst);
        Assert.Equal("最後に確かめた時刻: 21:40", vm.LastCheckedLine);
    }

    [Fact]
    public void EveryCondition_HasHeadlineFromTheDesignTable_AndNoForbiddenWords()
    {
        foreach (var c in Enum.GetValues<ServiceCondition>())
        {
            var vm = StatusViewModel.FromResponse(Resp(c, new PlaceStatus(@"C:\P", PlaceState.P2Watching, 256, 256, T1240)), Utc);
            Assert.Equal(TrayWording.For(c), vm.Headline);
            foreach (var t in new[] { vm.Headline, vm.LastCheckedLine, vm.ServiceLine })
            {
                Assert.DoesNotContain("守った", t);
                Assert.DoesNotContain("手前で止めた", t);
            }
        }
    }
}
