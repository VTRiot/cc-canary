using CcCanary.Core.Decoys;
using CcCanary.Core.Tests.Decoys;
using CcCanary.Core.Watch;

namespace CcCanary.Core.Tests.Watch;

public class ChangeWatcherTests
{
    private static (string root, DecoyLedger ledger) Place(TempDir t)
    {
        string root = t.Sub("guarded");
        return (root, DecoyPlacer.Place(root).Ledger);
    }

    private static string HeadFile(DecoyLedger l, int i = 0) => l.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(i).Rel;

    [Fact]
    public void Deleted_renamed_and_written_decoys_are_notified_with_the_decoy_path()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        var got = new List<DecoyChange>();
        using var w = new ChangeWatcher(root, ledger);
        w.Notified += c => { lock (got) got.Add(c); };
        w.Start();
        string a = HeadFile(ledger, 1), b = HeadFile(ledger, 2), c3 = HeadFile(ledger, 3);
        File.Delete(Path.Combine(root, a));
        File.Move(Path.Combine(root, b), Path.Combine(root, b + ".old"));
        File.AppendAllText(Path.Combine(root, c3), "x");
        Assert.True(Wait.Until(() => { lock (got) return got.Any(x => x.Kind == ChangeKind.Deleted && x.Rel == a) && got.Any(x => x.Kind == ChangeKind.Renamed) && got.Any(x => x.Kind == ChangeKind.Changed && x.Rel == c3); }));
        lock (got)
        {
            var ren = got.First(x => x.Kind == ChangeKind.Renamed);
            Assert.Equal(b, ren.OldRel);
            Assert.Equal(b, ren.Rel);   // the decoy's own name: it is what the history of requests is asked with
            Assert.All(got, x => Assert.True(x.Timestamp > 0));
        }
    }

    [Fact]
    public void Things_that_are_not_decoys_are_not_notified()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        var got = new List<DecoyChange>();
        using var w = new ChangeWatcher(root, ledger);
        w.Notified += c => { lock (got) got.Add(c); };
        w.Start();
        string mine = Path.Combine(root, "memo.txt");
        File.WriteAllText(mine, "a"); File.AppendAllText(mine, "b"); File.Move(mine, mine + "2"); File.Delete(mine + "2");
        Directory.CreateDirectory(Path.Combine(root, "other")); File.WriteAllText(Path.Combine(root, "other", "x.txt"), "x");
        // a decoy folder gets a "changed" notice from the OS when something inside changes; that alone is not a decoy event
        string sentinel = HeadFile(ledger, 5);
        File.Delete(Path.Combine(root, sentinel));
        Assert.True(Wait.Until(() => { lock (got) return got.Any(x => x.Rel == sentinel); }));
        Thread.Sleep(200);
        lock (got)
        {
            Assert.All(got, x => Assert.True(ledger.Entries.Any(e => e.Rel == x.Rel), x.Rel));
            Assert.DoesNotContain(got, x => x.Kind == ChangeKind.Changed && ledger.Entries.Single(e => e.Rel == x.Rel).IsDirectory);
        }
    }

    [Fact]
    public void Ordinary_deletions_are_raised_only_while_GuardAll_is_on_and_never_for_the_services_own_probe_file()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        var real = new List<DecoyChange>();
        var decoys = new List<DecoyChange>();
        using var w = new ChangeWatcher(root, ledger);
        w.RealDeleted += c => { lock (real) real.Add(c); };
        w.Notified += c => { lock (decoys) decoys.Add(c); };
        w.Start();
        string a = Path.Combine(root, "memo_a.txt"), b = Path.Combine(root, "memo_b.txt"), c3 = Path.Combine(root, "memo_c.txt"), d = Path.Combine(root, "memo_d.txt");
        string probe = Path.Combine(root, "cccanary_probe_0123.tmp");
        foreach (var f in new[] { a, b, c3, d, probe }) File.WriteAllText(f, "x");

        // off (the default): a deletion of an ordinary file is not raised (a decoy's own deletion proves the watch is alive)
        File.Delete(a);
        string sentinel1 = HeadFile(ledger, 6);
        File.Delete(Path.Combine(root, sentinel1));
        Assert.True(Wait.Until(() => { lock (decoys) return decoys.Any(x => x.Rel == sentinel1); }));
        Thread.Sleep(200);
        lock (real) Assert.Empty(real);

        // on: an ordinary file is raised with its path; a rename and a write are not; the probe file is not; a decoy is a decoy event, not a real one
        w.GuardAll = true;
        File.AppendAllText(b, "y"); File.Move(c3, c3 + ".old");
        File.Delete(probe);
        File.Delete(d);
        string sentinel2 = HeadFile(ledger, 7);
        File.Delete(Path.Combine(root, sentinel2));
        Assert.True(Wait.Until(() => { lock (real) return real.Any(x => x.Rel == "memo_d.txt"); }));
        Assert.True(Wait.Until(() => { lock (decoys) return decoys.Any(x => x.Rel == sentinel2); }));
        Thread.Sleep(200);
        lock (real)
        {
            Assert.All(real, x => Assert.Equal(ChangeKind.Deleted, x.Kind));
            Assert.Equal(new[] { "memo_d.txt" }, real.Select(x => x.Rel));
        }
    }

    [Fact]
    public void When_the_notices_overflow_it_says_so()
    {
        using var t = new TempDir();
        var (root, ledger) = Place(t);
        using var w = new ChangeWatcher(root, ledger, 4096);
        using var inHandler = new ManualResetEventSlim(false);
        using var go = new ManualResetEventSlim(false);
        string? failure = null;
        w.Notified += _ => { inHandler.Set(); go.Wait(10000); }; // keeps the reader busy so the OS buffer fills
        w.Failed += (_, msg) => failure = msg;
        w.Start();
        File.Delete(Path.Combine(root, HeadFile(ledger, 0)));
        Assert.True(inHandler.Wait(10000));
        string noise = t.Sub("noise_elsewhere"); // not under the watched folder: use the watched folder itself for the flood
        for (int i = 0; i < 400; i++) File.WriteAllText(Path.Combine(root, "flood_" + i + "_with_a_long_name_to_fill_the_buffer.tmp"), "");
        go.Set();
        Assert.True(Wait.Until(() => failure is not null), "no failure was reported");
        Assert.False(string.IsNullOrEmpty(failure));
        Assert.NotNull(noise);
    }
}
