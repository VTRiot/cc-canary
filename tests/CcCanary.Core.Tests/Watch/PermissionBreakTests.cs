using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

/// <summary>B95: a write of a decoy's permissions (a real one, on files in a temp folder, no administrator) with a stand-in for the record of Windows.</summary>
public class PermissionBreakTests
{
    private sealed class Check : IPermissionCheck
    {
        public bool? Say;
        public readonly List<(string Path, long BrokeAt, Action<bool> Answer)> Asked = new();
        public int Count { get { lock (Asked) return Asked.Count; } }
        public void Ask(string path, long brokeAt, Action<bool> answer)
        {
            lock (Asked) Asked.Add((path, brokeAt, answer));
            if (Say is bool b) answer(b);
        }
    }

    // the record is there: the real keeper of the records, given one for the very break asked about
    private sealed class Recorded(PermissionWrites real) : IPermissionCheck
    {
        public void Ask(string path, long brokeAt, Action<bool> answer) { real.Noted(new[] { path }, brokeAt - 1); real.Ask(path, brokeAt, answer); }
    }

    private sealed class Bench : IDisposable
    {
        public readonly TempDir Dir = new();
        public readonly string Root;
        public readonly DecoyLedger Ledger;
        public readonly DecoyWatch W;
        public readonly List<RingEpisode> Rings = new();
        public readonly GenerationCounter Generation = new();
        public Bench(IPermissionCheck? check, bool guardAll = false, TimeSpan? maxHold = null)
        {
            Root = Dir.Sub("guarded");
            Ledger = DecoyPlacer.Place(Root).Ledger;
            W = new DecoyWatch(Root, Ledger, maxHold ?? Timeout.InfiniteTimeSpan) { PermissionCheck = check, GuardAll = guardAll, Generation = Generation };
            W.Rang += r => { lock (Rings) Rings.Add(r); };
            W.Start();
        }
        public int RingCount { get { lock (Rings) return Rings.Count; } }
        public string Rel(int i) => Ledger.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(i).Rel;
        public string Full(int i) => Path.Combine(Root, Rel(i));
        public void Dispose() { W.ReleaseAll(); W.Dispose(); Dir.Dispose(); }
    }

    private static Task Grant(string file) => Task.Factory.StartNew(() =>
    {
        var info = new FileInfo(file);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }, TaskCreationOptions.LongRunning);

    private static void Done(Task t) => Assert.True(t.Wait(10000), "the other side is still waiting");

    [Fact]
    public void A_permission_write_that_was_recorded_is_let_through_without_a_ring_and_the_lock_comes_back()
    {
        using var real = new PermissionWrites(() => { }) { WaitLimitMs = 60_000 };
        real.Open();
        using var b = new Bench(new Recorded(real));
        Done(Grant(b.Full(3)));
        Assert.True(Wait.Until(() => b.W.HasLock(b.Rel(3))), "the lock was not taken again");
        Assert.Equal(1, b.W.PermissionBreakCount);
        Assert.Equal(0, b.W.ReadOnlyBreakCount);
        Assert.Equal(0, b.RingCount);
        Assert.Null(b.W.Current);
        Assert.True(Wait.Until(() => b.W.IsIdle));
    }

    [Fact]
    public void A_permission_write_without_a_record_rings()
    {
        using var real = new PermissionWrites(() => { });
        real.Open();
        using var b = new Bench(real);
        var other = Grant(b.Full(3));
        Assert.True(Wait.Until(() => b.RingCount == 1), "no ring");
        var ring = b.Rings[0];
        Assert.Equal(RingSource.Lock, ring.Source);
        Assert.True(ring.Lock!.MayBePermissionWrite, "flags " + ring.Lock.Flags + " " + ring.Lock.OriginalLevel + " " + ring.Lock.NewLevel);
        Assert.Equal(ring.Lock.Timestamp, ring.FirstTimestamp);   // the time of the break, not of the answer
        Assert.False(other.IsCompleted);
        b.W.ReleaseAll();
        Done(other);
        Assert.Equal(0, b.W.PermissionBreakCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void While_the_answer_waits_the_watch_is_in_hand_and_cannot_be_sealed(bool yes)
    {
        var check = new Check();
        using var b = new Bench(check);
        long g0 = b.Generation.Value;
        var other = Grant(b.Full(3));
        Assert.True(Wait.Until(() => check.Count == 1));
        Assert.Null(b.W.Current);
        Assert.False(b.W.IsIdle);
        Assert.False(DecoyWatch.AllIdleForTest(new[] { b.W }));
        Assert.False(b.W.TrySeal());
        Assert.NotEqual(g0, b.Generation.Value);
        check.Asked[0].Answer(yes);
        if (yes)
        {
            Done(other);
            Assert.True(Wait.Until(() => b.W.IsIdle));
            Assert.Equal(0, b.RingCount);
            Assert.True(b.W.TrySeal());
        }
        else
        {
            Assert.Equal(1, b.RingCount);
            b.W.Acknowledge();
            Assert.True(b.W.IsIdle);
        }
    }

    [Fact]
    public void A_delete_is_never_asked_about()
    {
        var check = new Check { Say = true };
        using var b = new Bench(check);
        using var kids = new ChildSet();
        var child = kids.Delete(b.Full(3));
        Wait.Rang(() => b.RingCount > 0, child);
        Assert.Equal(0, check.Count);
        Assert.False(b.Rings[0].Lock!.MayBePermissionWrite);
    }

    [Theory]
    [InlineData(true)]    // at once, while there is no lock: the change notice tells it
    [InlineData(false)]   // after the lock is back
    public void A_delete_after_a_permission_write_rings(bool atOnce)
    {
        var check = new Check { Say = true };
        using var b = new Bench(check);
        Done(Grant(b.Full(3)));
        Assert.Equal(0, b.RingCount);
        if (!atOnce) Assert.True(Wait.Until(() => b.W.HasLock(b.Rel(3))));
        var delete = Task.Factory.StartNew(() => File.Delete(b.Full(3)), TaskCreationOptions.LongRunning);
        Assert.True(Wait.Until(() => b.RingCount == 1), "no ring");
        Assert.Equal(atOnce ? RingSource.Change : RingSource.Lock, b.Rings[0].Source);
        b.W.ReleaseAll();
        Done(delete);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("replace")]
    public void A_rename_of_the_folder_and_a_replacing_rename_make_the_same_shape_and_ring_without_a_record(string how)
    {
        using var real = new PermissionWrites(() => { });
        real.Open();
        using var b = new Bench(real, maxHold: TimeSpan.FromSeconds(20));
        string target = b.Full(3), folder = Path.GetDirectoryName(target)!;
        string mine = Path.Combine(b.Root, "mine.txt");
        File.WriteAllText(mine, "mine");
        var sw = Stopwatch.StartNew();
        var other = Task.Factory.StartNew(() => { if (how == "folder") Directory.Move(folder, folder + "_moved"); else File.Move(mine, target, true); }, TaskCreationOptions.LongRunning);
        Assert.True(Wait.Until(() => b.RingCount == 1), "no ring");
        Assert.True(sw.ElapsedMilliseconds >= 400, "it did not wait for a record: " + sw.ElapsedMilliseconds + " ms");
        Assert.True(b.Rings[0].Lock!.MayBePermissionWrite, "not the shape this test is about");
        Assert.Equal(0, b.W.PermissionBreakCount);
        Assert.True(Wait.Until(() => { b.W.ReleaseAll(); return other.IsCompleted; }), "the rename is still waiting");
    }

    [Fact]
    public void A_place_in_P6_does_not_ask_and_rings_at_once()
    {
        var check = new Check { Say = true };
        using var b = new Bench(check, guardAll: true);
        var other = Grant(b.Full(3));
        Assert.True(Wait.Until(() => b.RingCount == 1));
        Assert.Equal(0, check.Count);
        b.W.ReleaseAll();
        Done(other);
    }

    [Fact]
    public void While_a_ring_is_answered_it_does_not_ask_and_the_touch_is_kept_for_after()
    {
        var check = new Check { Say = true };
        using var b = new Bench(check);
        var delete = Task.Factory.StartNew(() => File.Delete(b.Full(1)), TaskCreationOptions.LongRunning);
        Assert.True(Wait.Until(() => b.RingCount == 1));
        var other = Grant(b.Full(3));
        Assert.True(Wait.Until(() => b.Rings[0].FollowCount > 0));
        Assert.Equal(0, check.Count);
        b.W.ReleaseAll();
        Done(other); Done(delete);
        Assert.Contains(b.W.Acknowledge().Items, f => f.Rel == b.Rel(3));
    }
}
