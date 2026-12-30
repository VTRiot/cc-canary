using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Service.Tests;

// B63-2 stage C, end to end: the confirmation flow (its console replaced) -> the real admin pipe -> the real engine. A ring with an opponent that cannot be stopped,
// the person ends / unfreezes, sees the list, answers, and the place is watched again. Every process here is started by the test itself; "explorer.exe" is only a name and a path written in the fake record.
[Collection("RealFreeze")]
public class B632cTests
{
    private const string Ask = "このプロセスをフリーズしないまま進めますか";
    private const string ListHead = "次のプロセスは、CC Canary ではフリーズできず";

    // Answers by what was asked, not by the order: whether the acknowledgement comes first depends on the case. Everything said and asked is kept in one ordered log.
    private sealed class Console_ : IConfirmConsole
    {
        public readonly List<string> Log = new();
        public string? GoOn = "y", Ack = "y";
        public void WriteLine(string text) => Log.Add("SAY " + text);
        public string? ReadSecret(string prompt) { Log.Add("ASK " + prompt); return AdminHarness.Pw; }
        public string? ReadLine(string prompt)
        {
            Log.Add("ASK " + prompt);
            return prompt.Contains(Ask) ? GoOn : prompt.Contains("承知して進めますか") ? Ack : null;
        }
        public int At(string part) => Log.FindIndex(l => l.Contains(part));
        public int Count(string part) => Log.Count(l => l.Contains(part));
    }

    // why = the three ways an opponent ends up not stoppable (the hole of r1): the shell, a freeze the engine refuses, an identity the history could not confirm
    private static string Ring(AdminHarness h, Process p, string why = "explorer")
    {
        string decoy = h.FirstHeadFile();
        var id = AdminHarness.Id(p);
        if (why == "unconfirmed") id = new ProcessIdentity(id.Pid, id.StartFileTime - 1);   // the made-up pair the mapper records
        h.Src.Emit(new ProcessBirth(id, 1, why == "explorer" ? "explorer.exe" : "ping.exe",
            why == "explorer" ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe") : null, null, null, Unconfirmed: why == "unconfirmed"));
        h.Src.Emit(new FileOpen(p.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count >= 1), "not listed");
        Assert.True(del.WaitForExit(15000));
        Assert.True(Wait.Until(() => !File.Exists(decoy)));
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
        Assert.False(h.Status().Stopped!.Single().Frozen);
        return decoy;
    }

    private static Task<int> Run(AdminHarness h, string word, Console_ c) => ConfirmFlow.RunAsync(ConfirmFlow.Parse([word, "--pipe-name", h.AdminPipe]), c);

    [Theory]
    [InlineData("終了", "explorer")]
    [InlineData("解凍", "explorer")]
    [InlineData("終了", "refused")]
    [InlineData("解凍", "refused")]
    [InlineData("終了", "unconfirmed")]
    [InlineData("解凍", "unconfirmed")]
    public async Task A_ring_with_an_opponent_that_cannot_be_stopped_goes_back_to_watching_after_the_person_answers_the_list(string word, string why)
    {
        using var h = new AdminHarness(tweak: why == "refused" ? o => o with { MayFreeze = _ => false } : null);
        var p = h.Kids.Sleeper();
        string decoy = Ring(h, p, why);
        var before = DetectionFactsReader.From(h.Status())!;
        Assert.Equal((1, 0), (before.Found, before.Frozen));

        var c = new Console_();
        Assert.Equal(0, await Run(h, word, c));

        // the list, then the question, then the answer to the request that carried the mark
        Assert.True(c.At(ListHead) >= 0, string.Join("\n", c.Log));
        int row = c.Log.FindIndex(c.At(ListHead), l => l.Contains("PID " + p.Id));   // (1.5.1: the line saying what could not be confirmed comes before the list)
        Assert.True(row > c.At(ListHead) && row < c.At(Ask));
        Assert.True(c.At(Ask) < c.At("1 件は、フリーズしないまま進めました。"));
        Assert.Equal(1, c.Count(Ask));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.True(File.Exists(decoy), "the decoy was not put back");
        Assert.False(p.HasExited);
        Assert.Equal(StoppedParty.ResolvedWithoutStopping, h.Status().Stopped!.Single().Resolution);
        var after = DetectionFactsReader.From(h.Status())!;
        Assert.Equal(0, after.Found);
        Assert.Empty(after.Unstoppable);
    }

    [Theory]
    [InlineData("n")]
    [InlineData(null)]
    public async Task When_the_person_does_not_say_yes_nothing_is_settled_and_the_place_stays(string? answer)
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        string decoy = Ring(h, p);
        var c = new Console_ { GoOn = answer };
        Assert.Equal(1, await Run(h, "解凍", c));
        Assert.Equal(1, c.Count(Ask));
        Assert.True(c.At("フリーズしないまま進めると答えていないプロセスがあるので、置き直しに進めません。") > c.At(Ask));
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        Assert.Null(h.Status().Stopped!.Single().Resolution);
        Assert.False(File.Exists(decoy));
    }

    [Theory]
    [InlineData("y")]
    [InlineData("n")]
    public async Task With_an_acknowledgement_that_waits_it_is_asked_first_and_the_list_only_after_it_was_given(string ack)
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        string decoy = Ring(h, p);
        h.Engine.Absorb(new StopOutcome(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: AckReason.UnseenTouches));
        var c = new Console_ { Ack = ack };
        int code = await Run(h, "解凍", c);
        if (ack == "n")
        {
            Assert.Equal(1, code);
            Assert.Equal(0, c.Count(Ask));
            Assert.Equal(-1, c.At(ListHead));
            Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
            Assert.Null(h.Status().Stopped!.Single().Resolution);
            return;
        }
        Assert.Equal(0, code);
        Assert.True(c.At("承知して進めますか") < c.At("もう一度、同じ操作を送ります"), string.Join("\n", c.Log));
        Assert.True(c.At("もう一度、同じ操作を送ります") < c.At(ListHead));
        Assert.Equal(1, c.Count(Ask));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.True(File.Exists(decoy));
        Assert.False(p.HasExited);
    }
}
