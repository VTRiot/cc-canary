using System.Text.Json.Nodes;
using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

// B66 T2: something below the culprit was left running (a limit, or the OS could not be read). "End" asks for the acknowledgement before the clean-up; "false alarm, unfreeze" does not for this alone;
// the verdict of who deleted is not changed by it. The reason is put in by an answer given to the engine (what makes it is tested in Core). Every process here is started by the test itself.
[Collection("RealFreeze")]
public class B66LeftUnstoppedTests
{
    private static AdminHarness Harness() => new(tweak: o => o with { HistoryPeriod = TimeSpan.FromHours(1) });

    private static StopOutcome Left(int count, AckReason also = AckReason.None, IReadOnlyList<Lineage>? lineages = null) =>
        new(AttributionKind.Unique, "r", Array.Empty<StoppedParty>(), DescendantsNotReached: count, AckReasons: AckReason.LeftUnstopped | also, Lineages: lineages);

    // A real ring first (the place becomes P6, the culprit is frozen), with nothing to acknowledge.
    private static System.Diagnostics.Process Rung(AdminHarness h)
    {
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        return culprit;
    }

    private static JsonNode LastRecord(AdminHarness h)
    {
        h.Engine.HistoryTickForTest();
        string file = Directory.GetFiles(Path.Combine(h.Opt.ConfigDir, "history")).Order().Last();
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(fs)!;
    }

    [Fact]
    public async Task The_count_reaches_the_other_side_of_the_pipe()
    {
        using var h = Harness();
        Rung(h);
        h.Engine.Absorb(Left(2));

        var res = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw))).Response!;

        Assert.Equal(2, Assert.Single(res.Detections!).NotStopped);
        Assert.Contains("少なくとも 2 件居る", res.Message);
    }

    [Fact]
    public void End_asks_with_what_is_left_and_what_to_do_and_goes_on_after_the_acknowledgement()
    {
        using var h = Harness();
        var culprit = Rung(h);
        h.Engine.Absorb(Left(2));

        var rep = h.Engine.Resolve(ResolveAction.Terminate);

        Assert.True(culprit.WaitForExit(10000), "the opponent is still running");
        Assert.Equal(0, rep.PlacesReplaced);
        var d = Assert.Single(rep.AwaitingAck!);
        Assert.Equal(2, d.NotStopped);
        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Contains("フリーズできなかったプロセスが少なくとも 2 件居るため", answer.Message);
        Assert.DoesNotContain("囮に触ったプロセスが", answer.Message);
        string line = AckWording.Line(d);
        Assert.StartsWith("検知 " + d.Id + "：フリーズできなかったプロセスが少なくとも 2 件居る（", line);
        Assert.EndsWith(AckWording.LeftUnstoppedAdvice, line);
        Assert.DoesNotContain(AckWording.LeftUnstoppedAdvice, AckWording.Line(d, advice: false));

        Assert.Equal(AcknowledgeKind.Acked, h.Engine.Acknowledge(d.Id, d.Mark));
        var again = h.Engine.Resolve(ResolveAction.Terminate);
        Assert.Equal(1, again.PlacesReplaced);
        Assert.Null(again.AwaitingAck);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
    }

    [Fact]
    public void Unfreeze_asks_nothing_for_this_alone_and_leaves_no_detection_behind()
    {
        using var h = Harness();
        var culprit = Rung(h);
        h.Engine.Absorb(Left(1));

        var rep = h.Engine.Resolve(ResolveAction.Unfreeze);

        var answer = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.True(answer.Result == AdminResult.Done, answer.Message);
        Assert.Null(answer.Detections);
        Assert.Equal(1, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
        Assert.True(Wait.Until(() => LastRecord(h)["endedAt"] is not null), "the detection did not end");

        // the next ordinary detection is not asked about anything
        h.Engine.Absorb(new StopOutcome(AttributionKind.Unique, "r", Array.Empty<StoppedParty>()));
        Assert.Empty(h.Engine.DetectionsAwaitingAck());
    }

    [Fact]
    public void Unfreeze_asks_when_there_is_another_reason_too()
    {
        using var h = Harness();
        Rung(h);
        h.Engine.Absorb(Left(3, AckReason.UnseenTouches));

        var rep = h.Engine.Resolve(ResolveAction.Unfreeze);

        Assert.Equal(0, rep.PlacesReplaced);
        var d = Assert.Single(rep.AwaitingAck!);
        Assert.Contains("見えていない通知があるうえ、フリーズできなかったプロセスが少なくとも 3 件居るため", AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze).Message);
        Assert.EndsWith(AckWording.LeftUnstoppedAdvice, AckWording.Line(d));
    }

    [Fact]
    public void The_count_is_the_most_of_the_answers_and_the_acknowledgement_is_taken_back_only_when_it_grows()
    {
        using var h = Harness();
        h.Engine.Absorb(Left(2));
        var d = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(AcknowledgeKind.Acked, h.Engine.Acknowledge(d.Id, d.Mark));

        h.Engine.Absorb(Left(1));   // the same ones counted again, or fewer
        Assert.Empty(h.Engine.DetectionsAwaitingAck());

        h.Engine.Absorb(Left(5));
        Assert.Equal(5, Assert.Single(h.Engine.DetectionsAwaitingAck()).NotStopped);
    }

    // The same number, but somebody the person was not told of: asked again. The same one seen again is not.
    [Fact]
    public void The_acknowledgement_is_taken_back_when_somebody_else_is_left_running()
    {
        using var h = Harness();
        ProcessIdentity a = new(101, 1000), b = new(105, 2000);
        h.Engine.Absorb(Left(1) with { NotReached = new[] { a } });
        var d = Assert.Single(h.Engine.DetectionsAwaitingAck());
        Assert.Equal(AcknowledgeKind.Acked, h.Engine.Acknowledge(d.Id, d.Mark));

        h.Engine.Absorb(Left(1) with { NotReached = new[] { a } });
        Assert.Empty(h.Engine.DetectionsAwaitingAck());

        h.Engine.Absorb(Left(1) with { NotReached = new[] { b } });
        Assert.Single(h.Engine.DetectionsAwaitingAck());
    }

    [Theory]
    [InlineData(AckReason.None, "Script")]
    [InlineData(AckReason.UnseenTouches, "Unknown")]
    public void The_record_keeps_who_deleted(AckReason also, string verdict)
    {
        using var h = Harness();
        var python = new ProcessRecord(new ProcessIdentity(9, DateTimeOffset.UtcNow.ToFileTime()), 5, "python.exe", null, "python a.py", null);
        var explorer = new ProcessRecord(new ProcessIdentity(5, python.Start - 1000), 4, "explorer.exe", null, null, null);
        h.Engine.Absorb(Left(1, also, new[] { new Lineage(python.Identity, python, new[] { explorer }) }));

        Assert.Equal(verdict, Assert.Single(LastRecord(h)["verdicts"]!.AsArray())!["kind"]!.GetValue<string>());
    }
}
