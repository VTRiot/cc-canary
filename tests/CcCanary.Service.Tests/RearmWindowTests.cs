using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using System.Diagnostics;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

// t32 B: the window in which the locks of the decoys are put back after a ring must reach past the longest a lock can be held (it grows with the deadline of the settings, 0.5..10 s).
// The window was a fixed 10 s: a deadline above about 8.5 s left the window shut before the lock of a decoy had been let go and could be taken again.
public class RearmWindowTests
{
    private static FreezeExclusionPolicy Policy() =>
        new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>());

    // the pure function: every deadline the settings accept
    [Theory]
    [InlineData(500)]
    [InlineData(3000)]
    [InlineData(8500)]
    [InlineData(10000)]
    public void The_window_reaches_past_the_longest_hold_of_a_lock_and_its_retake(int deadlineMs)
    {
        int holdMs = deadlineMs + AttributionSettings.LockHoldAfterDeadlineMs;
        double longestHold = DecoyLock.QueuedCap(TimeSpan.FromMilliseconds(holdMs)).TotalMilliseconds;   // the longest a lock is held, from its break
        Assert.True(WatchEngine.RearmWindowFor(holdMs) >= longestHold + DecoyWatch.RetakeSettleMs + WatchEngine.RearmStepMs,
            "deadline " + deadlineMs + " ms: window " + WatchEngine.RearmWindowFor(holdMs) + " ms is shorter than the hold " + longestHold + " ms + the settle");
    }

    // the engine uses it with the deadline in force now (changed in the settings: applies from the next ring)
    [Fact]
    public void The_engine_takes_the_window_from_the_deadline_in_the_settings()
    {
        using var t = new TempDir();
        var o = new EngineOptions(t.Sub("cfg"), null, null, new FakeSource(), Policy(), JobKillOnClose: true, AttributionWait: null);
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(t.Sub("place")));
        e.RunStartupInspection();
        Assert.Equal(WatchEngine.AttributionChange.Done, e.ChangeAttributionWindow(2000, 100, 10000, out _));
        // deadline 10 s: a lock may be held up to 2 x 11 s + 1 s = 23 s from its break; its retake needs 0.5 s more
        Assert.True(e.RearmWindowNowMs() >= 23500, "window " + e.RearmWindowNowMs());
        Assert.Equal(WatchEngine.AttributionChange.Done, e.ChangeAttributionWindow(2000, 100, 3000, out _));
        Assert.True(e.RearmWindowNowMs() >= 9500, "window " + e.RearmWindowNowMs());
        Assert.True(e.RearmWindowNowMs() < 23500, "the window did not follow the shorter deadline: " + e.RearmWindowNowMs());
    }

    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");
    private static string HeadFile(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(en => en.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    // The answer to a touch that came while another ring was being answered (a follow-up) is also followed by putting the locks back: the lock of that decoy is let go only by that answer
    // (or its bound), later than the first answer, and the window is counted from the latest one.
    [Fact]
    public void The_locks_are_put_back_after_the_answer_to_a_follow_up_touch_too()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = new EngineOptions(t.Sub("cfg"), null, null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(2));   // the engine owns the bound (MaxHold not given): 2 s + 1 s
        string place = t.Sub("place");
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        string d0 = HeadFile(o, place, 0), d1 = HeadFile(o, place, 1);
        var a = kids.Sleeper(); var b = kids.Sleeper();
        src.Emit(new ProcessBirth(Id(a), Environment.ProcessId, "ping.exe", null, null)); src.Emit(new ProcessBirth(Id(b), Environment.ProcessId, "ping.exe", null, null));

        var t0 = DateTimeOffset.UtcNow;
        kids.Delete(d0);                         // the ring; the record of who did it is not here yet, so the answer waits for it
        Assert.True(Wait.Until(() => e.AnswersRunning), "the ring was not being answered");
        src.Emit(new FileOpen(b.Id, null, d1, DateTimeOffset.UtcNow, FileOpKind.Delete));
        kids.Delete(d1);                         // another opponent, another decoy, while the answer to the first ring waits
        Thread.Sleep(600);                       // its lock has broken (it stays held for its own answer, which comes after the first one)
        src.Emit(new FileOpen(a.Id, null, d0, t0, FileOpKind.Delete));   // now the record of the first ring arrives

        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Stopped?.Count == 2), "the second opponent was not frozen: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.True(e.FollowResponses >= 1, "the second touch was not answered as a follow-up (it began a ring of its own): responses=" + e.FollowResponses);
        Assert.True(Wait.Until(() => e.RearmsAfterFollowAnswer >= 1, 5000), "the locks were not put back after the answer to the follow-up");
        Assert.Equal(WatchEngine.RearmWindowFor(3000), e.LastRearmWindowMs);   // the deadline 2 s + 1 s: the window the rings use is the one made from it, not a fixed one
    }
}
