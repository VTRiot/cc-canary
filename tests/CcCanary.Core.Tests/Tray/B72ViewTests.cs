using CcCanary.Core.Ipc;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Tray;

public class B72ViewTests
{
    [Fact]
    public void An_opponent_that_can_only_be_ended_is_said_so_on_the_screen()
    {
        var row = new StoppedParty("PING.EXE", 4, DateTimeOffset.UnixEpoch, "主", true);
        string plain = Assert.Single(DetectionViewModel.BuildOpponents(new[] { row }, TimeZoneInfo.Utc));
        string only = Assert.Single(DetectionViewModel.BuildOpponents(new[] { row with { TerminateOnly = true } }, TimeZoneInfo.Utc));
        Assert.EndsWith("フリーズを確認しました", plain);
        Assert.EndsWith("サービスが再起動したため、フリーズの解除はできません（終了はできます）", only);
    }
}
