using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

// The lock of a ring is held until the freeze call, at the longest the deadline of the settings + 1 s (not a fixed 3 s).
// Real cmd.exe children delete a real decoy and really wait on its lock. Nothing runs hot: the time passes by waiting (the longest test waits about 4 s).
[Collection("RealFreeze")]   // B36 (2026-12-16): its deadline test times a lock's bound; run alone (see TestCollections.cs)
public class LockHoldTests
{
    private static FreezeExclusionPolicy Policy() =>
        new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>());

    // MaxHold is NOT given: the engine owns the bound.
    private static EngineOptions Opt(TempDir t, FakeSource src, TimeSpan? wait) =>
        new(t.Sub("cfg"), null, null, src, Policy(), JobKillOnClose: true, AttributionWait: wait);

    private static WatchEngine Started(EngineOptions o, string place)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        return e;
    }

    private static string FirstHeadFile(EngineOptions o, string place)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel);
    }

    private static bool IsFrozen(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    // time order: ring at ~0 s -> (the deadline is 5 s) -> the record arrives at 3.5 s -> the opponent is decided -> freeze call -> the lock is let go -> the freeze is looked at.
    // With the old fixed 3 s the lock was let go at 3 s: the deleter had deleted the decoy before it was decided.
    [Fact]
    public void An_opponent_decided_after_three_seconds_is_frozen_before_the_lock_is_let_go()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, TimeSpan.FromSeconds(5));
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);

        var started = DateTimeOffset.UtcNow;
        var del = kids.Delete(decoy);
        Thread.Sleep(3500);   // the record of who it was reaches the service late
        Assert.False(del.HasExited, "the deleter went on before it was decided (the lock was let go early)");
        Assert.True(File.Exists(decoy));
        var id = ProcessProbe.TryGetIdentity(del.Id)!.Value;
        src.Emit(new ProcessBirth(id, Environment.ProcessId, "ping.exe", null, null));
        src.Emit(new FileOpen(del.Id, null, decoy, started.AddMilliseconds(50), FileOpKind.Delete));

        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Stopped?.Count > 0), "nobody was stopped");
        var party = Assert.Single(e.BuildStatus("t", DateTimeOffset.Now).Stopped!);
        Assert.Equal(del.Id, party.Pid);
        Assert.True(Wait.Until(() => IsFrozen(del)), "the deleter is not frozen: " + party.Note);
        Thread.Sleep(500);
        Assert.True(File.Exists(decoy), "the decoy was deleted: the lock was let go before the freeze");
        Assert.False(del.HasExited);
    }

    // nobody is decided: the lock is let go by its upper bound = the deadline in the settings + 1 s (changed after the locks were taken: applies from this ring)
    [Theory]
    [InlineData(500)]
    public void With_nobody_to_freeze_the_lock_is_let_go_at_the_deadline_in_the_settings_plus_one_second(int deadline)
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, null);
        string place = t.Sub("place");
        using var e = Started(o, place);
        Assert.Equal(WatchEngine.AttributionChange.Done, e.ChangeAttributionWindow(2000, 100, deadline, out _));
        string decoy = FirstHeadFile(o, place);

        var del = kids.Delete(decoy);
        // counted from the ring (the place is P6 from the break on): the start-up of the child, slow on a loaded machine, is not part of the hold
        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Places.Single().State == PlaceState.P6RangCleaning, 15000), "no ring");
        var sw = Stopwatch.StartNew();
        Assert.True(del.WaitForExit(15000), "the lock was never let go");
        long took = sw.ElapsedMilliseconds;
        int hold = deadline + 1000;
        Assert.InRange(took, hold - 700, hold + 700);   // (the status is read a little after the break, so the lower side is wide; the old fixed 3 s is outside it)
        Assert.False(File.Exists(decoy));
    }

    // a longer deadline lengthens the hold: at 4 s after the ring the lock is still held (the old fixed 3 s had let it go), and it is let go by about the deadline + 1 s
    [Fact]
    public void A_longer_deadline_in_the_settings_holds_the_lock_longer_than_three_seconds()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, null);
        string place = t.Sub("place");
        using var e = Started(o, place);
        Assert.Equal(WatchEngine.AttributionChange.Done, e.ChangeAttributionWindow(2000, 100, 4000, out _));
        string decoy = FirstHeadFile(o, place);

        var del = kids.Delete(decoy);
        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Places.Single().State == PlaceState.P6RangCleaning, 15000), "no ring");
        Thread.Sleep(3300);
        Assert.False(del.HasExited, "the lock was let go after the old fixed 3 s");
        Assert.True(del.WaitForExit(15000), "the lock was never let go");
        Assert.False(File.Exists(decoy));
    }
}
