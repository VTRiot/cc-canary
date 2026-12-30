using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using ThreadState = System.Diagnostics.ThreadState;

namespace CcCanary.Service.Tests;

// U3: a freeze the answer could not confirm within its limit is looked at again when the state is asked.
// The job is really frozen (the test's own PING); what the looks see of its threads is given by the test, and the clock of the answer is fake, so nothing waits or runs hot.
[Collection("RealFreeze")]
public class U3RecheckTests
{
    private const string StillRunning = "frozen call accepted but a thread was still running";

    private sealed class Rig : IDisposable
    {
        public readonly AdminHarness H;
        public readonly System.Diagnostics.Process Culprit;
        public volatile bool Stopped;          // what the next look sees
        public Action? OnLook;                 // run once, inside the next look
        public Action? OnBeforeOperation;

        public Rig()
        {
            H = new AdminHarness(tweak: o => o with { BeforeOperation = () => OnBeforeOperation?.Invoke(), HistoryPeriod = Timeout.InfiniteTimeSpan });
            H.Engine.RecheckRunner = look => look();   // in the question itself, so that one question is enough here
            var responder = (StopResponder)typeof(WatchEngine).GetField("_responder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(H.Engine)!;
            Culprit = H.Kids.Sleeper();
            responder.JobSetup = job =>
            {
                long now = 0;
                job.ElapsedMsHook = () => now;
                job.SleepMsHook = ms => now += ms;
                job.SnapshotHook = () =>
                {
                    var run = OnLook; OnLook = null; run?.Invoke();
                    var thread = Stopped ? new ThreadSnap(ThreadState.Wait, System.Diagnostics.ThreadWaitReason.Suspended) : new ThreadSnap(ThreadState.Running, default);
                    return new[] { new ProcSnap(Culprit.Id, ProcView.Threads, new[] { thread }) };
                };
            };
            H.RingWith(Culprit);
        }

        public StoppedParty Row() => Assert.Single(H.Status().Stopped!);
        public void Dispose() => H.Dispose();
    }

    [Fact]
    public void A_party_that_is_seen_stopped_later_is_confirmed_at_the_next_answer_of_the_state()
    {
        using var r = new Rig();
        var first = r.Row();
        Assert.False(first.Frozen);
        Assert.Equal(StillRunning, first.Note);

        r.Stopped = true;

        var later = r.Row();
        Assert.True(later.Frozen, "still not confirmed: " + later.Note);
        Assert.Null(later.Note);
        var saved = StoppedStore.Load(r.H.Opt.StoppedFile);
        Assert.Equal(StoppedLoadStatus.Ok, saved.Status);
        Assert.True(Assert.Single(saved.Body.Rows!).Frozen, "the list on the disk was not written again");
    }

    // 1.4: the detection record is what the history screen reads later. Without this it would say "could not be stopped" of a process that was.
    [Fact]
    public void A_party_confirmed_later_is_confirmed_in_the_detection_record_too()
    {
        using var r = new Rig();
        Assert.False(EverFrozen(r));

        r.Stopped = true;
        Assert.True(r.Row().Frozen);

        Assert.True(EverFrozen(r), "the record still says it was never seen stopped");
    }

    private static bool EverFrozen(Rig r)
    {
        r.H.Engine.HistoryTickForTest();
        var file = Assert.Single(Directory.GetFiles(Path.Combine(r.H.Opt.ConfigDir, "history"), "*Z-*.json"));
        var parties = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!["parties"]!.AsArray();
        return Assert.Single(parties)!["everFrozen"]!.GetValue<bool>();
    }

    [Fact]
    public void A_row_in_the_middle_of_a_person_operation_is_not_rewritten()
    {
        using var r = new Rig();
        StoppedParty? during = null;
        r.OnBeforeOperation = () => { r.Stopped = true; during = r.Row(); };

        r.H.Engine.Resolve(ResolveAction.Terminate);

        Assert.NotNull(during);
        Assert.False(during!.Frozen, "the row was rewritten while the person's operation was under way");
    }

    // The operation begins after the look has read the list and is still under way when the look comes back.
    [Fact]
    public void A_person_operation_that_begins_during_the_look_stops_the_rewrite()
    {
        using var r = new Rig();
        using var inOperation = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        Task? operation = null;
        r.OnBeforeOperation = () => { inOperation.Set(); goOn.Wait(15000); };
        r.OnLook = () =>
        {
            r.Stopped = true;
            operation = Task.Run(() => r.H.Engine.Resolve(ResolveAction.Terminate));
            Assert.True(inOperation.Wait(15000), "the operation did not start");
        };

        try
        {
            var seen = r.Row();
            Assert.NotNull(operation);
            Assert.False(seen.Frozen, "the row was rewritten across a person's operation");
        }
        finally { goOn.Set(); Assert.True(operation?.Wait(15000) ?? true); }
    }

    [Fact]
    public void A_row_another_answer_touched_during_the_look_is_left_as_that_answer_made_it()
    {
        using var r = new Rig();
        var before = r.Row();
        r.OnLook = () =>
        {
            r.Stopped = true;
            r.H.Engine.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { before with { Frozen = false, Note = "a later answer" } }));
        };

        var seen = r.Row();

        Assert.False(seen.Frozen, "the result of the older look was written over the later answer");
        Assert.Equal("a later answer", seen.Note);
    }

    // The product's way: the look is made beside the answer. An answer that waited for it would come late on a loaded machine, which is when it matters.
    [Fact]
    public void The_answer_does_not_wait_for_the_look_and_the_next_one_has_what_it_found()
    {
        using var r = new Rig();
        r.H.Engine.RecheckRunner = null;
        using var looking = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        r.OnLook = () => { looking.Set(); goOn.Wait(15000); r.Stopped = true; };
        try
        {
            Assert.False(r.Row().Frozen);
            Assert.True(looking.Wait(15000), "no look was made");
            Assert.False(r.Row().Frozen);   // a second question while the look is under way is answered too
        }
        finally { goOn.Set(); }
        Assert.True(SpinWait.SpinUntil(() => r.Row().Frozen, 15000), "what the look found is not in a later answer");
    }

    [Fact]
    public void A_look_that_fails_does_not_fail_the_question_about_the_state()
    {
        using var r = new Rig();
        r.OnLook = () => throw new InvalidOperationException("the look broke");

        var seen = r.Row();

        Assert.False(seen.Frozen);
        Assert.Contains(r.H.Engine.Notes, n => n.Contains("the look broke"));
        r.Stopped = true;
        Assert.True(r.Row().Frozen, "the next question looks again");
    }
}
