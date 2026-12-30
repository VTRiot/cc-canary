using System.Diagnostics;
using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

// t32 A: a decoy lock that breaks while ANOTHER ring is being answered cannot be answered until that answer is over (the watch queues it as a follow-up).
// Its bound used to run from its break, so it could be let go before its own answer began (the other side then went on to the real data without waiting).
// Now such a lock is given a longer bound counted from its break (QueuedCap), and when its answer sets the bound it counts from that moment, never past the same cap.
// Real cmd.exe children really wait on real locks. Nothing runs hot: the time passes by waiting (the longest test waits about 4 s), and the arithmetic is checked as pure functions.
public class QueuedLockHoldTests
{
    private static (string root, DecoyLedger ledger) Place(TempDir t)
    {
        string root = t.Sub("guarded");
        return (root, DecoyPlacer.Place(root).Ledger);
    }

    private static string HeadFile(DecoyLedger l, int i) => l.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(i).Rel;

    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(300);   // the bound a lock gets at its break in these tests (QueuedCap of it: 1.6 s)
    // For the test that must still find the lock held after its own steps: with 0.3 s, a loaded machine (the full run) spent the whole bound between two lines of the test and the lock was rightly gone. QueuedCap of it: 7 s.
    private static readonly TimeSpan LongHold = TimeSpan.FromSeconds(3);

    // ---- the arithmetic, as pure functions (no clock, no wait) ----

    [Theory]
    [InlineData(4000, 9000)]      // the default: deadline 3 s + 1 s
    [InlineData(11000, 23000)]    // the longest: deadline 10 s + 1 s
    [InlineData(1500, 4000)]      // the shortest: deadline 0.5 s + 1 s
    public void The_cap_of_a_queued_lock_is_twice_its_bound_plus_the_look_after_the_freeze(int holdMs, int capMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(capMs), DecoyLock.QueuedCap(TimeSpan.FromMilliseconds(holdMs)));
    }

    [Theory]
    [InlineData(4000, 9000, 0, 4000)]       // the answer begins at once: its whole bound
    [InlineData(4000, 9000, 4500, 4000)]    // begins after the first answer (4.5 s after the break): still its whole bound
    [InlineData(4000, 9000, 6000, 3000)]    // begins late: what is left under the cap
    [InlineData(4000, 9000, 9000, 0)]       // the cap is reached
    [InlineData(4000, 9000, 12000, -3000)]  // past the cap: not positive (the caller lets it go at once)
    public void An_answer_that_begins_late_gets_its_whole_bound_but_never_past_the_cap(int totalMs, int capMs, int sinceBreakMs, int expectedMs)
    {
        var r = DecoyLock.RemainingFromNow(TimeSpan.FromMilliseconds(totalMs), TimeSpan.FromMilliseconds(capMs), TimeSpan.FromMilliseconds(sinceBreakMs));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), r);
    }

    // ---- real locks, real children ----

    // The first ring is being answered (its handler has not returned). Another decoy's lock breaks meanwhile: its own answer cannot begin yet, so the lock must not be let go by the bound it
    // had at its break. Then the first answer ends, the second answer begins and sets its bound: counted from now (the time since the break is already past the first bound).
    [Fact]
    public void A_lock_that_breaks_during_another_answer_is_still_held_when_its_own_answer_begins()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string rel0 = HeadFile(ledger, 0), rel1 = HeadFile(ledger, 1);
        string path1 = Path.Combine(root, rel1);
        using var w = new DecoyWatch(root, ledger) { HoldLimitAtBreak = () => LongHold };
        var aRang = new ManualResetEventSlim(false);
        var endAnswer = new ManualResetEventSlim(false);
        w.Rang += _ => { aRang.Set(); endAnswer.Wait(30000); };    // the answer to the first ring is "running" until the test says
        w.Start();

        kids.Delete(Path.Combine(root, rel0));
        Assert.True(aRang.Wait(15000), "no ring");
        var second = kids.Delete(path1);
        Assert.True(Wait.Until(() => !w.HasLock(rel1), 15000), "the second lock did not break");
        // The bound it had at its break is 3 s: if that were all, the second child would be let through by now.
        Assert.False(second.WaitForExit(3600), "the second lock was let go before its own answer began (the other side went on)");
        Assert.True(File.Exists(path1));

        endAnswer.Set();
        var follows = w.Acknowledge();
        Assert.Contains(follows.Items, f => f.Rel == rel1);        // it was kept for its own answer
        // its answer begins (3.6 s after the break, past the first 3 s) and sets its bound: from now, so the freeze call has its time
        w.SetHoldLimit(rel1, LongHold);
        Assert.False(second.WaitForExit(150), "the bound of the answer was counted from the break: the lock was let go at once");
        Assert.True(File.Exists(path1));
        Assert.True(w.ReleaseBrokenLock(rel1));                    // the freeze call has been made: let it go
        Assert.True(second.WaitForExit(15000));
    }

    // A bound given as a fixed value (maxHold of the constructor, not asked at the break) is not the engine's to lengthen: it stays what it is, queued or not.
    [Fact]
    public void A_fixed_bound_is_not_lengthened_for_a_queued_lock()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string rel0 = HeadFile(ledger, 0), rel1 = HeadFile(ledger, 1);
        using var w = new DecoyWatch(root, ledger, Hold);
        var aRang = new ManualResetEventSlim(false);
        var endAnswer = new ManualResetEventSlim(false);
        w.Rang += _ => { aRang.Set(); endAnswer.Wait(30000); };
        w.Start();
        kids.Delete(Path.Combine(root, rel0));
        Assert.True(aRang.Wait(15000), "no ring");
        var second = kids.Delete(Path.Combine(root, rel1));
        Assert.True(second.WaitForExit(15000), "the fixed bound did not let the lock go");
        endAnswer.Set();
        w.Acknowledge();
    }

    // Nobody ever answers it: the lock is still let go by its upper bound (design I7), at the cap = twice the bound + 1 s counted from its break, not later.
    [Fact]
    public void A_queued_lock_nobody_answers_is_let_go_at_the_cap()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string rel0 = HeadFile(ledger, 0), rel1 = HeadFile(ledger, 1);
        using var w = new DecoyWatch(root, ledger) { HoldLimitAtBreak = () => Hold };
        var aRang = new ManualResetEventSlim(false);
        var endAnswer = new ManualResetEventSlim(false);
        w.Rang += _ => { aRang.Set(); endAnswer.Wait(30000); };
        w.Start();

        kids.Delete(Path.Combine(root, rel0));
        Assert.True(aRang.Wait(15000), "no ring");
        var second = kids.Delete(Path.Combine(root, rel1));
        Assert.True(Wait.Until(() => !w.HasLock(rel1), 15000), "the second lock did not break");
        var sw = Stopwatch.StartNew();                              // (a little after the break: the measured time is shorter than the real one)
        Assert.True(second.WaitForExit(15000), "the lock was never let go (no upper bound)");
        long took = sw.ElapsedMilliseconds;
        Assert.InRange(took, 900, 1600 + 5000);                    // not at its own 0.3 s; at about the cap of 1.6 s (the upper side is wide for a loaded machine)
        endAnswer.Set();
        w.Acknowledge();
    }
}
