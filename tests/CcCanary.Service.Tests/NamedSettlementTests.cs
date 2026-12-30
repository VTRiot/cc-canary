using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;

namespace CcCanary.Service.Tests;

// 1.5.1: what the person was not shown is not ended or unfrozen, and the answer names who it dealt with. Every process here is started by the test itself.
[Collection("RealFreeze")]
public class NamedSettlementTests
{
    private static StoppedParty Row(System.Diagnostics.Process p)
    {
        var id = AdminHarness.Id(p);
        return new("x.exe", id.Pid, DateTimeOffset.FromFileTime(id.StartFileTime), "主", false, "n");
    }

    private static ShownParty Shown(StoppedParty p) => new(p.Pid, p.StartedAt);
    private static StopOutcome Outcome(StoppedParty p) => new(AttributionKind.Unique, "r", [p]);

    [Theory]
    [InlineData(AdminProtocol.TerminateKind)]
    [InlineData(AdminProtocol.UnfreezeKind)]
    public async Task An_opponent_that_was_not_shown_is_not_touched(string kind)
    {
        using var h = new AdminHarness();
        var first = h.Kids.Sleeper();
        var second = h.Kids.Sleeper();
        var a = Row(first);
        var b = Row(second);
        h.Engine.Absorb(Outcome(a));
        h.Engine.Absorb(Outcome(b));   // came after the list was shown

        var refused = (await h.Send(new AdminRequest(kind, AdminHarness.Pw, Shown: [Shown(a)]))).Response!;
        Assert.Equal(AdminResult.Refused, refused.Result);
        Assert.Equal([first.Id, second.Id], refused.Current!.Select(p => p.Pid));
        Assert.All(h.Status().Stopped!, p => Assert.Null(p.Resolution));
        Assert.False(first.HasExited);
        Assert.False(second.HasExited);
    }

    [Fact]
    public void A_shown_list_is_acted_on_and_each_is_named_once()
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        var a = Row(p);
        h.Engine.Absorb(Outcome(a));
        p.Kill();
        Assert.True(p.WaitForExit(5000));
        var res = AdminCommands.SettleResponse(h.Engine.Resolve(ResolveAction.Terminate, null, [Shown(a)]), ResolveAction.Terminate);
        var told = Assert.Single(res.Settled!);
        Assert.Equal((a.Name, a.Pid, a.StartedAt, SettledHow.Gone), (told.Name, told.Pid, told.StartedAt, told.How));
        Assert.DoesNotContain("0 件", res.Message);
    }

    [Fact]
    public void The_list_in_an_answer_is_cut_at_50()
    {
        var at = DateTimeOffset.UtcNow;
        var told = Enumerable.Range(1, 60).Select(i => new SettledParty("x.exe", i, at, SettledHow.Terminated)).ToList();
        var res = AdminCommands.SettleResponse(new ResolveReport(ResolveAction.Terminate, 60, 0, 1, false, Told: told), ResolveAction.Terminate);
        Assert.Equal((50, 10), (res.Settled!.Count, res.SettledMore));
    }

    [Fact]
    public void Nothing_to_do_is_not_called_done_work()
    {
        var res = AdminCommands.SettleResponse(new ResolveReport(ResolveAction.Terminate, 0, 0, 0, false), ResolveAction.Terminate);
        Assert.True(res.Idle);
        Assert.Equal("終了するプロセスはありませんでした。", res.Message);
    }
}
