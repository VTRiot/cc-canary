using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// Review round 1, [5] and [6]: while a place is in P6 a touch of a decoy that comes (during the answer to a ring, or after it before the lock is put back) is answered, not dropped,
/// and the touches of ordinary files beyond what one answer looks at wait for the next answer. The history is fed by hand (FakeSource); the tests start their own children only.
/// </summary>
public class FollowTouchTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private static EngineOptions Opt(TempDir t, FakeSource src, int? batch = null, int? pending = null, int waitSeconds = 3)
        => new(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(waitSeconds), RealBatchLimit: batch, RealPendingLimit: pending);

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
    private static ProcessBirth Born(Process p, string image = "ping.exe") => new(Id(p), Environment.ProcessId, image, null, null);
    private static FileOpen Op(Process p, string path, DateTimeOffset t, FileOpKind k = FileOpKind.Delete) => new(p.Id, null, path, t, k);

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
        src.Emit(Born(first));
        src.Emit(Op(first, decoy, DateTimeOffset.UtcNow));
        kids.Delete(decoy);
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 1 && Status(e).Places[0].State == PlaceState.P6RangCleaning, () => src.Emit(Op(first, decoy, DateTimeOffset.UtcNow))),
            "the decoy ring did not make the place P6: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => IsFrozen(first)));
        Assert.True(Wait.Until(() => Rings(o).Length == 1));
        Assert.True(Wait.Until(() => !e.AnswersRunning), "the answers to the first ring did not finish");
        return first;
    }

    /// <summary>
    /// The records of one opponent on one path from a time taken before the delete was started until now, close enough together that one of them falls in the window of the notice (2 s before to 0.1 s after).
    /// A single record stamped before the delete is started misses the window when the child that deletes is slow to start (a full run on 2026-12-28; the same failure every time with a delay of 2.4 s put in).
    /// </summary>
    private static void EmitAcross(FakeSource src, Process p, string path, DateTimeOffset from)
    {
        for (var at = from; at <= DateTimeOffset.UtcNow; at += TimeSpan.FromMilliseconds(500)) src.Emit(Op(p, path, at));
    }

    // [5a] a touch that came while the ring was being answered is another opponent's: it used to be only counted
    [Fact]
    public void Another_opponent_touching_another_decoy_while_the_ring_is_answered_is_frozen_too()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, waitSeconds: 8);      // the answer to the first ring must still be waiting when its record is sent, also on a busy machine
        string place = t.Sub("place");
        using var e = Started(o, place);
        string d0 = HeadFile(o, place, 0), d1 = HeadFile(o, place, 1);
        var a = kids.Sleeper(); var b = kids.Sleeper();
        src.Emit(Born(a)); src.Emit(Born(b));

        var t0 = DateTimeOffset.UtcNow;
        kids.Delete(d0);                         // the ring; the record of who did it is not here yet, so the answer waits for it
        Assert.True(Wait.Until(() => e.AnswersRunning), "the ring was not being answered");
        var t1 = DateTimeOffset.UtcNow;
        kids.Delete(d1);                         // another opponent, another decoy, while the answer to the first ring waits
        Assert.True(Wait.Until(() => !File.Exists(d1)));
        EmitAcross(src, b, d1, t1);
        Thread.Sleep(600);                       // the notice of it has reached the watch (the lock is broken at once; the answer is still waiting)
        EmitAcross(src, a, d0, t0);              // now the record of the first ring arrives

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count == 2),
            "the second opponent was not listed: stopped=" + string.Join(",", (Status(e).Stopped ?? new List<StoppedParty>()).Select(p => p.Pid + (p.Frozen ? "F" : "-") + p.Note)) + " notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(new[] { a.Id, b.Id }.OrderBy(x => x), Status(e).Stopped!.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(Status(e).Stopped!, p => Assert.True(p.Frozen, p.Note));
        Assert.True(Wait.Until(() => IsFrozen(a) && IsFrozen(b)));
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "DecoyTouchAfterRing")));
        var line = Rings(o).Single(r => r.Source == "DecoyTouchAfterRing");
        Assert.Contains(line.Stopped!, p => p.Pid == b.Id);
        Assert.True(Wait.Until(() => !e.AnswersRunning));
    }

    // [5b] after the answer, before the lock is put back: a touch of the decoy that already rang. Used to be thrown away as "the tail of the same incident".
    [Fact]
    public void Another_opponent_touching_the_decoy_that_already_rang_is_frozen_too()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        var first = RingOnce(e, o, src, kids, place);
        string d0 = HeadFile(o, place, 0);

        var b = kids.Sleeper();
        src.Emit(Born(b));
        src.Emit(Op(b, d0, DateTimeOffset.UtcNow, FileOpKind.Write));
        // the same decoy touched again (the record says: by b). The name cannot be made again while the ring's own lock still holds the deleted file (at most the hold of 1 s): try until it can.
        Assert.True(Wait.Until(() => { try { File.WriteAllText(d0, "again"); return true; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } }), "the decoy could not be written again");
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 2, () => src.Emit(Op(b, d0, DateTimeOffset.UtcNow, FileOpKind.Write))),
            "the second opponent of the same decoy was not listed: notes=" + string.Join(" | ", e.Notes));
        Assert.Equal(new[] { first.Id, b.Id }.OrderBy(x => x), Status(e).Stopped!.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(Status(e).Stopped!, p => Assert.True(p.Frozen, p.Note));
        Assert.True(Wait.Until(() => IsFrozen(b)));
    }

    // B51 fix 1 [5]: the line for a touch of the decoy that already rang is stamped with the earliest of the touches AND the ring they follow (as it was before B51), not with the touch alone
    [Fact]
    public void The_line_for_a_touch_after_the_ring_is_stamped_at_the_ring_not_at_the_touch()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        var first = RingOnce(e, o, src, kids, place);
        string d0 = HeadFile(o, place, 0);
        var ringLine = Rings(o).Single();
        Thread.Sleep(1200);   // the touch comes well after the ring (more than the line's tolerance below), so a line stamped at the touch alone is told from one stamped at the ring

        var b = kids.Sleeper();
        src.Emit(Born(b));
        src.Emit(Op(b, d0, DateTimeOffset.UtcNow, FileOpKind.Write));
        Assert.True(Wait.Until(() => { try { File.WriteAllText(d0, "again"); return true; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } }), "the decoy could not be written again");
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 2, () => src.Emit(Op(b, d0, DateTimeOffset.UtcNow, FileOpKind.Write))),
            "the second opponent of the same decoy was not listed: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "DecoyTouchAfterRing")));
        var line = Rings(o).First(r => r.Source == "DecoyTouchAfterRing");
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        // the touch came later than the ring by the time the decoy could be written again (the lock's hold): the line is stamped at the ring
        Assert.True((line.Time - ringLine.Time).Duration() < TimeSpan.FromMilliseconds(200), "line " + line.Time.ToString("O") + " ring " + ringLine.Time.ToString("O"));
    }

    // [5] negative: the same incident's own notices must not freeze anybody else, and write no second line
    [Fact]
    public void The_tail_of_the_same_incident_freezes_nobody_new_and_adds_no_line_even_with_a_registered_agent_alive()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        var agent = kids.Sleeper();
        src.Emit(Born(agent, "claude.exe"));      // a registered AI agent, alive, unrelated to the culprit

        var first = RingOnce(e, o, src, kids, place);
        Thread.Sleep(1500);                       // the delete's own notices come in this time and are answered
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.False(IsFrozen(agent), "the agent was frozen for the tail of one incident");
        var only = Assert.Single(Status(e).Stopped!);
        Assert.Equal(first.Id, only.Pid);
        Assert.Single(Rings(o));
    }

    // [6] more touches than one answer looks at: the rest wait for the next answer (used to be dropped)
    [Fact]
    public void Touches_beyond_what_one_answer_looks_at_are_answered_in_the_next_answers()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, batch: 2);
        string place = t.Sub("place");
        string bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        var aFiles = Enumerable.Range(0, 4).Select(i => Path.Combine(bulk, "zz_a" + i + ".txt")).ToList();
        var bFiles = Enumerable.Range(0, 4).Select(i => Path.Combine(bulk, "zz_b" + i + ".txt")).ToList();
        foreach (var f in aFiles.Concat(bFiles)) File.WriteAllText(f, "x");
        using var e = Started(o, place);
        RingOnce(e, o, src, kids, place);

        var a = kids.Sleeper(); var b = kids.Sleeper();
        src.Emit(Born(a)); src.Emit(Born(b));
        var now = DateTimeOffset.UtcNow;
        foreach (var f in aFiles) src.Emit(Op(a, f, now));
        foreach (var f in bFiles) src.Emit(Op(b, f, now));
        foreach (var f in aFiles.Concat(bFiles)) File.Delete(f);   // a's files first, then b's: b's are beyond the two one answer looks at

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count == 3),
            "the opponent of the touches beyond the first answer was not listed: stopped=" + string.Join(",", (Status(e).Stopped ?? new List<StoppedParty>()).Select(p => p.Pid + (p.Frozen ? "F" : "-"))) + " notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => IsFrozen(a) && IsFrozen(b)));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
    }

    // [6] touches that did not fit the queue at all are "not seen": the live registered agents are frozen as well
    [Fact]
    public void Touches_that_did_not_fit_the_queue_make_the_next_answer_freeze_the_registered_agents_too()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, batch: 2, pending: 2);
        string place = t.Sub("place");
        string bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        var files = Enumerable.Range(0, 30).Select(i => Path.Combine(bulk, "zz_f" + i.ToString("D2") + ".txt")).ToList();
        foreach (var f in files) File.WriteAllText(f, "x");
        using var e = Started(o, place);
        var agent = kids.Sleeper();
        src.Emit(Born(agent, "claude.exe"));
        RingOnce(e, o, src, kids, place);
        Assert.False(IsFrozen(agent));

        var culprit = kids.Sleeper();
        src.Emit(Born(culprit));
        var now = DateTimeOffset.UtcNow;
        File.Delete(files[0]);                    // the first answer starts and waits (no record of it yet) while the rest come in: the queue (2) overflows
        Assert.True(Wait.Until(() => e.AnswersRunning));
        foreach (var f in files.Skip(1)) File.Delete(f);
        Thread.Sleep(600);
        foreach (var f in files) src.Emit(Op(culprit, f, now));

        Assert.True(Wait.Until(() => IsFrozen(culprit)), "the culprit of the looked-at touches was not frozen");
        Assert.True(Wait.Until(() => IsFrozen(agent), 20000), "the registered agent was not frozen although touches were not seen");
        Assert.True(Wait.Until(() => !e.AnswersRunning));
    }
}
