using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// The alert's own signal (design 02 section 3 item 5, docs/10 P6): while a place is in P6 (a decoy rang, the clean-up is not done) the deletion of an ordinary file in it rings too.
/// Test folders and children the test starts itself only; the record of who did it is fed by hand (FakeSource), as in StopTests.
/// </summary>
public class RealDeleteAlertTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private static EngineOptions Opt(TempDir t, FakeSource src)
        => new(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(3));

    private static WatchEngine Started(EngineOptions o, string place)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        return e;
    }

    private static string HeadFile(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);
    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");
    private static ProcessBirth Born(ProcessIdentity id, string image) => new(id, Environment.ProcessId, image, null, null);
    private static FileOpen Del(Process p, string path) => new(p.Id, null, path, DateTimeOffset.UtcNow, FileOpKind.Delete);

    private static RingRecord[] Rings(EngineOptions o) =>
        RestartInP6Tests.RingLines(o).Select(l => System.Text.Json.JsonSerializer.Deserialize<RingRecord>(l)!).ToArray();   // read with sharing allowed (the service may be appending); RingLines gives only lines that reached the writer's newline

    private static bool IsFrozen(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    /// <summary>
    /// Waits for the condition and, meanwhile, keeps putting the child's request in the record (the test's own account of the history). The real request of a child always lands inside the
    /// window of the record; here the child's start-up under a loaded machine could outlast the 2 s before-window of a single entry, and the answer would be Unknown for a reason that is not under test.
    /// </summary>
    private static bool UntilEmitting(Func<bool> cond, Action emit, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        long last = -1000;
        while (sw.ElapsedMilliseconds < ms)
        {
            if (sw.ElapsedMilliseconds - last >= 50) { last = sw.ElapsedMilliseconds; emit(); }
            if (cond()) return true;
            Thread.Sleep(10);
        }
        return cond();
    }

    /// <summary>A decoy rings (the first child, frozen): the place is P6 afterwards. Returns that first child.</summary>
    private static Process RingOnce(WatchEngine e, EngineOptions o, FakeSource src, ChildSet kids, string place)
    {
        string decoy = HeadFile(o, place, 0);
        var first = kids.Sleeper();
        src.Emit(Born(Id(first), "ping.exe"));
        src.Emit(Del(first, decoy));
        kids.Delete(decoy);
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 1 && Status(e).Places[0].State == PlaceState.P6RangCleaning, () => src.Emit(Del(first, decoy))),
            "the decoy ring did not make the place P6: attribution=" + Status(e).Attribution + " rings=" + Rings(o).Length + " notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => IsFrozen(first)));
        Assert.True(Wait.Until(() => Rings(o).Length == 1));
        return first;
    }

    [Fact]
    public void In_P6_the_deletion_of_an_ordinary_file_rings_and_its_new_culprit_is_frozen()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        using var e = Started(o, place);
        var first = RingOnce(e, o, src, kids, place);

        var second = kids.Sleeper();
        src.Emit(Born(Id(second), "ping.exe"));
        src.Emit(Del(second, real));
        kids.Delete(real);

        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 2, () => src.Emit(Del(second, real))),
            "the culprit of the ordinary file was not listed: attribution=" + Status(e).Attribution + " rings=" + string.Join(" ; ", Rings(o).Select(r => r.Source + "/" + r.Attribution)) + " notes=" + string.Join(" | ", e.Notes));
        var parties = Status(e).Stopped!;
        Assert.Equal(new[] { first.Id, second.Id }, parties.Select(p => p.Pid));
        Assert.All(parties, p => Assert.True(p.Frozen, p.Note));
        Assert.True(IsFrozen(second));
        Assert.True(Wait.Until(() => Rings(o).Length == 2));
        var rec = Rings(o)[1];
        Assert.Equal("RealFileDelete", rec.Source);
        Assert.Equal(real, rec.DecoyPath);
        Assert.Equal("Unique", rec.Attribution);
        Assert.Equal(second.Id, Assert.Single(rec.Stopped!).Pid);
        Assert.Equal(PlaceState.P6RangCleaning, Status(e).Places[0].State);
    }

    [Fact]
    public void Before_any_ring_the_deletion_of_an_ordinary_file_is_not_a_signal()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        using var e = Started(o, place);
        Assert.Equal(PlaceState.P2Watching, Status(e).Places[0].State);

        var sleeper = kids.Sleeper();
        src.Emit(Born(Id(sleeper), "ping.exe"));
        src.Emit(Del(sleeper, real));
        var del = kids.Delete(real);
        Assert.True(del.WaitForExit(10000));
        Assert.True(Wait.Until(() => !File.Exists(real)));
        Thread.Sleep(1500);   // longer than a response would take
        Assert.Empty(Rings(o));
        Assert.Empty(Status(e).Stopped ?? new List<StoppedParty>());
        Assert.Equal(PlaceState.P2Watching, Status(e).Places[0].State);
        Assert.False(IsFrozen(sleeper));
    }

    [Fact]
    public void In_P6_the_services_own_probe_file_is_not_a_signal_but_an_ordinary_file_still_is()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        File.WriteAllText(real, "data");
        using var e = Started(o, place);
        RingOnce(e, o, src, kids, place);

        // what the inspection's write check does: create a file of that name and take it away again
        string probe = Path.Combine(place, "cccanary_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
        using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        Assert.True(Wait.Until(() => !File.Exists(probe)));
        Thread.Sleep(1000);
        Assert.Equal(0, e.RealResponseStats.Responses);   // no answer even started (an answer to an unknown culprit would write its line only after the wait for the record)
        Assert.Single(Rings(o));
        Assert.Single(Status(e).Stopped!);

        // the watch is alive: an ordinary file after it does ring
        var second = kids.Sleeper();
        src.Emit(Born(Id(second), "ping.exe"));
        src.Emit(Del(second, real));
        kids.Delete(real);
        Assert.True(UntilEmitting(() => Rings(o).Length == 2, () => src.Emit(Del(second, real))), "the ordinary file after the probe did not ring");
        Assert.Equal("RealFileDelete", Rings(o)[1].Source);
    }
    [Fact]
    public void A_storm_of_deletions_in_P6_is_answered_one_round_at_a_time_and_the_same_culprit_is_listed_once()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        string bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        var files = Enumerable.Range(0, 200).Select(i => Path.Combine(bulk, "zz_f" + i.ToString("D3") + ".txt")).ToList();
        foreach (var f in files) File.WriteAllText(f, "x");
        using var e = Started(o, place);
        var first = RingOnce(e, o, src, kids, place);

        var culprit = kids.Sleeper();
        src.Emit(Born(Id(culprit), "ping.exe"));
        foreach (var f in files) src.Emit(Del(culprit, f));
        // The files really go at once, here and now (the record above says it was the child: the test's own account of the history). A child process for this would only add its start-up
        // time to the 2 s window of the record, and a loaded machine then makes the test answer Unknown for a reason that is not under test.
        foreach (var f in files) File.Delete(f);
        Assert.Empty(Directory.GetFiles(bulk));

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count == 2), "the culprit of the storm was not listed: stopped=" + string.Join(",", (Status(e).Stopped ?? new List<StoppedParty>()).Select(p => p.Pid + (p.Frozen ? "F" : "-") + p.Note)) + " culprit=" + culprit.Id + " first=" + first.Id
            + " stats=" + e.RealResponseStats + " rings=" + string.Join(" ; ", Rings(o).Select(r => r.Source + "/" + r.Attribution + "/" + r.Detail)) + " notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => Status(e).Stopped!.All(p => p.Frozen)));
        Assert.True(Wait.Until(() => Status(e).Stopped!.Count == 2 && Status(e).Places[0].State == PlaceState.P6RangCleaning));
        Thread.Sleep(1500);   // the rounds that are still pending have run
        var parties = Status(e).Stopped!;
        Assert.Equal(new[] { first.Id, culprit.Id }, parties.Select(p => p.Pid));   // the same culprit once, however many rounds named it
        var (responses, maxConcurrent) = e.RealResponseStats;
        Assert.InRange(responses, 1, 20);   // 200 deletions did not make 200 answers
        Assert.Equal(1, maxConcurrent);     // one answer at a time for the place
        var real = Rings(o).Where(r => r.Source == "RealFileDelete").ToArray();
        Assert.Equal(responses, real.Length);   // one record per answer
        Assert.True(real.Sum(r => int.Parse(r.Detail!.Split(' ')[0])) <= 200);
        Assert.True(IsFrozen(culprit));
        // nothing is left counted as "a ring being judged": a settlement is not kept waiting for ever
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.False(rep.Busy);
        Assert.Equal(0, rep.Remaining);
    }
}
