using System.Diagnostics;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

// The upper bound of a broken lock is asked for at the moment of the break (so a changed setting applies from the next break), and can be set again, counted from the break.
// A real oplock and a real cmd that deletes the file (it waits on the lock); nothing runs hot, the waiting is the lock's own.
[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class DecoyLockHoldTests
{
    private static string NewFile(TempDir t)
    {
        string f = Path.Combine(t.Sub("d"), "decoy_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(f, "decoy");
        return f;
    }

    [Fact]
    public void The_upper_bound_is_asked_at_the_break_and_not_when_the_lock_was_taken()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t);
        TimeSpan now = TimeSpan.FromSeconds(30);                         // what the question answers when the lock is taken
        var (lk, grant) = DecoyLock.TryAcquire(f, TimeSpan.FromSeconds(30), () => now);
        Assert.True(grant.Granted);
        using var _ = lk!;
        now = TimeSpan.FromMilliseconds(400);                            // the setting changed after the lock was taken, before the break
        var sw = Stopwatch.StartNew();
        var child = kids.Delete(f);
        Assert.True(child.WaitForExit(10000), "the lock was held for the 30 s of the time it was taken, not the 0.4 s asked at the break");
        Assert.InRange(sw.ElapsedMilliseconds, 300, 9000);   // (a loaded machine starts the child late; the 30 s of the time of the take is far outside)
        Assert.True(lk!.IsReleased);
    }

    [Fact]
    public void A_question_that_fails_keeps_the_fixed_bound()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f, TimeSpan.FromMilliseconds(500), () => throw new InvalidOperationException("no settings"));
        Assert.True(grant.Granted);
        using var _ = lk!;
        var child = kids.Delete(f);
        Assert.True(child.WaitForExit(10000), "the lock was never returned");
        Assert.True(lk!.IsReleased);
    }

    [Fact]
    public void SetHoldLimit_counts_from_the_break_shorter_or_longer_and_a_passed_limit_releases_at_once()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();

        // shorter than the bound it started with
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f, TimeSpan.FromSeconds(30));
        Assert.True(grant.Granted);
        using var _ = lk!;
        var broke = new ManualResetEventSlim(false);
        lk!.Broken += (_, _) => broke.Set();
        Assert.False(lk.IsBroken);
        lk.SetHoldLimit(TimeSpan.Zero);                                  // not broken yet: no effect
        Assert.True(lk.IsHeld);
        var child = kids.Delete(f);
        Assert.True(broke.Wait(10000));
        Assert.True(lk.IsBroken);
        var sw = Stopwatch.StartNew();
        lk.SetHoldLimit(TimeSpan.FromMilliseconds(600));                 // 0.6 s counted from the break
        Assert.True(Wait.Until(() => lk.IsReleased, 5000), "the new bound did not release the lock");
        Assert.InRange(sw.ElapsedMilliseconds, 400, 4000);   // about 0.6 s from the break (the 30 s it started with is far outside)
        Assert.False(lk.IsBroken);
        Assert.True(child.WaitForExit(15000));

        // a bound that has passed already releases at once
        string g = NewFile(t);
        var (lk2, grant2) = DecoyLock.TryAcquire(g, TimeSpan.FromSeconds(30));
        Assert.True(grant2.Granted);
        using var __ = lk2!;
        var broke2 = new ManualResetEventSlim(false);
        lk2!.Broken += (_, _) => broke2.Set();
        var child2 = kids.Delete(g);
        Assert.True(broke2.Wait(10000));
        Thread.Sleep(150);
        lk2.SetHoldLimit(TimeSpan.FromMilliseconds(50));
        Assert.True(lk2.IsReleased);
        Assert.True(child2.WaitForExit(10000));
    }

    [Fact]
    public void An_unbounded_lock_is_not_given_a_bound_by_SetHoldLimit()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted);
        using var _ = lk!;
        var broke = new ManualResetEventSlim(false);
        lk!.Broken += (_, _) => broke.Set();
        var child = kids.Delete(f);
        Assert.True(broke.Wait(10000));
        lk.SetHoldLimit(TimeSpan.Zero);
        Thread.Sleep(300);
        Assert.False(lk.IsReleased);                                     // only its owner lets it go
        lk.Release();
        Assert.True(child.WaitForExit(10000));
    }
}
