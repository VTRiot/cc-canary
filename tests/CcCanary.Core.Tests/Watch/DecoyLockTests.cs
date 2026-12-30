using System.Diagnostics;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

public class DecoyLockTests
{
    private static string NewFile(TempDir t, string text = "decoy")
    {
        string f = Path.Combine(t.Sub("d"), "decoy_" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(f, text);
        return f;
    }

    [Fact]
    public void A_lock_taken_on_a_thread_that_then_ends_stays_held_and_does_not_ring()
    {
        // A pending oplock request belongs to the thread that issued it: when that thread ends, Windows cancels the request (win32 995)
        // and the completion looked like "someone opened the decoy". The service takes locks on short-lived pool threads, so this must not happen.
        using var t = new TempDir();
        string f = NewFile(t);
        DecoyLock? lk = null;
        LockGrant? grant = null;
        var th = new Thread(() => { (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan); });
        th.Start();
        Assert.True(th.Join(10000));
        Assert.True(grant!.Granted, "win32=" + grant.Win32Error);
        using var _ = lk!;
        LockBreak? got = null;
        lk!.Broken += (_, b) => got = b;
        Thread.Sleep(800);   // the cancelled request would have completed long before this
        Assert.Null(got);
        Assert.True(lk.IsHeld);
    }

    [Fact]
    public void A_delete_by_another_process_rings_and_is_made_to_wait_until_the_lock_is_returned()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted, "win32=" + grant.Win32Error);
        using var _ = lk!;
        LockBreak? got = null;
        lk!.Broken += (_, b) => got = b;
        long before = Stopwatch.GetTimestamp();
        var child = kids.Delete(f);
        Wait.Rang(() => got is not null, child);
        Assert.Equal(f, got!.Path);
        Assert.True(got.Timestamp >= before && got.Timestamp <= Stopwatch.GetTimestamp());
        Assert.False(got.IsReadOnlyRequest);
        Assert.True(got.ModesProvided);
        Assert.NotEqual(0u, got.AccessMode!.Value & 0x10000); // the DELETE right
        // While we hold the lock the other side is kept waiting and the file is still there.
        Assert.False(child.WaitForExit(700), "the delete finished while the lock was held");
        Assert.True(File.Exists(f));
        lk.Release();
        Assert.True(child.WaitForExit(10000), "the delete did not go on after the lock was returned");
        Assert.True(Wait.Until(() => !File.Exists(f)));
        Assert.False(lk.IsHeld);
    }

    [Fact]
    public void A_write_by_another_process_rings_and_waits_too()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t, "before");
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted);
        using var _ = lk!;
        LockBreak? got = null;
        lk!.Broken += (_, b) => got = b;
        var child = kids.Overwrite(f, "changed");
        Wait.Rang(() => got is not null, child);
        Assert.True(got!.ModesProvided);
        Assert.NotEqual(0u, got.AccessMode!.Value & (0x2 | 0x4 | 0x40000000)); // write data / append / generic write
        Assert.False(child.WaitForExit(700), "the write finished while the lock was held");
        lk.Release(); // (no reading of the file before this: an open now would queue behind the break too)
        Assert.True(child.WaitForExit(10000));
        Assert.StartsWith("changed", File.ReadAllText(f));
    }

    [Fact]
    public void A_lock_is_always_returned_after_the_upper_bound_even_if_nobody_returns_it()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f, TimeSpan.FromMilliseconds(1000));
        Assert.True(grant.Granted);
        using var _ = lk!;
        int rings = 0;
        lk!.Broken += (_, _) => Interlocked.Increment(ref rings);
        var sw = Stopwatch.StartNew();
        var child = kids.Delete(f);
        Assert.True(child.WaitForExit(15000), "the lock was never returned");
        Assert.True(sw.ElapsedMilliseconds >= 800, "returned too early: " + sw.ElapsedMilliseconds); // it did wait for about the bound
        Assert.Equal(1, rings);
        Assert.False(File.Exists(f));
    }

    [Fact]
    public void Reading_only_the_attributes_does_not_ring_and_does_not_wait()
    {
        using var t = new TempDir();
        string f = NewFile(t, "hello");
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted);
        using var _ = lk!;
        int rings = 0;
        lk!.Broken += (_, _) => Interlocked.Increment(ref rings);
        Assert.True(File.Exists(f));
        Assert.Equal(5, new FileInfo(f).Length);
        Assert.True(new FileInfo(f).LastWriteTimeUtc > DateTime.UtcNow.AddHours(-1));
        Thread.Sleep(300);
        Assert.Equal(0, rings);
        Assert.True(lk.IsHeld);
    }

    // Reading the data does not break an RH lock whose own handle shares reading only (measured 2026-12-25). The tools are in LockToolTests.
    [Fact]
    public void Reading_the_data_does_not_ring_and_does_not_wait()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t, "hello");
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted, "win32=" + grant.Win32Error);
        using var _ = lk!;
        int rings = 0;
        lk!.Broken += (_, _) => Interlocked.Increment(ref rings);
        var child = kids.Run("type \"" + f + "\" > nul");
        Assert.True(child.WaitForExit(10000), "the read was made to wait");
        Assert.Equal(0, child.ExitCode);
        Thread.Sleep(300);
        Assert.Equal(0, rings);
        Assert.True(lk.IsHeld);
    }

    // The lock is live before its taker can subscribe: a delete that comes in between must not be lost.
    [Fact]
    public void A_break_that_came_before_anyone_listened_is_handed_to_the_first_listener_once()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        string f = NewFile(t, "hello");
        var (lk, grant) = DecoyLock.TryAcquire(f, Timeout.InfiniteTimeSpan);
        Assert.True(grant.Granted);
        using var _ = lk!;
        var child = kids.Run("del /f /q \"" + f + "\"");
        Assert.True(Wait.Until(() => lk!.IsBroken), "the lock did not break");
        Thread.Sleep(200);
        int first = 0, second = 0;
        LockBreak? got = null;
        lk!.Broken += (_, b) => { got = b; Interlocked.Increment(ref first); };
        lk.Broken += (_, _) => Interlocked.Increment(ref second);
        Assert.True(Wait.Until(() => Volatile.Read(ref first) == 1), "the break was lost");
        Assert.True(got!.ModesProvided);
        Assert.False(child.WaitForExit(300));   // still waiting
        Assert.Equal(1, first);
        Assert.Equal(0, second);
        lk.Release();
        Assert.True(child.WaitForExit(10000));
        Assert.False(File.Exists(f));
    }

    [Fact]
    public void A_file_that_cannot_be_locked_says_so()
    {
        using var t = new TempDir();
        string f = NewFile(t);
        using (var holder = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (lk, grant) = DecoyLock.TryAcquire(f);
            Assert.Null(lk);
            Assert.False(grant.Granted);
            Assert.NotEqual(0, grant.Win32Error);
        }
        var (lk2, grant2) = DecoyLock.TryAcquire(Path.Combine(t.Path, "not_there.txt"));
        Assert.Null(lk2);
        Assert.False(grant2.Granted);
        // and once the other holder is gone it can be locked
        var (lk3, grant3) = DecoyLock.TryAcquire(f);
        Assert.True(grant3.Granted);
        lk3!.Dispose();
    }

    [Fact]
    public void Release_is_repeatable_and_a_new_lock_can_be_taken_after_it()
    {
        using var t = new TempDir();
        string f = NewFile(t);
        var (lk, grant) = DecoyLock.TryAcquire(f);
        Assert.True(grant.Granted);
        Assert.True(lk!.IsHeld);
        lk.Release(); lk.Release();
        Assert.False(lk.IsHeld);
        lk.Dispose(); lk.Dispose();
        var (lk2, grant2) = DecoyLock.TryAcquire(f);
        Assert.True(grant2.Granted);
        Assert.True(lk2!.IsHeld);
        lk2.Dispose();
    }

    [Theory]
    [InlineData(true, 0x1u, true)]           // read data
    [InlineData(true, 0x80u, true)]          // read attributes
    [InlineData(true, 0x100081u, true)]      // read data + read attributes + synchronize
    [InlineData(true, 0x10001u, false)]      // read data + DELETE
    [InlineData(true, 0x2u, false)]          // write data
    [InlineData(true, 0x0u, false)]          // nothing given
    [InlineData(false, 0x1u, false)]         // the OS did not give the access: cannot tell, so a detection
    public void Only_a_request_that_is_known_to_be_read_only_is_not_a_detection(bool provided, uint access, bool readOnly)
    {
        var b = new LockBreak("x", 1, 7, 0, provided ? 2u : 0u, provided, provided ? access : null, null, 0);
        Assert.Equal(readOnly, b.IsReadOnlyRequest);
    }
}
