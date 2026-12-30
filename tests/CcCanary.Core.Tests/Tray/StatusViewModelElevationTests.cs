using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

// B57: the notice is the same whether the service answers or not, and it changes nothing else on the window.
public class StatusViewModelElevationTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset At = new(2026, 12, 22, 9, 5, 0, TimeSpan.Zero);

    private static readonly ElevationReading?[] Readings =
        [null, new(ElevationVerdict.NoPrompt, At), new(ElevationVerdict.Prompts, At), new(ElevationVerdict.Unknown, At)];

    private static StatusResponse?[] Answers() =>
        [null, .. Enum.GetValues<ServiceCondition>().Select(c => new StatusResponse(OverallState.S3Watching, c, TrayIcon.Watching,
            [new PlaceStatus(@"C:\P", PlaceState.P3PartialGap, 255, 256, At)], "0.1", At))];

    [Fact]
    public void The_notice_is_the_same_connected_or_not_and_nothing_else_changes()
    {
        foreach (var reading in Readings)
            foreach (var answer in Answers())
            {
                var vm = StatusViewModel.FromResponse(answer, Utc, reading);
                var notice = reading?.Verdict switch
                {
                    ElevationVerdict.NoPrompt => ElevationWording.NoPromptHeadline,
                    ElevationVerdict.Unknown => ElevationWording.UnknownHeadline,
                    _ => null,
                };
                Assert.Equal(notice, vm.ElevationNotice);

                var plain = StatusViewModel.FromResponse(answer, Utc);
                Assert.Null(plain.ElevationNotice);
                Assert.Equal(plain.Headline, vm.Headline);
                Assert.Equal(plain.Condition, vm.Condition);
                Assert.Equal(plain.Connected, vm.Connected);
                Assert.Equal(plain.LastCheckedLine, vm.LastCheckedLine);
                Assert.Equal(plain.Note, vm.Note);
                Assert.Equal(plain.Counts, vm.Counts);
                Assert.Equal(plain.ServiceLine, vm.ServiceLine);
                Assert.Equal(plain.Rows, vm.Rows);
            }
    }

    [Fact]
    public void A_failed_read_of_the_status_keeps_the_notice()
    {
        var reading = new ElevationReading(ElevationVerdict.NoPrompt, At);
        foreach (var r in new[] { null, new StatusReadResult(StatusReadKind.NotConnected, null, "x"), new StatusReadResult(StatusReadKind.Timeout, null, "x") })
        {
            var vm = StatusViewModel.FromResult(r, Utc, reading);
            Assert.False(vm.Connected);
            Assert.StartsWith(ElevationWording.NoPromptHeadline, vm.ElevationNotice);
        }
    }
}
