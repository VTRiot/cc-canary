using System.Diagnostics;
using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

/// <summary>
/// N4 first slice, fix 2: the watch's seal asks a check under its own gate, just before it is set, and the count the engine shares between its watches moves when a ring is made
/// or a deletion is received (and only then). Test folders only; no process is started.
/// Table: seal check (none / true / false) x ring (none / open / handled) x what the count does (a fresh ring, a ring that came while one is open, a re-raised ring, a ring after the seal).
/// </summary>
public class N4Fix2WatchTests
{
    private static (string root, DecoyLedger ledger) Place(TempDir t)
    {
        string root = t.Sub("guarded");
        return (root, DecoyPlacer.Place(root).Ledger);
    }

    private static string HeadFile(DecoyLedger l, int i = 0) => l.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(i).Rel;

    private static void Touch(DecoyWatch w, string rel)
    {
        long ts = Stopwatch.GetTimestamp();
        w.Note(RingSource.Change, rel, ts, null, new DecoyChange(rel, null, ChangeKind.Changed, ts), null);
    }

    [Fact]
    public void N4f2_the_seal_check_is_asked_before_the_seal_is_set_and_a_refusal_changes_nothing()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        var gen = new GenerationCounter();
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan) { Generation = gen };
        w.Start();
        string rel = HeadFile(ledger);

        int asked = 0;
        Assert.False(w.TrySeal(() => { asked++; return false; }));   // the check says no: not sealed
        Assert.Equal(1, asked);
        Touch(w, rel);                                                  // so a ring can still be made (a sealed watch makes none)
        Assert.NotNull(w.Current);
        w.Acknowledge();

        Assert.False(w.TrySeal(() => { asked++; return false; }));
        Assert.True(w.TrySeal(() => { asked++; return true; }));        // the check says yes: sealed
        Assert.Equal(3, asked);
        Touch(w, HeadFile(ledger, 1));
        Assert.Null(w.Current);                                         // sealed: no new ring
    }

    [Fact]
    public void N4f2_the_check_is_not_asked_while_a_ring_is_open_because_the_ring_refuses_first()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan);
        w.Start();
        Touch(w, HeadFile(ledger));
        bool asked = false;
        Assert.False(w.TrySeal(() => { asked = true; return true; }));
        Assert.False(asked);
        w.Acknowledge();
        Assert.True(w.TrySeal());   // no check: as before
    }

    [Fact]
    public void N4f2_the_count_moves_on_a_fresh_ring_and_on_a_re_raised_one_and_on_nothing_else()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        var gen = new GenerationCounter();
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan) { Generation = gen };
        w.Start();
        long g = gen.Value;
        Assert.False(w.TrySeal(() => false));
        Assert.Equal(g, gen.Value);                       // asking moves nothing

        Touch(w, HeadFile(ledger));                       // a fresh ring (K1)
        Assert.Equal(g + 1, gen.Value);
        Touch(w, HeadFile(ledger, 1));                    // a touch while the ring is open: a follow-up of it, not a new ring
        Assert.Equal(g + 1, gen.Value);
        w.Acknowledge();
        Assert.Equal(g + 1, gen.Value);                   // ending a ring moves nothing

        w.Reraise(new FollowUps(new List<(string Rel, long Ts)> { (HeadFile(ledger, 2), Stopwatch.GetTimestamp()) }, 0));   // a touch that was nobody's ring becomes one (K1)
        Assert.Equal(g + 2, gen.Value);
        w.Acknowledge();

        Assert.True(w.TrySeal());
        Touch(w, HeadFile(ledger, 3));                    // sealed: no ring, no move
        Assert.Equal(g + 2, gen.Value);
    }

    [Fact]
    public void N4f2_a_deletion_that_is_received_moves_the_count_once_and_a_watch_without_a_count_is_as_before()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        string memo = Path.Combine(root, "memo.txt"); File.WriteAllText(memo, "m");
        var gen = new GenerationCounter();
        using var w = new DecoyWatch(root, ledger, Timeout.InfiniteTimeSpan) { Generation = gen, GuardAll = true };
        var held = new ManualResetEventSlim(false); var go = new ManualResetEventSlim(false);
        w.AfterRealDeleteReceived = c => { held.Set(); go.Wait(20000); };
        w.Start();
        long g = gen.Value;
        File.Delete(memo);
        Assert.True(held.Wait(10000), "the deletion was not received");
        Assert.Equal(g + 1, gen.Value);                   // moved at the moment it was received (K3), under the gate
        Assert.False(w.IsIdle);
        go.Set();
        Assert.True(Wait.Until(() => w.IsIdle), "the deletion was not handed over");
        Assert.Equal(g + 1, gen.Value);

        using var t2 = new TempDir();
        var (r2, l2) = Place(t2);
        using var plain = new DecoyWatch(r2, l2, Timeout.InfiniteTimeSpan);   // no count given (Generation null): rings and seals work as before
        plain.Start();
        Touch(plain, HeadFile(l2));
        Assert.NotNull(plain.Current);
        plain.Acknowledge();
        Assert.True(plain.TrySeal());
    }
}
