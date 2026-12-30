using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Confirm;

// The installer asks "状態" before it stops the service: an opponent frozen then would stay frozen with no way back.
[Collection("PipeTiming")]
public class CheckHeldTests
{
    private sealed class Quiet : IConfirmConsole
    {
        public readonly List<string> Said = new();
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) => throw new InvalidOperationException("asked");
        public string? ReadSecret(string prompt) => throw new InvalidOperationException("asked");
    }

    private static StoppedParty P(bool frozen, string? resolution) => new("x.exe", 4242, DateTimeOffset.UtcNow, "主", frozen, null, resolution);

    [Theory]
    [InlineData(false, false, false, false, 0)]   // nobody
    [InlineData(true, true, false, false, 5)]     // frozen, not answered
    [InlineData(true, false, false, false, 5)]    // listed, the freeze not confirmed: it may be held all the same
    [InlineData(true, false, true, false, 0)]     // answered
    [InlineData(false, false, false, true, 5)]    // being judged now: it may be frozen in a moment
    public async Task Held_means_an_opponent_without_an_answer_or_a_detection_being_judged(bool listed, bool frozen, bool settled, bool confirming, int exit)
    {
        var name = "CcCanaryCheckTest." + Guid.NewGuid().ToString("N");
        var parties = listed ? new[] { P(frozen, settled ? StoppedParty.ResolvedUnfrozen : null) } : null;
        await using var server = new StatusPipeServer(name, () => new StatusResponse(default, confirming ? ServiceCondition.Confirming : ServiceCondition.Watching, default, [], "v", DateTimeOffset.UtcNow, parties), restrictToLogonUsers: false);
        server.Start();
        var c = new Quiet();
        Assert.Equal(exit, await ConfirmFlow.RunAsync(ConfirmFlow.Parse([ConfirmFlow.CheckWord]), c, statusPipe: name));
        Assert.Equal(exit == 5, c.Said.Contains(ConfirmFlow.HeldWords));
    }

    [Fact]
    public async Task No_service_is_its_own_answer() =>
        Assert.Equal(2, await ConfirmFlow.RunAsync(ConfirmFlow.Parse([ConfirmFlow.CheckWord]), new Quiet(), statusPipe: "CcCanaryNobody." + Guid.NewGuid().ToString("N")));
}
