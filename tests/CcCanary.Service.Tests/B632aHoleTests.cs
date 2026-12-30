using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

// B63-2 stage A, the hole of r1 (from B63HoleTests, "unconfirmed"): a live process whose identity the source could not confirm must not be settled as "gone" by the password alone.
// The exit (a list and "go on without stopping it") is a later stage: here the right answer is that the clean-up stays undone.
[Collection("RealFreeze")]
public class B632aHoleTests
{
    [Theory]
    [InlineData(AdminProtocol.TerminateKind)]
    [InlineData(AdminProtocol.UnfreezeKind)]
    public async Task A_live_opponent_with_an_unconfirmed_identity_is_not_settled_by_the_password_alone(string kind)
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        string decoy = h.FirstHeadFile();
        var real = AdminHarness.Id(p);
        var id = new ProcessIdentity(real.Pid, real.StartFileTime - 1);   // the made-up pair the mapper records
        h.Src.Emit(new ProcessBirth(id, 1, "ping.exe", null, null, Unconfirmed: true));
        h.Src.Emit(new FileOpen(p.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count >= 1), "not listed");
        Assert.True(del.WaitForExit(15000));
        Assert.True(Wait.Until(() => !File.Exists(decoy)));
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
        Assert.False(h.Status().Stopped!.Single().Frozen);

        for (int i = 0; i < 2; i++)
        {
            var answer = (await h.Send(new AdminRequest(kind, AdminHarness.Pw))).Response!;
            Assert.NotEqual(AdminResult.Done, answer.Result);
            Assert.Equal(1, answer.Remaining);
            Assert.Equal(0, answer.Resolved);
            Assert.Null(h.Status().Stopped!.Single().Resolution);
            Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        }
        Assert.False(p.HasExited);
        Assert.False(AdminHarness.IsFrozen(p));
    }
}
