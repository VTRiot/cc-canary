using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

public class DecoyWatchTests
{
    private static (string root, DecoyLedger ledger) Place(TempDir t)
    {
        string root = t.Sub("guarded");
        return (root, DecoyPlacer.Place(root).Ledger);
    }

    private static string HeadFile(DecoyLedger l, int i = 0) => l.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(i).Rel;

    [Fact]
    public void Every_decoy_gets_a_lock_and_the_usable_count_is_all_of_them()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        using var w = new DecoyWatch(root, ledger);
        w.Start();
        Assert.Equal(0, w.LockFailureCount);
        Assert.Equal(ledger.Entries.Count(e => !e.IsDirectory), w.LockedCount);
        Assert.Equal(new UsableDecoys(256, 256), w.CountUsable());
        Assert.Null(w.Current);
    }

    [Fact]
    public void A_decoy_that_could_not_be_locked_is_counted_and_is_not_usable()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        string stuck = HeadFile(ledger, 7);
        using var holder = new FileStream(Path.Combine(root, stuck), FileMode.Open, FileAccess.Read, FileShare.None);
        using var w = new DecoyWatch(root, ledger);
        w.Start();
        Assert.Equal(1, w.LockFailureCount);
        Assert.False(w.HasLock(stuck));
        Assert.Equal(new UsableDecoys(255, 256), w.CountUsable());
    }

    [Fact]
    public void A_child_deleting_a_decoy_rings_once_is_made_to_wait_and_the_later_notice_is_only_counted()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        var rings = new List<RingEpisode>();
        w.Rang += r => { lock (rings) rings.Add(r); };
        w.Start();
        string target = HeadFile(ledger, 3);
        var child = kids.Delete(Path.Combine(root, target));
        Wait.Rang(() => { lock (rings) return rings.Count > 0; }, child);
        var ring = rings[0];
        Assert.Equal(RingSource.Lock, ring.Source); // the lock comes before the deletion is done
        Assert.Equal(target, ring.Rel);
        Assert.NotNull(ring.Lock);
        Assert.False(child.WaitForExit(700), "the delete finished while the lock was held");
        Assert.True(File.Exists(Path.Combine(root, target)));
        Assert.False(w.HasLock(target));                 // broken: not usable until taken again
        w.ReleaseLock(target);
        Assert.True(child.WaitForExit(10000));
        Assert.Equal(255, w.CountUsable().Usable);       // (hashing the decoys before the release would queue behind the break)
        Assert.True(Wait.Until(() => ring.FollowCount >= 1), "the change notice was not counted");
        Thread.Sleep(200);
        lock (rings) Assert.Single(rings);               // still one ring for the whole episode
        Assert.Same(ring, w.Current);
    }

    [Fact]
    public void After_the_ring_is_acknowledged_the_next_event_rings_again()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        int rings = 0;
        w.Rang += _ => Interlocked.Increment(ref rings);
        w.Start();
        var child = kids.Append(Path.Combine(root, HeadFile(ledger, 10)), "x");
        Assert.True(Wait.Until(() => Volatile.Read(ref rings) == 1));
        w.ReleaseAll();
        Assert.True(child.WaitForExit(10000));
        File.Delete(Path.Combine(root, HeadFile(ledger, 11)));
        Thread.Sleep(300);
        Assert.Equal(1, Volatile.Read(ref rings));       // same episode
        w.Acknowledge();
        Assert.Null(w.Current);
        File.Delete(Path.Combine(root, HeadFile(ledger, 12)));
        Assert.True(Wait.Until(() => Volatile.Read(ref rings) == 2));
    }

    [Fact]
    public void A_child_overwriting_a_decoy_rings_and_after_it_is_restored_the_lock_can_be_taken_again()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string target = HeadFile(ledger, 20);
        string path = Path.Combine(root, target);
        byte[] original = File.ReadAllBytes(path); // before the lock: reading the data of a locked decoy would ring
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        RingEpisode? ring = null;
        w.Rang += r => ring = r;
        w.Start();
        var child = kids.Overwrite(path, "changed");
        Wait.Rang(() => ring is not null, child);
        Assert.Equal(target, ring!.Rel);
        Assert.False(child.WaitForExit(700));
        w.ReleaseLock(target);
        Assert.True(child.WaitForExit(10000));
        Assert.Equal(255, w.CountUsable().Usable);       // the file no longer matches the ledger (size)
        File.WriteAllBytes(path, original);              // put it back (the later work of the service)
        Assert.True(w.Retake(target));
        Assert.True(w.HasLock(target));
        Assert.Equal(new UsableDecoys(256, 256), w.CountUsable());
        Assert.Equal(0, w.LockFailureCount);
    }

    [Fact]
    public void Touching_something_that_is_not_a_decoy_does_not_ring()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string mine = Path.Combine(root, "memo.txt");
        File.WriteAllText(mine, "mine");
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        int rings = 0;
        w.Rang += _ => Interlocked.Increment(ref rings);
        w.Start();
        Assert.True(kids.Overwrite(mine, "again").WaitForExit(10000));
        Assert.True(kids.Delete(mine).WaitForExit(10000));
        File.WriteAllText(Path.Combine(root, "newfile.txt"), "n");
        Thread.Sleep(500);
        Assert.Equal(0, Volatile.Read(ref rings));
        Assert.Null(w.Current);
        // and it is still watching: a decoy does ring
        string decoy = HeadFile(ledger, 30);
        var child = kids.Delete(Path.Combine(root, decoy));
        Assert.True(Wait.Until(() => Volatile.Read(ref rings) == 1));
        w.ReleaseLock(decoy);
        Assert.True(child.WaitForExit(10000));
    }

    [Fact]
    public void Disposing_returns_every_lock()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        string f = HeadFile(ledger, 40);
        var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        w.Start();
        w.Dispose();
        File.Delete(Path.Combine(root, f)); // would hang if a lock were still held
        Assert.False(File.Exists(Path.Combine(root, f)));
    }

    // ---- N28 stage 2 ----

    [Fact]
    public void RetakeMissing_does_not_touch_a_broken_lock_that_still_holds_the_other_side_and_waits_for_a_let_go_lock_to_settle()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var (root, ledger) = Place(t);
        string target = HeadFile(ledger, 5);
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        RingEpisode? ring = null;
        w.Rang += r => ring = r;
        w.Start();
        var child = kids.Append(Path.Combine(root, target), "x");   // opens it for writing: the lock breaks and the other side waits
        Wait.Rang(() => ring is not null, child);
        Assert.False(child.WaitForExit(700), "the other side's open went through while the lock was held");
        Assert.False(w.HasLock(target));   // broken: not usable
        Assert.Equal(1, w.MissingLockCount);

        w.RetakeMissing();   // R28-h: a broken lock is not touched (taking it away would let the other side's open go through before the answer)
        Assert.False(child.WaitForExit(700), "RetakeMissing took the broken lock away: the other side's open went through");
        Assert.False(w.HasLock(target));
        Assert.Equal(1, w.MissingLockCount);

        w.ReleaseLock(target);
        Assert.True(w.SetReleasedAgeForTest(target, -3_600_000));   // "let go this very moment", whatever the time it takes to reach the check (no race with the threshold)
        w.RetakeMissing();   // let go a moment ago (less than RetakeSettleMs): the other side's pending open is about to complete, a lock taken now would be broken at once
        Assert.False(w.HasLock(target), "a lock let go a moment ago was taken again at once");
        Assert.True(child.WaitForExit(10000));
        Assert.True(w.SetReleasedAgeForTest(target, 0));   // let go 0 ms ago (a non-negative age below the threshold: the case that really happens; time only moves on, so it is below RetakeSettleMs unless the test stalls for 500 ms)
        w.RetakeMissing();
        Assert.False(w.HasLock(target), "a lock let go 0 ms ago (below RetakeSettleMs) was taken again");
        Assert.True(w.SetReleasedAgeForTest(target, DecoyWatch.RetakeSettleMs));   // let go at least the threshold ago (time only moves on)
        w.RetakeMissing();
        Assert.True(w.HasLock(target), "a lock let go long enough ago was not taken again");
        Assert.Equal(0, w.MissingLockCount);
    }

    [Fact]
    public void MissingLockCount_counts_the_decoy_files_that_are_there_without_a_lock_and_not_the_history_of_failed_takes()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        string stuck = HeadFile(ledger, 7), gone = HeadFile(ledger, 8);
        var holder = new FileStream(Path.Combine(root, stuck), FileMode.Open, FileAccess.Read, FileShare.None);
        var holder2 = new FileStream(Path.Combine(root, gone), FileMode.Open, FileAccess.Read, FileShare.None);
        using var w = new DecoyWatch(root, ledger);
        w.Start();
        Assert.Equal(2, w.LockFailureCount);
        Assert.Equal(2, w.MissingLockCount);
        holder2.Dispose();
        File.Delete(Path.Combine(root, gone));   // not locked, so it can be deleted: the take failed before and the file is not there now
        w.RetakeMissing();
        Assert.Equal(2, w.LockFailureCount);     // the history: still two failed takes
        Assert.Equal(1, w.MissingLockCount);     // the files that are there without a lock: only the one the other side still holds
        holder.Dispose();
        w.RetakeMissing();
        Assert.Equal(0, w.MissingLockCount);
    }

    [Fact]
    public void AllIdleForTest_says_idle_only_while_none_of_the_watches_has_a_ring_open_or_a_received_deletion_not_handed_over()
    {
        using var t1 = new TempDir(); using var t2 = new TempDir();
        using var kids = new ChildSet();
        var (r1, l1) = Place(t1); var (r2, l2) = Place(t2);
        string memo = Path.Combine(r2, "memo.txt"); File.WriteAllText(memo, "m");
        using var w1 = new DecoyWatch(r1, l1, Timeout.InfiniteTimeSpan);
        using var w2 = new DecoyWatch(r2, l2, Timeout.InfiniteTimeSpan) { GuardAll = true };
        var both = new[] { w1, w2 };
        var held = new ManualResetEventSlim(false); var go = new ManualResetEventSlim(false);
        w2.AfterRealDeleteReceived = c => { held.Set(); go.Wait(20000); };
        RingEpisode? ring = null; w1.Rang += r => ring = r;
        w1.Start(); w2.Start();
        Assert.True(DecoyWatch.AllIdleForTest(Array.Empty<DecoyWatch>()));
        Assert.True(DecoyWatch.AllIdleForTest(both));

        string target = HeadFile(l1, 3);
        var child = kids.Append(Path.Combine(r1, target), "x");   // a ring in w1 (K1)
        Wait.Rang(() => ring is not null, child);
        Assert.False(DecoyWatch.AllIdleForTest(both), "a ring is open in the first watch");
        w1.ReleaseLock(target);
        Assert.True(child.WaitForExit(10000));
        w1.Acknowledge();
        Assert.True(DecoyWatch.AllIdleForTest(both));

        File.Delete(memo);   // a received deletion not handed over (K3) in the second watch
        Assert.True(held.Wait(10000), "the deletion was not received");
        Assert.False(DecoyWatch.AllIdleForTest(both), "a received deletion is not handed over in the second watch");
        Assert.False(DecoyWatch.AllIdleForTest(new[] { w2 }));
        Assert.True(DecoyWatch.AllIdleForTest(new[] { w1 }));
        go.Set();
        Assert.True(Wait.Until(() => DecoyWatch.AllIdleForTest(both)), "the deletion was handed over and the watches are not idle");
    }

    [Fact]
    public void AllIdleForTest_reads_the_watches_at_one_moment_not_one_after_the_other()
    {
        using var t1 = new TempDir(); using var t2 = new TempDir();
        var (r1, l1) = Place(t1); var (r2, l2) = Place(t2);
        using var w1 = new DecoyWatch(r1, l1, Timeout.InfiniteTimeSpan);
        using var w2 = new DecoyWatch(r2, l2, Timeout.InfiniteTimeSpan);
        var inFlight = typeof(DecoyWatch).GetField("_realInFlight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var gateOf = typeof(DecoyWatch).GetField("_gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        void Set(DecoyWatch w, int n) { lock (gateOf.GetValue(w)!) inFlight.SetValue(w, n); }
        Set(w2, 1);   // the second watch has a received deletion not handed over; the first has not
        // The swap, made while the first watch has been read as idle: the first watch gets busy (a deletion arrives in it), and only AFTER that the second one gets idle.
        // At no moment are both idle. A reading that lets go of the first gate before it reads the second would see "idle, idle"; one that holds all the gates cannot be swapped under: the first watch's change waits for its gate.
        var firstBusy = Task.CompletedTask; Task secondIdle = Task.CompletedTask;
        var secondDone = new ManualResetEventSlim(false); var started = new ManualResetEventSlim(false);
        bool startedInTime = false, swapDoneInside = true;
        bool idle = DecoyWatch.AllIdleForTest(new[] { w1, w2 }, i =>
        {
            if (i != 0) return;
            firstBusy = Task.Run(() => { started.Set(); Set(w1, 1); });
            secondIdle = Task.Run(() =>
            {
                try { if (!firstBusy.Wait(20000)) throw new TimeoutException("the first watch never got busy"); Set(w2, 0); }
                finally { secondDone.Set(); }
            });
            // The swap is first waited for to START (a positive signal, so a slow start of the task is not mistaken for "the swap is blocked"); then it gets 500 ms for two assignments.
            startedInTime = started.Wait(20000);
            swapDoneInside = secondDone.Wait(500);   // a reading that does not hold the gate sees the swap complete here; one that holds it does not (the wait ends by its limit: the EXPECTED result is a timeout)
        });
        Assert.True(startedInTime, "the swap task did not start: the test did not set up the order it needs");
        Assert.False(swapDoneInside, "the swap completed while the first watch was being read: its gate was not held");
        Assert.False(idle, "the readings were taken one after the other: 'both idle' was seen although they never were at the same time");
        Assert.True(SpinWait.SpinUntil(() => firstBusy.IsCompleted && secondIdle.IsCompleted, 20000));
        Assert.False(secondIdle.IsFaulted, "the swap task failed: " + secondIdle.Exception);
        Assert.False(DecoyWatch.AllIdleForTest(new[] { w1, w2 }));
    }

    [Fact]
    public void The_public_AllIdleForTest_takes_no_callback_the_one_with_a_mark_is_not_public()
    {
        var all = typeof(DecoyWatch).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Where(m => m.Name == "AllIdleForTest").ToList();
        Assert.Equal(2, all.Count);
        var publics = all.Where(m => m.IsPublic).ToList();
        Assert.Single(publics);
        Assert.Single(publics[0].GetParameters());   // no code of a caller runs while the gates are held
        Assert.Contains(all, m => !m.IsPublic && m.GetParameters().Length == 2);
    }

    [Fact]
    public void RetakeReleased_takes_a_lock_again_only_when_it_was_let_go_at_least_RetakeSettleMs_ago()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        string target = HeadFile(ledger, 3);
        using var w = new DecoyWatch(root, ledger);
        w.Start();
        Assert.True(w.HasLock(target));
        Assert.True(w.ReleaseLock(target));
        Assert.True(w.SetReleasedAgeForTest(target, -3_600_000));   // "let go this very moment", whatever the time it takes to reach the check
        w.RetakeReleased();
        Assert.False(w.HasLock(target), "a lock let go a moment ago was taken again at once");
        Assert.True(w.SetReleasedAgeForTest(target, 0));   // a non-negative age below the threshold (the case that really happens; below RetakeSettleMs unless the test stalls for 500 ms)
        w.RetakeReleased();
        Assert.False(w.HasLock(target), "a lock let go 0 ms ago (below RetakeSettleMs) was taken again");
        Assert.True(w.SetReleasedAgeForTest(target, DecoyWatch.RetakeSettleMs));   // let go at least the threshold ago (time only moves on; the boundary itself: equal to the threshold at the first reading, larger afterwards)
        w.RetakeReleased();
        Assert.True(w.HasLock(target), "a lock let go long enough ago was not taken again");
    }
}
