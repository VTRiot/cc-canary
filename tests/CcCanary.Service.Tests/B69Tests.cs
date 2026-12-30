using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

// B69: after "false alarm, unfreeze" the held deletion finishes while the unfreeze is being answered, and the same opponent is frozen again. The service asks the unfreeze once more, only when nothing is new.
// The order is fixed through the test marks (no load). Every process here is started by the test itself.
[Collection("RealFreeze")]
public class B69Tests
{
    private sealed class Rig : IDisposable
    {
        public readonly AdminHarness H;
        public Action<int>? AfterOp;                    // given the number of the operation (1 = the first pass)
        public Action? AtWait, BeforeSecond;
        public Action<string, string>? Detached;
        public int Ops, Waits;
        private readonly ManualResetEventSlim _release = new(false), _held = new(false);
        private volatile bool _hold;
        private int _answers;

        public Process Culprit = null!;
        public string Decoy = null!;

        public Rig(TimeSpan? attributionWait = null)
        {
            H = new AdminHarness(attributionWait: attributionWait, tweak: o => o with
            {
                AfterOperation = () => { int n = ++Ops; AfterOp?.Invoke(n); },
                AtSecondPassWait = () => { Waits++; AtWait?.Invoke(); },
                BeforeSecondPass = () => BeforeSecond?.Invoke(),
                AfterRealBatchTaken = _ => { if (_hold) { _hold = false; _held.Set(); _release.Wait(30000); } },
                AfterAnswerTaken = _ => Interlocked.Increment(ref _answers),
                AfterDetachTried = (path, _, result) => Detached?.Invoke(path, result),
            });
        }

        public void Ring()
        {
            Culprit = H.Kids.Sleeper();
            Decoy = H.RingWith(Culprit);
            Assert.True(AdminHarness.IsFrozen(Culprit));
        }

        private void Delete(string path, Process who)
        {
            File.WriteAllBytes(path, Array.Empty<byte>());
            H.Src.Emit(new FileOpen(who.Id, null, path, DateTimeOffset.UtcNow, FileOpKind.Delete));
            File.Delete(path);
        }

        // the notice of the held deletion: the decoy that already rang is deleted again by the same opponent
        public void Tail(string? decoy = null)
        {
            int before = Volatile.Read(ref _answers);
            Delete(decoy ?? Decoy, Culprit);
            Assert.True(Wait.Until(() => Volatile.Read(ref _answers) > before && !H.Engine.AnswersRunning), "the tail was not answered");
        }

        // the same, but its answer is held (being judged) until Release
        public void HeldTail()
        {
            _hold = true;
            Delete(Decoy, Culprit);
            Assert.True(_held.Wait(10000), "no answer began");
        }

        public void Release() => _release.Set();

        // something that is not the tail of a rung decoy: waits until it was counted and answered
        public void Fresh(Action act)
        {
            long before = H.Engine.FreshTouchesForTest;
            act();
            Assert.True(Wait.Until(() => H.Engine.FreshTouchesForTest > before && !H.Engine.AnswersRunning), "it was not counted");
        }

        public void OtherDecoy() => Fresh(() =>
        {
            var l = LedgerStore.Load(H.Opt.LedgerFileFor(H.Place)).Ledger!;
            string other = Path.Combine(H.Place, l.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(1).Rel);
            H.Src.Emit(new FileOpen(Culprit.Id, null, other, DateTimeOffset.UtcNow, FileOpKind.Delete));
            Assert.True(H.Kids.Delete(other).WaitForExit(15000));
        });

        public void OrdinaryFile() => Fresh(() => Delete(Path.Combine(H.Place, "real.txt"), Culprit));

        public DecoyWatch Watch()
        {
            var places = (System.Collections.IList)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(H.Engine)!;
            return (DecoyWatch)places[0]!.GetType().GetProperty("Watch")!.GetValue(places[0])!;
        }

        public StopResponder Responder => (StopResponder)typeof(WatchEngine).GetField("_responder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(H.Engine)!;

        public void Listed(Process who, bool frozen) => Listed(AdminHarness.Id(who), frozen);

        public void Listed(ProcessIdentity who, bool frozen) => H.Engine.Absorb(new StopOutcome(AttributionKind.Unique, "r",
            new[] { new StoppedParty("x.exe", who.Pid, DateTimeOffset.FromFileTime(who.StartFileTime), "主", frozen, frozen ? null : "n") }));

        public int AgainLines => RestartInP6Tests.RingLines(H.Opt).Count(l => l.Contains("\"" + WatchEngine.UnfrozenAgainRecord + "\""));

        public AdminResponse Unfreeze(out ResolveReport report, string? mark = null)
        {
            report = H.Engine.Resolve(ResolveAction.Unfreeze, mark);
            return AdminCommands.SettleResponse(report, ResolveAction.Unfreeze);
        }

        public void Dispose() { _release.Set(); H.Dispose(); }
    }

    private static void AssertDone(Rig r, AdminResponse a, ResolveReport rep)
    {
        Assert.True(a.Result == AdminResult.Done, a.Message);
        Assert.Equal((1, 0, 1), (rep.Resolved, rep.Remaining, rep.PlacesReplaced));
        Assert.Equal(2, r.Ops);
        Assert.Equal(1, r.AgainLines);
        Assert.Equal(PlaceState.P2Watching, r.H.PlaceState);
    }

    // the first answer is returned: nothing was asked a second time
    private static void AssertFirstOnly(Rig r, AdminResponse a)
    {
        Assert.True(a.Result == AdminResult.Incomplete, a.Result + " " + a.Message);
        Assert.Equal(1, r.Ops);
        Assert.Equal(0, r.AgainLines);
        Assert.Equal(PlaceState.P6RangCleaning, r.H.PlaceState);
    }

    [Fact]
    public void T1_the_tail_being_judged_at_the_first_answer_is_settled_by_one_call()
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.HeldTail(); };
        r.AtWait = r.Release;
        var a = r.Unfreeze(out var rep);
        AssertDone(r, a, rep);
        Assert.False(AdminHarness.IsFrozen(r.Culprit));
        Assert.Equal(StoppedParty.ResolvedUnfrozen, r.H.Status().Stopped!.Single().Resolution);
    }

    [Fact]
    public void T2_the_tail_answered_before_the_settlement_is_written_is_settled_by_one_call()
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.Tail(); };
        var a = r.Unfreeze(out var rep);
        AssertDone(r, a, rep);
        Assert.False(AdminHarness.IsFrozen(r.Culprit));
    }

    // notFrozen = the row says the second freeze failed (the process was ending: cmd does): it is taken only because the OS says it is gone
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void T3_an_opponent_frozen_again_and_gone_during_the_wait_is_settled(bool notFrozen)
    {
        using var r = new Rig();
        r.Ring();
        var id = AdminHarness.Id(r.Culprit);
        r.AfterOp = n => { if (n == 1) r.Tail(); };
        r.AtWait = () =>
        {
            r.Culprit.Kill();
            Assert.True(r.Culprit.WaitForExit(10000));
            if (notFrozen) r.Listed(id, frozen: false);
        };
        var a = r.Unfreeze(out var rep);
        Assert.True(a.Result == AdminResult.Done, a.Message);
        Assert.Equal((1, 0, 1), (rep.Resolved, rep.Remaining, rep.PlacesReplaced));
        Assert.Equal(1, r.AgainLines);
    }

    // (b): an answer that is "done" is not asked again
    [Fact]
    public void An_unfreeze_that_is_done_at_once_is_asked_only_once()
    {
        using var r = new Rig();
        r.Ring();
        var a = r.Unfreeze(out _);
        Assert.Equal(AdminResult.Done, a.Result);
        Assert.Equal((1, 0, 0), (r.Ops, r.Waits, r.AgainLines));
    }

    // B66: "something was left running" alone is not asked of an unfreeze, so it does not keep the second pass from being made either
    [Fact]
    public void B66_something_left_running_alone_still_settles_the_unfreeze_in_one_call()
    {
        using var r = new Rig();
        r.Ring();
        r.H.Engine.Absorb(new StopOutcome(AttributionKind.Unique, "r", Array.Empty<StoppedParty>(), DescendantsNotReached: 1, AckReasons: AckReason.LeftUnstopped));
        r.AfterOp = n => { if (n == 1) r.HeldTail(); };
        r.AtWait = r.Release;
        var a = r.Unfreeze(out var rep);
        AssertDone(r, a, rep);
    }

    // (e) (f) (g) (h): each comes during the wait and keeps the first answer
    [Theory]
    [InlineData("other-process")]     // e
    [InlineData("not-frozen-again")]  // e
    [InlineData("ack")]               // f
    [InlineData("other-decoy")]       // g
    [InlineData("ordinary-file")]     // g
    [InlineData("notices-failed")]    // g
    [InlineData("hole")]              // h
    [InlineData("reader-stopped")]    // h
    public void P1_P2_P3_P9_anything_new_keeps_the_first_answer(string what)
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.Tail(); };
        r.AtWait = () =>
        {
            switch (what)
            {
                case "other-process": r.Listed(r.H.Kids.Sleeper(), frozen: false); break;
                case "not-frozen-again": r.Listed(r.Culprit, frozen: false); break;
                case "ack": r.H.Engine.Absorb(new StopOutcome(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: AckReason.UnseenTouches)); break;
                case "other-decoy": r.OtherDecoy(); break;
                case "ordinary-file": r.OrdinaryFile(); break;
                case "notices-failed": r.Fresh(() => r.Watch().Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)")); break;
                case "hole": r.H.Src.Emit(new LostInterval(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow - TimeSpan.FromMinutes(9))); break;
                case "reader-stopped": r.H.Src.EndedWhyValue = "stopped (test)"; break;
            }
        };
        var a = r.Unfreeze(out _);
        Assert.Equal(1, r.Waits);
        Assert.Equal(1, r.Ops);
        Assert.Equal(0, r.AgainLines);
        Assert.True(a.Result == AdminResult.Incomplete, a.Result + " " + a.Message);
    }

    // section 3 of the plan: touches that are only counted (the queue is full) are new ones
    [Fact]
    public void Touches_that_do_not_fit_the_queue_are_counted_as_new()
    {
        using var h = new AdminHarness(tweak: o => o with { RealPendingLimit = 0 });
        var culprit = h.Kids.Sleeper();
        string decoy = h.RingWith(culprit);
        long before = h.Engine.FreshTouchesForTest;
        File.WriteAllBytes(decoy, Array.Empty<byte>());
        File.Delete(decoy);
        Assert.True(Wait.Until(() => h.Engine.FreshTouchesForTest > before), "not counted");
    }

    // (c): refused at the start as "being judged": nobody was confirmed unfrozen, so nothing is waited for
    [Fact]
    public void An_unfreeze_refused_at_the_start_is_not_asked_again()
    {
        using var r = new Rig();
        // a ring with no opponent, acknowledged: nothing to unfreeze, the place stays P6
        string decoy = r.H.FirstHeadFile();
        Assert.True(r.H.Kids.Delete(decoy).WaitForExit(15000));
        Assert.True(Wait.Until(() => r.H.PlaceState == PlaceState.P6RangCleaning && !r.H.Engine.AnswersRunning && r.H.Engine.DetectionsAwaitingAck().Count > 0));
        var d = Assert.Single(r.H.Engine.DetectionsAwaitingAck());
        Assert.Equal(AcknowledgeKind.Acked, r.H.Engine.Acknowledge(d.Id, d.Mark));
        r.Culprit = r.H.Kids.Sleeper();
        r.Decoy = Path.Combine(r.H.Place, "real.txt");
        r.HeldTail();   // an ordinary file, with no record of who (the culprit is not in the history)
        r.AtWait = r.Release;
        var a = r.Unfreeze(out _);
        Assert.Equal(AdminResult.Incomplete, a.Result);
        Assert.Equal((0, 0), (r.Waits, r.AgainLines));
    }

    // (a): ending, and an unfreeze that carries a mark, are not repeated
    [Theory]
    [InlineData(ResolveAction.Terminate, null)]
    [InlineData(ResolveAction.Unfreeze, "no-such-mark")]
    public void P4_ending_and_an_unfreeze_with_a_mark_are_not_repeated(ResolveAction action, string? mark)
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.HeldTail(); };
        r.AtWait = r.Release;
        var rep = r.H.Engine.Resolve(action, mark);
        Assert.True(rep.Busy);
        Assert.Equal((1, 0, 0), (r.Ops, r.Waits, r.AgainLines));
    }

    // (d): judging that begins between the wait and the second pass keeps the first answer
    [Fact]
    public void A_judgment_that_begins_after_the_wait_keeps_the_first_answer()
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.Tail(); };
        r.BeforeSecond = r.HeldTail;
        var a = r.Unfreeze(out var rep);
        Assert.False(rep.Busy);   // the first answer (made before the held judgment began)
        AssertFirstOnly(r, a);
    }

    // P8: another opponent that is frozen after the wait, before the second pass takes its opponents, is not unfrozen
    [Fact]
    public void P8_an_opponent_that_comes_in_just_before_the_second_pass_is_not_unfrozen()
    {
        using var r = new Rig();
        r.Ring();
        var other = r.H.Kids.Sleeper();
        r.AfterOp = n => { if (n == 1) r.Tail(); };
        r.BeforeSecond = () =>
        {
            var now = DateTimeOffset.UtcNow;
            r.H.Src.Emit(new ProcessBirth(AdminHarness.Id(other), 1, "ping.exe", null, null));
            r.H.Src.Emit(new FileOpen(other.Id, null, r.Decoy, now, FileOpKind.Delete));
            r.H.Engine.Absorb(r.Responder.Respond(r.Decoy, now, null, TimeSpan.Zero));
            Assert.True(AdminHarness.IsFrozen(other));
        };
        var a = r.Unfreeze(out _);
        Assert.True(AdminHarness.IsFrozen(other), "an opponent the person has not seen was unfrozen");
        AssertFirstOnly(r, a);
    }

    [Fact]
    public void P5_a_tail_during_the_second_pass_is_not_followed_by_a_third()
    {
        using var r = new Rig();
        r.Ring();
        r.AfterOp = _ => r.Tail();
        var a = r.Unfreeze(out _);
        Assert.Equal(AdminResult.Incomplete, a.Result);
        Assert.Equal((2, 1, 1), (r.Ops, r.Waits, r.AgainLines));
        Assert.Equal(PlaceState.P6RangCleaning, r.H.PlaceState);
    }

    [Fact]
    public void P6_a_judgment_that_does_not_end_returns_the_first_answer_at_the_limit()
    {
        using var r = new Rig(attributionWait: TimeSpan.FromSeconds(1));
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.HeldTail(); };
        var sw = Stopwatch.StartNew();
        var a = r.Unfreeze(out var rep);
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.9, 15);   // the deadline of the attribution + 1 s
        Assert.True(rep.Busy);
        Assert.Equal(1, r.Waits);
        AssertFirstOnly(r, a);
    }

    [Fact]
    public void P6_the_end_of_the_service_during_the_wait_returns_the_first_answer()
    {
        using var r = new Rig(attributionWait: TimeSpan.FromSeconds(8));
        r.Ring();
        r.AfterOp = n => { if (n == 1) r.HeldTail(); };
        r.AtWait = r.H.Engine.Dispose;
        var sw = Stopwatch.StartNew();
        var rep = r.H.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.True(rep.Busy);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0, 6);
        Assert.Equal((1, 0), (r.Ops, r.AgainLines));
    }

    [Fact]
    public void P7_the_places_cleaned_in_both_passes_are_added_up()
    {
        using var r = new Rig();
        r.Ring();
        string place2 = r.H.T.Sub("place2");
        Assert.Equal(AddPlaceResult.Added, r.H.Engine.AddPlace(place2));
        r.H.Engine.InspectPlace(place2);
        var l = LedgerStore.Load(r.H.Opt.LedgerFileFor(place2)).Ledger!;
        string decoy2 = Path.Combine(place2, l.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel);
        r.H.Src.Emit(new FileOpen(r.Culprit.Id, null, decoy2, DateTimeOffset.UtcNow, FileOpKind.Delete));
        Assert.True(r.H.Kids.Delete(decoy2).WaitForExit(15000));
        Assert.True(Wait.Until(() => !File.Exists(decoy2) && !r.H.Engine.AnswersRunning && r.H.Status().Places.All(p => p.State == PlaceState.P6RangCleaning)));
        bool once = false;
        r.Detached = (path, result) =>
        {
            if (once || result != "Detached" || !string.Equals(path, r.H.Place, StringComparison.OrdinalIgnoreCase)) return;
            once = true;
            r.Tail(decoy2);
        };
        var a = r.Unfreeze(out var rep);
        Assert.True(a.Result == AdminResult.Done, a.Message);
        Assert.Equal((1, 0, 2), (rep.Resolved, rep.Remaining, rep.PlacesReplaced));
        Assert.Equal(1, r.AgainLines);
    }
}
