using System.Collections;
using System.Diagnostics;
using System.Reflection;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>
/// N28 stages 1 and 2 (R28: "見張りは、その場所が仕事中の間は外さない"): a clean-up, a removal, a rebuild of the watch and the "place is gone" verdict do not let go of a watch while a ring (K1), a received deletion (K3),
/// a handling of a ring (K2) or an answer thread (K4) is in hand. The timing is made exact by the marks of EngineOptions (nothing waits on load): a test holds one thing in hand and asks the operation.
/// Test folders and children the test starts itself only. Names: T28-n are the numbers of the design (下書き_守りの決まり_20261214.md, N28).
/// </summary>
public class N28Stage1Tests
{
    // ---- the marks and the helpers ----
    private sealed class Marks
    {
        public volatile Action<string, RingEpisode>? AfterRing;
        public volatile Action<string, DecoyChange>? AfterRealDelete;
        public volatile Action<string, RingEpisode>? AfterAck;
        public volatile Action? BeforeSeal;
        public volatile Action<string>? EvalStart;
        public volatile Action<RingEpisode>? Episode;
        public volatile Func<string, bool?>? Exists;
        public volatile string? WriteProblem;
        public volatile Action<string>? BeforeMove;
        public volatile Action<string>? AfterMove;
        public volatile Action<string>? RealRound;
        public volatile Action<string>? RealTaken;
        public volatile Action<string>? OuterCatch;
        public volatile Action<string>? AfterRetake;
        public volatile Action? SettleDone;
        public volatile Action? AfterOp;
        public volatile Action? NoticesOn;
        public volatile Action<string, IReadOnlyList<string>>? AnswerAt;
        public volatile Action<string, bool, string>? DetachTried;
        private readonly List<(string Place, string Rel)> _answered = new(); private readonly List<(string Place, bool Unstarted, string Result)> _detaches = new();
        /// <summary>Every (place, relative path) the engine's answers were about (OnAnswerAt), kept in order: a test waits for "this decoy's touch in THIS place was answered" by name and place (the same name is in every place).</summary>
        public void OnAnsweredAt(string place, IReadOnlyList<string> rels) { lock (_answered) foreach (var r in rels) _answered.Add((place, r)); AnswerAt?.Invoke(place, rels); }
        public int Answered(string place, string rel) { lock (_answered) return _answered.Count(x => Same(x.Place, place) && string.Equals(x.Rel, rel, StringComparison.OrdinalIgnoreCase)); }
        /// <summary>Every TryDetach the engine made (AfterDetachTried): place, the unstarted form, the result's name.</summary>
        public void OnDetach(string place, bool unstarted, string result) { lock (_detaches) _detaches.Add((place, unstarted, result)); DetachTried?.Invoke(place, unstarted, result); }
        public (string Place, bool Unstarted, string Result)[] Detaches() { lock (_detaches) return _detaches.ToArray(); }
    }

    private sealed class Gate
    {
        public readonly ManualResetEventSlim Reached = new(false), Go = new(false);
        public volatile bool TimedOut;
        /// <summary>The engine's thread stops here until the test opens the gate. Not opened within 30 s = the test is wrong: it is recorded (Scope.Verify fails), it is never a pass.</summary>
        public void Hit() { Reached.Set(); if (!Go.Wait(30000)) TimedOut = true; }
        public void Open() => Go.Set();
    }

    /// <summary>
    /// What a test holds: its gates, the tasks it started and the engine (the Scope disposes it). Recover (run by Verify at the end of a passing test, and by Dispose; once, never throws) opens every gate, waits for every
    /// task of the test (a task that threw is a problem, however it ended: nobody else sees an exception of a task the body did not join) and then waits until the engine has nothing in hand (no handling of a ring,
    /// no answer thread, no ring open, no received deletion not handed over, no locks-again loop: what a mark that was just opened lets go on, including the callbacks of the change notices and the threads the engine
    /// starts, which are not tasks of the test); that wait runs on a thread of its own with its own limit, so a lock that never returns ends in a problem, not in a test that hangs.
    /// The four cases (the body's result x the recovery's result): body passed + recovered = Verify returns; body passed + not recovered = Verify throws the problems (the engine is NOT disposed: it would be disposed
    /// under a handling that is still running); body failed + recovered = Dispose disposes the engine and the body's own failure is the only one reported; body failed + not recovered = Dispose throws nothing (it
    /// would cover the body's failure), does not dispose the engine, and the body's failure is the only one reported.
    /// </summary>
    private sealed class Scope : IDisposable
    {
        private readonly List<Gate> _gates = new(); private readonly List<Task> _tasks = new(); private readonly WatchEngine? _engine;
        private readonly int _taskWaitMs, _quietWaitMs;
        private readonly List<string> _problems = new();   // what is reported by Verify
        private bool _unrecovered, _recovered, _verified;        // _unrecovered: something of the test is still running (a task that did not end, an engine that did not become quiet): the engine must not be disposed under it; _verified: the body passed and Verify returned
        private readonly Func<bool>? _quietOverride; private readonly Action? _disposeOverride;   // the Scope's own tests only: what the recovery asks and what disposes the engine (null = the engine's QuietForTest and Dispose)
        public Scope(WatchEngine? engine = null, int taskWaitMs = 20000, int quietWaitMs = 20000, Func<bool>? quietOverride = null, Action? disposeOverride = null)
        { _engine = engine; _taskWaitMs = taskWaitMs; _quietWaitMs = quietWaitMs; _quietOverride = quietOverride; _disposeOverride = disposeOverride; }
        public Gate NewGate() { var g = new Gate(); lock (_gates) _gates.Add(g); return g; }
        public Task Run(Action a) { var t = Task.Run(a); lock (_gates) _tasks.Add(t); return t; }
        public Task<T> Run<T>(Func<T> f) { var t = Task.Run(f); lock (_gates) _tasks.Add(t); return t; }
        public bool EngineDisposedByScope { get; private set; }

        private void Recover()
        {
            if (_recovered) return;
            _recovered = true;
            Gate[] gs; Task[] ts;
            lock (_gates) { gs = _gates.ToArray(); ts = _tasks.ToArray(); }
            foreach (var g in gs) g.Open();
            foreach (var t in ts)
            {
                try { if (!t.Wait(_taskWaitMs)) { _problems.Add("a task of the test did not end within " + _taskWaitMs + " ms"); _unrecovered = true; } }
                catch (AggregateException ae) { _problems.Add("a task of the test threw (nobody joined it): " + ae.GetBaseException().GetType().Name + ": " + ae.GetBaseException().Message); }
            }
            if (_engine is { } e)
            {
                Func<bool> ask = _quietOverride ?? (() => e.QuietForTest(rearm: true));
                var quiet = Task.Run(() => Wait.Until(ask, _quietWaitMs));
                bool ended = false, threw = false;
                // The check itself can throw (the task ends faulted): that is a problem to report, never an exception that leaves the recovery (it would cover the body's own failure).
                try { ended = quiet.Wait(_quietWaitMs + 5000); }
                catch (AggregateException ae) { threw = true; _unrecovered = true; _problems.Add("the engine's check (QuietForTest) threw: " + ae.GetBaseException().GetType().Name + ": " + ae.GetBaseException().Message); }
                if (threw) { }
                else if (!ended) { _unrecovered = true; _problems.Add("the engine's check (QuietForTest) did not return within " + (_quietWaitMs + 5000) + " ms (a lock that is never let go?)"); }
                else if (!quiet.Result) { _unrecovered = true; _problems.Add("the engine still had something in hand " + _quietWaitMs + " ms after every mark was opened (a handling, an answer, a ring, a received deletion, a record of unanswered touches or a locks-again loop): notes=" + string.Join(" | ", e.Notes)); }
            }
        }

        /// <summary>The end of a passing test: recovers, and fails when a mark was held until its time ran out, a task threw, or something could not be recovered.</summary>
        public void Verify()
        {
            Recover();
            var all = new List<string>(_problems);
            lock (_gates) foreach (var g in _gates) if (g.TimedOut) all.Add("a mark held an engine thread until its time ran out (nobody opened it)");
            if (all.Count > 0) throw new InvalidOperationException("Scope: " + string.Join("; ", all));
            _verified = true;
        }

        /// <summary>
        /// Disposes the engine once recovered. An exception of the disposal is collected, not thrown from here when the body failed (it would replace the body's own failure: the body's failure is the only one reported);
        /// when the body passed (Verify returned) it is thrown, because nobody else would see it.
        /// </summary>
        public void Dispose()
        {
            Recover();
            if (!_unrecovered && _engine is not null)
            {
                try { (_disposeOverride ?? _engine.Dispose)(); EngineDisposedByScope = true; }
                catch (Exception ex)
                {
                    _problems.Add("disposing the engine threw: " + ex.GetType().Name + ": " + ex.Message);
                    if (_verified) throw new InvalidOperationException("Scope: disposing the engine threw: " + ex.GetType().Name + ": " + ex.Message, ex);
                }
            }
        }
    }

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private static EngineOptions Opt(TempDir t, Marks m, FakeSource? src = null) => new(t.Sub("cfg"), TimeSpan.FromSeconds(1),
        WriteProbe: p => m.WriteProblem,
        Source: src, Exclusions: src is null ? null : Policy(), JobKillOnClose: src is not null, AttributionWait: src is null ? null : TimeSpan.FromSeconds(3),
        OnEpisode: ep => m.Episode?.Invoke(ep),
        AfterRingMade: (pl, ep) => m.AfterRing?.Invoke(pl, ep),
        AfterRealDeleteReceived: (pl, c) => m.AfterRealDelete?.Invoke(pl, c),
        AfterAcknowledge: (pl, ep) => m.AfterAck?.Invoke(pl, ep),
        BeforeFirstSeal: () => m.BeforeSeal?.Invoke(),
        OnEvaluateStart: pl => m.EvalStart?.Invoke(pl),
        PlaceExists: pl => m.Exists?.Invoke(pl),
        BeforePeriodicMove: pl => m.BeforeMove?.Invoke(pl),
        AfterPeriodicMove: pl => m.AfterMove?.Invoke(pl),
        OnAnswerAt: (pl, rels) => m.OnAnsweredAt(pl, rels),
        AfterNoticesOn: () => m.NoticesOn?.Invoke(),
        OnRealRound: pl => m.RealRound?.Invoke(pl),
        AfterRetakeReleased: pl => m.AfterRetake?.Invoke(pl),
        AfterSettle: () => m.SettleDone?.Invoke(),
        AfterOperation: () => m.AfterOp?.Invoke(),
        AfterDetachTried: (pl, unstarted, result) => m.OnDetach(pl, unstarted, result),
        AfterRealBatchTaken: pl => m.RealTaken?.Invoke(pl),
        AtRealOuterCatch: pl => m.OuterCatch?.Invoke(pl));

    private static WatchEngine Started(EngineOptions o, params string[] places)
    {
        var e = new WatchEngine(o);
        e.Load();
        foreach (var p in places) Assert.Equal(AddPlaceResult.Added, e.AddPlace(p));
        e.RunStartupInspection();
        return e;
    }

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);
    private static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static PlaceState StateOf(WatchEngine e, string place) => Status(e).Places.Single(p => Same(p.Path, place)).State;

    private static PlaceRuntime PlaceOf(WatchEngine e, string place)
    {
        var places = (IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        foreach (PlaceRuntime p in places) if (Same(p.Path, place)) return p;
        throw new InvalidOperationException("no such place");
    }

    private static DecoyWatch WatchOf(WatchEngine e, string place) => PlaceOf(e, place).Watch ?? throw new InvalidOperationException("the place has no watch");

    private static string HeadRel(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return l.Ledger!.Entries.Where(x => x.Kind == DecoyKind.HeadFile).ElementAt(n).Rel;
    }

    private static RingRecord[] Rings(EngineOptions o)
    {
        // Only the lines the writer ended with a newline (a half-written last line is not a record yet; it can end with an inner '}').
        return RestartInP6Tests.RingLines(o).Select(l => System.Text.Json.JsonSerializer.Deserialize<RingRecord>(l)!).ToArray();
    }

    /// <summary>A ring made by hand in the watch (the same as a touch of the decoy would make). Returns when the engine's handling of it has returned (so call it on a task when a mark holds it).</summary>
    private static void Ring(DecoyWatch w, string rel)
    {
        long ts = Stopwatch.GetTimestamp();
        w.Note(RingSource.Change, rel, ts, null, new DecoyChange(rel, null, ChangeKind.Changed, ts), null);
    }

    private static void Join(Task t) => Assert.True(t.Wait(20000), "a task of the test did not end");

    /// <summary>K1 (a ring open) and K3 (a received deletion not yet handed over) of every watch of the engine.</summary>
    private static bool NoK1K3(WatchEngine e)
    {
        var places = (IEnumerable)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        var f = typeof(DecoyWatch).GetField("_realInFlight", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (PlaceRuntime p in places)
            if (p.Watch is { } w && (w.HasOpenEpisode || (int)f.GetValue(w)! > 0)) return false;
        return true;
    }

    /// <summary>The engine has nothing in hand, asked as ONE read (QuietForTest: the answers, K2, K4, K1 and K3 under the engine's lock): a second ring or a handling that comes between two reads cannot be missed.</summary>
    private static void QuietOrFail(WatchEngine e, string what)
    {
        Assert.True(Wait.Until(() => e.QuietForTest()), what + ": the engine still has something in hand (an answer, a handling, a ring open (K1) or a received deletion not handed over (K3)): notes=" + string.Join(" | ", e.Notes));
    }

    /// <summary>The place's answer queue and its counts, read in ONE _state section (what the engine's own code reads together).</summary>
    private static (int Pending, int Dropped, bool Running, int Recording) QueueOf(WatchEngine e, PlaceRuntime p)
    {
        object state = typeof(WatchEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        lock (state) return (p.RealPending.Count, p.RealDropped, p.RealRunning, e.RecordingForTest);
    }

    /// <summary>A real ring (a child process deletes the first decoy): the place is P6 afterwards, the ring is recorded and answered, the notices of the delete itself have come. Returns the decoy's full path (the file is gone).</summary>
    private static string RingByChild(WatchEngine e, EngineOptions o, Marks m, ChildSet kids, string place)
    {
        string rel = HeadRel(o, place, 0); string full = Path.Combine(place, rel);
        int answered0 = m.Answered(place, rel);
        kids.Delete(full);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && Rings(o).Length == 1 && !e.AnswersRunning), "the ring did not make the place P6: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !File.Exists(full), 15000), "the delete did not finish");
        // the delete's own notices come in (the tail): it is answered as a touch of THIS decoy that already rang, whether it came during the ring or after it (matched by the decoy's name, not by a count of answers)
        Assert.True(Wait.Until(() => m.Answered(place, rel) > answered0, 20000), "the tail of the delete was never answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the first ring");
        Assert.Single(Rings(o));
        // N4 fix 1: this engine has no source of the history (ETW is not running): the ring is a detection whose owner is not known, so the clean-up waits for the person's acknowledgement (design D2).
        // These tests are about the R28 checks of the clean-up (a ring open, a deletion received, an answer in hand), so the acknowledgement is given here, as the person would before the clean-up; later rings of the same class and list keep it valid.
        foreach (var d in e.DetectionsAwaitingAck()) Assert.Equal(AcknowledgeKind.Acked, e.Acknowledge(d.Id, d.Mark));
        return full;
    }

    // ---- T28-1 ----
    [Fact]
    public void T28_1_K1_alone_a_cleanup_keeps_the_watch_and_the_place_stays_P6_and_busy()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        string d0 = RingByChild(e, o, m, kids, place);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        var gate = sc.NewGate(); string d1 = HeadRel(o, place, 1);
        m.AfterRing = (pl, ep) => { if (ep.Rel == d1) gate.Hit(); };
        var ring = sc.Run(() => Ring(w0, d1));
        Assert.True(gate.Reached.Wait(10000), "the ring was not made");
        Assert.Equal(0, p.Work); Assert.False(p.RealRunning); Assert.False(e.AnswersRunning);   // K1 alone: nothing of the engine's is in hand

        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.True(rep.Busy, "a clean-up over a ring that was made but not yet handled said not busy");
        Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.False(File.Exists(d0), "the decoy was put back under a ring in hand");
        Assert.Same(w0, p.Watch);

        gate.Open(); Join(ring);
        Assert.True(Wait.Until(() => Rings(o).Length == 2 && !e.AnswersRunning), "the ring held at the mark was not answered");
        var rep2 = e.Resolve(ResolveAction.Unfreeze);
        Assert.False(rep2.Busy); Assert.Equal(1, rep2.PlacesReplaced);
        Assert.True(File.Exists(d0), "the next clean-up did not put the decoy back");
        Assert.Contains(e.Changes, c => c.From == PlaceState.P6RangCleaning && c.To == PlaceState.P1Inspecting && c.Event == PlaceEvent.DecoysReplaced);
        sc.Verify();
    }

    // ---- T28-2 ----
    [Fact]
    public void T28_2_K3_alone_a_cleanup_keeps_the_watch_and_the_received_deletion_is_answered_when_let_go()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        var e = Started(o, place);
        using var sc = new Scope(e);
        File.WriteAllText(real, "data");
        string d0 = RingByChild(e, o, m, kids, place);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        var gate = sc.NewGate();
        m.AfterRealDelete = (pl, c) => { if (c.Rel == "zz_real_report.txt") gate.Hit(); };
        File.Delete(real);
        Assert.True(gate.Reached.Wait(10000), "the deletion of the ordinary file was not received");
        Assert.Equal(0, p.Work); Assert.False(p.RealRunning);   // K3 alone: the engine's entry has not been called

        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.True(rep.Busy); Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.False(File.Exists(d0)); Assert.Same(w0, p.Watch);

        gate.Open();
        Assert.True(Wait.Until(() => e.RealResponseStats.Responses >= 1), "the deletion that was held at the mark was never answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the answer");
        sc.Verify();
    }

    // ---- T28-3 ----
    [Fact]
    public void T28_3_K2_alone_the_handling_of_a_failure_of_the_notices_keeps_a_cleanup_from_letting_go_of_the_watch()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        string d0 = RingByChild(e, o, m, kids, place);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        var gate = sc.NewGate();
        m.AfterAck = (pl, ep) => { if (ep.Source == RingSource.ChangeFailure) gate.Hit(); };
        // The failure is made after the clean-up's own checks (the mark of Resolve), so the place's own count is what is asked, not the early "a ring is being judged".
        m.BeforeSeal = () =>
        {
            _ = sc.Run(() => w0.Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)"));
            Assert.True(gate.Reached.Wait(10000), "the failure of the notices was not handled");
        };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, p.Work);   // K2 alone: acknowledged (K1 over), the clean-up of the handling not done
        Assert.True(rep.Busy); Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.False(File.Exists(d0)); Assert.Same(w0, p.Watch);

        gate.Open();
        QuietOrFail(e, "after the failure was handled");
        Assert.Equal(0, p.Work);
        sc.Verify();
    }

    // ---- T28-4 ----
    [Fact]
    public void T28_4_K2_alone_the_handling_of_a_tail_keeps_a_cleanup_from_letting_go_of_the_watch()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        string d0 = RingByChild(e, o, m, kids, place);
        string d0rel = HeadRel(o, place, 0);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        var gate = sc.NewGate();
        m.AfterAck = (pl, ep) => { if (ep.Rel == d0rel) gate.Hit(); };
        m.BeforeSeal = () =>
        {
            _ = sc.Run(() => Ring(w0, d0rel));   // the decoy that already rang: the tail of the same incident
            Assert.True(gate.Reached.Wait(10000), "the tail was not handled");
            Assert.True(Wait.Until(() => !p.RealRunning), "the answer thread of the tail did not end");   // K4 is over: what is left is the handling itself
        };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, p.Work); Assert.False(p.RealRunning);
        Assert.True(rep.Busy); Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.False(File.Exists(d0)); Assert.Same(w0, p.Watch);

        gate.Open();
        QuietOrFail(e, "after the tail");
        Assert.Equal(0, p.Work);
        sc.Verify();
    }

    // ---- T28-5 ----
    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");

    private static bool UntilEmitting(Func<bool> cond, Action emit, int ms = 20000)
    {
        var sw = Stopwatch.StartNew(); long last = -1000;
        while (sw.ElapsedMilliseconds < ms)
        {
            if (sw.ElapsedMilliseconds - last >= 50) { last = sw.ElapsedMilliseconds; emit(); }
            if (cond()) return true;
            Thread.Sleep(10);
        }
        return cond();
    }

    /// <summary>A new opponent rings the n-th decoy of the place: a child that is listed (and frozen) by the answer; returns when it is listed and the answers have ended.</summary>
    private static Process OpponentRings(WatchEngine e, EngineOptions o, Marks m, FakeSource src, ChildSet kids, string place, int n)
    {
        string rel = HeadRel(o, place, n); string full = Path.Combine(place, rel);
        int answered0 = m.Answered(place, rel);
        var child = kids.Sleeper();
        var born = new ProcessBirth(Id(child), Environment.ProcessId, "ping.exe", null, null);
        FileOpen Op() => new(child.Id, null, full, DateTimeOffset.UtcNow, FileOpKind.Delete);
        src.Emit(born); src.Emit(Op());
        kids.Delete(full);
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Any(s => s.Pid == child.Id && !s.IsSettled) == true, () => src.Emit(Op())), "the opponent was not listed: notes=" + string.Join(" | ", e.Notes));
        // the delete of THIS decoy is finished and its own tail (a touch of that decoy, after its ring) has been answered: only then is the next operation handed on
        Assert.True(Wait.Until(() => !File.Exists(full), 15000), "the delete of the opponent did not finish");
        Assert.True(Wait.Until(() => m.Answered(place, rel) > answered0, 20000), "the tail of the opponent's delete was never answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the opponent rang");
        return child;
    }

    [Fact]
    public void T28_5_an_opponent_that_comes_in_after_the_settlement_check_keeps_the_places_from_being_cleaned_and_a_part_can_succeed()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        string a = t.Sub("A"), b = t.Sub("B");
        var e = Started(o, a, b);
        using var sc = new Scope(e);
        OpponentRings(e, o, m, src, kids, a, 0); OpponentRings(e, o, m, src, kids, b, 0);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, a)); Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, b));
        Assert.Equal(2, Status(e).Stopped!.Count);
        Assert.True(NoK1K3(e), "a ring (K1) or a received deletion (K3) is still in hand before the clean-ups are asked for");

        // Part 1: after the settlement of the two opponents (and the checks), a NEW opponent rings place A: no place is cleaned (I5 is checked again where the watch is let go).
        m.BeforeSeal = () => OpponentRings(e, o, m, src, kids, a, 1);
        var rep1 = e.Resolve(ResolveAction.Unfreeze);
        m.BeforeSeal = null;
        Assert.True(rep1.Busy, "the report did not say busy");
        Assert.True(rep1.Remaining >= 1, "the new opponent is not in Remaining: " + rep1.Remaining);
        Assert.Equal(0, rep1.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, a)); Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, b));

        // Part 2: the new opponent is settled; while place A is inspected after its clean-up (before place B's turn) another new opponent rings place B: A is cleaned, B is not (a part succeeds, Busy is true).
        bool fired = false;
        m.EvalStart = pl =>
        {
            if (fired || !Same(pl, a)) return;
            fired = true;
            OpponentRings(e, o, m, src, kids, b, 1);
        };
        var rep2 = e.Resolve(ResolveAction.Unfreeze);
        m.EvalStart = null;
        Assert.True(fired, "the inspection of place A was not reached");
        Assert.Equal(1, rep2.PlacesReplaced);
        Assert.True(rep2.Busy); Assert.True(rep2.Remaining >= 1);
        Assert.NotEqual(PlaceState.P6RangCleaning, StateOf(e, a));
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, b));

        var rep3 = e.Resolve(ResolveAction.Unfreeze);
        Assert.False(rep3.Busy); Assert.Equal(1, rep3.PlacesReplaced); Assert.Equal(0, rep3.Remaining);
        sc.Verify();
    }

    // ---- T28-6a / 6b ----
    /// <summary>Starts the periodic inspection on a task and holds it at the start of the inspection of the place (the place is P1 now).</summary>
    private static Task InspectionHeldAtStart(Scope sc, WatchEngine e, Marks m, Gate evalGate)
    {
        m.EvalStart = pl => evalGate.Hit();
        var task = sc.Run(() => e.InspectPeriodic());
        Assert.True(evalGate.Reached.Wait(10000), "the inspection did not start");
        return task;
    }

    [Fact]
    public void T28_6a_K1_alone_an_inspection_does_not_build_the_watch_anew_and_does_not_call_the_place_passed()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!; p.NotifyFailed = true;
        var evalGate = sc.NewGate(); var insp = InspectionHeldAtStart(sc, e, m, evalGate);
        Assert.Equal(PlaceState.P1Inspecting, StateOf(e, place));

        var ringGate = sc.NewGate(); string d0 = HeadRel(o, place, 0);
        m.AfterRing = (pl, ep) => ringGate.Hit();
        var ring = sc.Run(() => Ring(w0, d0));
        Assert.True(ringGate.Reached.Wait(10000));
        Assert.Equal(0, p.Work);   // K1 alone

        evalGate.Open(); Join(insp);
        Assert.Same(w0, p.Watch);
        Assert.True(p.NotifyFailed, "the flag was taken off though the watch was not built");
        Assert.Equal(PlaceState.P3PartialGap, StateOf(e, place));   // not passed: the place waits for its next inspection

        ringGate.Open(); Join(ring);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning), "the ring was not answered");
        Assert.Single(Rings(o));
        sc.Verify();
    }

    [Fact]
    public void T28_6b_K2_a_touch_that_comes_while_a_ring_is_handled_is_answered_though_an_inspection_runs_meanwhile()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!; p.NotifyFailed = true;
        string d0 = HeadRel(o, place, 0), d1 = HeadRel(o, place, 1);
        var evalGate = sc.NewGate(); var insp = InspectionHeldAtStart(sc, e, m, evalGate);

        var epGate = sc.NewGate();
        m.Episode = ep => { if (ep.Rel == d0) epGate.Hit(); };
        var ring = sc.Run(() => Ring(w0, d0));
        Assert.True(epGate.Reached.Wait(10000));
        Assert.Equal(1, p.Work);   // K2 has begun (before the mark)
        Ring(w0, d1);              // a touch of another decoy while the ring is handled: it is kept as a follow-up of that ring

        evalGate.Open(); Join(insp);
        Assert.Same(w0, p.Watch);   // the inspection did not build the watch anew under the handling

        epGate.Open(); Join(ring);
        // the touch of d1 that came during the handling of d0 is handed to an answer BY NAME (an answer about some other tail or touch does not satisfy this)
        Assert.True(Wait.Until(() => m.Answered(place, d1) >= 1), "the touch of d1 that came during the handling was never answered: notes=" + string.Join(" | ", e.Notes));
        Assert.True(e.FollowResponses >= 1);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning));
        // the ring that was held at the mark (d0) is itself recorded, once (the touch that came meanwhile is answered besides, not instead)
        var rec = Assert.Single(Rings(o));
        Assert.Equal(d0, rec.Decoy, ignoreCase: true);
        sc.Verify();
    }

    // ---- T28-7a / 7b ----
    [Fact]
    public void T28_7a_K1_alone_a_place_found_gone_is_not_called_P7_and_its_watch_stays()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!;
        var evalGate = sc.NewGate(); var insp = InspectionHeldAtStart(sc, e, m, evalGate);
        var ringGate = sc.NewGate(); m.AfterRing = (pl, ep) => ringGate.Hit();
        var ring = sc.Run(() => Ring(w0, HeadRel(o, place, 0)));
        Assert.True(ringGate.Reached.Wait(10000));
        m.Exists = pl => false;   // the folder is found gone by the inspection

        evalGate.Open(); Join(insp);
        m.Exists = null;
        Assert.DoesNotContain(e.Changes, c => c.To == PlaceState.P7Unknown);
        Assert.Same(w0, p.Watch);
        Assert.Contains(e.Notes, n => n.Contains("the place is gone, but it has a ring in hand"));

        ringGate.Open(); Join(ring);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning), "the held ring did not make the place P6");
        sc.Verify();
    }

    [Fact]
    public void T28_7b_a_place_that_rang_to_P6_during_the_inspection_is_not_called_P7_by_it()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!;
        var evalGate = sc.NewGate(); var insp = InspectionHeldAtStart(sc, e, m, evalGate);
        Ring(w0, HeadRel(o, place, 0));   // the ring is handled to its end while the inspection waits: the place is P6 and has nothing in hand
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning));
        Assert.Equal(0, p.Work); Assert.False(w0.HasOpenEpisode);
        m.Exists = pl => false;

        evalGate.Open(); Join(insp);
        m.Exists = null;
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.DoesNotContain(e.Changes, c => c.To == PlaceState.P7Unknown);
        Assert.Same(w0, p.Watch);
        sc.Verify();
    }

    // ---- T28-8 ----
    [Fact]
    public void T28_8_K1_alone_removing_a_place_is_busy_and_leaves_the_decoys_and_the_list_as_they_are()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!;
        m.WriteProblem = "read-only (test)";
        e.InspectPeriodic();
        Assert.Equal(PlaceState.P4CannotPlace, StateOf(e, place));
        Assert.Same(w0, p.Watch);   // a watch that runs keeps running: the place can be removed
        string d0full = Path.Combine(place, HeadRel(o, place, 0));

        var gate = sc.NewGate(); m.AfterRing = (pl, ep) => gate.Hit();
        var ring = sc.Run(() => Ring(w0, HeadRel(o, place, 0)));
        Assert.True(gate.Reached.Wait(10000));
        Assert.Equal(0, p.Work);

        var rep = e.RemovePlace(place);
        Assert.Equal(RemovePlaceKind.Busy, rep.Kind);
        Assert.Single(Status(e).Places);
        Assert.True(File.Exists(d0full), "a decoy was taken away under a ring in hand");
        Assert.True(File.Exists(o.LedgerFileFor(place)));
        Assert.Same(w0, p.Watch);

        gate.Open(); Join(ring);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning));
        sc.Verify();
    }

    // ---- T28-9 (the part of it that this stage builds: an inspection does not move a place that is at work) ----
    [Fact]
    public void T28_9_part_a_periodic_inspection_does_not_move_a_place_that_has_a_ring_in_hand_to_P1()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place); string d0 = HeadRel(o, place, 0);
        var checkedBefore = p.LastChecked;
        var gate = sc.NewGate(); m.Episode = ep => gate.Hit();
        var ring = sc.Run(() => Ring(w0, d0));
        Assert.True(gate.Reached.Wait(10000));
        e.InspectPeriodic();
        Assert.Equal(checkedBefore, p.LastChecked);   // the place was not inspected (an inspection that ends sets LastChecked)
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place));
        gate.Open(); Join(ring);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning));
        sc.Verify();
    }

    // ---- T28-9c: K1 alone at the entrance of the periodic inspection ----
    [Fact]
    public void T28_9c_K1_alone_a_ring_made_but_not_yet_handled_keeps_the_periodic_inspection_from_moving_the_place()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place); string d0 = HeadRel(o, place, 0);
        var checkedBefore = p.LastChecked;
        var gate = sc.NewGate(); m.AfterRing = (pl, ep) => gate.Hit();   // the ring exists (K1) and the engine's entry (Rang) has not been called: K2 is not begun
        bool moveReached = false; m.BeforeMove = pl => moveReached = true;
        var ring = sc.Run(() => Ring(w0, d0));
        Assert.True(gate.Reached.Wait(10000), "the ring was not made");
        Assert.True(w0.HasOpenEpisode);
        Assert.Equal(0, p.Work); Assert.False(p.RealRunning); Assert.False(e.AnswersRunning);   // K1 alone (no K2, no K4): only the check inside the watch's lock can keep the place

        e.InspectPeriodic();
        Assert.False(moveReached, "the place was moved to P1 under an open ring (K1)");
        Assert.Equal(checkedBefore, p.LastChecked);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place));

        gate.Open(); Join(ring);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning), "the ring was not answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the ring");
        sc.Verify();
    }

    // ---- T28-9b: the check "no ring is open" and the move to P1 are one step ----
    [Fact]
    public void T28_9b_a_ring_that_is_made_between_the_check_and_the_move_does_not_find_the_place_moved_to_P1_under_an_open_ring()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); string d0 = HeadRel(o, place, 0);
        object gateOfWatch = typeof(DecoyWatch).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w0)!;
        var ringGate = sc.NewGate(); m.AfterRing = (pl, ep) => ringGate.Hit();
        bool fired = false, probeEnded = false, probeTookTheLock = true, firingSideSettled = false, ringMadeAtMove = true; Task? ring = null; Thread? ringThread = null;
        // The mark is at the step that decides: "no ring is open" has been found true, the state is not set yet (the engine's thread holds the watch's own lock here). The test observes the step where the watch's
        // lock is taken, from the other side, in two ways whose results are both used: (1) another thread tries to take that very lock (it must not get it: the check and the move are one step against it);
        // (2) a thread that makes a ring is started and waited for until it is either blocked in a lock (it could not make the ring) or has made the ring (the held mark): a thread that is merely late is neither, so
        // the wait is not allowed to time out into a pass. After the move, the flag the mark set (no call into the watch) says whether the ring was made before the move was done.
        m.BeforeMove = pl =>
        {
            if (fired) return;
            fired = true;
            var probe = sc.Run(() => { if (!Monitor.TryEnter(gateOfWatch, 0)) return false; Monitor.Exit(gateOfWatch); return true; });
            probeEnded = probe.Wait(10000); probeTookTheLock = !probeEnded || probe.Result;
            ring = sc.Run(() => { ringThread = Thread.CurrentThread; Ring(w0, d0); });
            firingSideSettled = Wait.Until(() => ringGate.Reached.IsSet || (ringThread is { } th && (th.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0), 10000);
        };
        bool lockFreeAtAfterMove = false;
        m.AfterMove = pl =>
        {
            // The move has been done and the engine's thread is still inside the one step: the watch's lock must STILL be held (a let-go between the mark and here, before the state was set, would pass the
            // observation at BeforeMove). Another thread tries to take it a few times (a thread that makes the ring and holds it for a moment is not mistaken for the lock being free), and the thread that makes
            // the ring is given time to make it: it can only if the lock was let go. Only flags of the test are touched (no call into the watch).
            var free = sc.Run(() => { for (int i = 0; i < 20; i++) { if (Monitor.TryEnter(gateOfWatch, 0)) { Monitor.Exit(gateOfWatch); return true; } Thread.Sleep(10); } return false; });
            lockFreeAtAfterMove = !free.Wait(10000) || free.Result;
            ringMadeAtMove = ringGate.Reached.Wait(300);
        };
        e.InspectPeriodic();
        Assert.True(fired, "the periodic inspection did not move the place");
        m.BeforeMove = null; m.AfterMove = null;
        Assert.True(probeEnded, "the probe of the watch's lock did not end");
        Assert.False(probeTookTheLock, "another thread could take the watch's lock between the check and the move: they are not one step");
        Assert.True(firingSideSettled, "the thread that makes the ring was neither blocked nor had made the ring: the test did not observe the step");
        Assert.False(ringMadeAtMove, "a ring was made before the move to P1 was done (K1 opened between the check and the move)");
        Assert.False(lockFreeAtAfterMove, "the watch's lock was free after the move was done: it was let go between the mark and the end of the step");

        ringGate.Open(); Join(ring!);
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning), "the ring was not answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the ring");
        sc.Verify();
    }

    // ---- T28-9e: K2 ALONE at the entrance of the periodic inspection (the ring's own episode is over: K1 is closed; the handling of it is not: K2) ----
    [Fact]
    public void T28_9e_K2_alone_the_handling_of_a_failure_of_the_notices_keeps_the_periodic_inspection_from_moving_a_P2_place_to_P1()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place));   // not P6: the place was not rung (a failure of the notices does not move it)
        var checkedBefore = p.LastChecked;
        var gate = sc.NewGate();
        m.AfterAck = (pl, ep) => { if (ep.Source == RingSource.ChangeFailure) gate.Hit(); };   // after the Acknowledge (K1 over), before the end of the handling (K2 still counted)
        bool moveReached = false; m.BeforeMove = pl => moveReached = true;
        var failure = sc.Run(() => w0.Note(RingSource.ChangeFailure, null, Stopwatch.GetTimestamp(), null, null, "buffer overflow (test)"));
        Assert.True(gate.Reached.Wait(10000), "the failure of the notices was not handled");
        Assert.Equal(1, p.Work); Assert.False(w0.HasOpenEpisode); Assert.False(p.RealRunning); Assert.True(NoK1K3(e));   // K2 alone (no K1, no K3, no K4): only the place's own count can keep the place

        e.InspectPeriodic();
        Assert.False(moveReached, "the place was moved to P1 while the handling of a ring (K2) was in hand");
        Assert.Equal(checkedBefore, p.LastChecked);
        Assert.Equal(PlaceState.P2Watching, p.State);                 // the place itself did not move
        Assert.Equal(PlaceState.P3PartialGap, StateOf(e, place));     // the screen does not call it "watching" while its notices are lost

        gate.Open(); Join(failure);
        QuietOrFail(e, "after the failure was handled");
        Assert.Equal(0, p.Work);
        e.InspectPeriodic();   // nothing in hand any more: the same inspection does move the place (the mark is wired, the check is not a standing block)
        Assert.True(moveReached, "with nothing in hand the periodic inspection did not move the place");
        sc.Verify();
    }

    // ---- T28-1x: a start that fails before the change notices are on goes through the one way a watch is let go ----
    [Fact]
    public void T28_1x_a_watch_whose_start_failed_before_its_notices_is_let_go_through_TryDetach_even_with_an_answer_thread_running_and_the_ledger_is_put_back()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place); var w0 = p.Watch!;
        var prior = p.Ledger!;
        var load = LedgerStore.Load(o.LedgerFileFor(place)); Assert.Equal(LedgerLoadStatus.Ok, load.Status);
        var other = load.Ledger!;
        Assert.NotSame(prior, other);
        // The old watch is let go by hand (its locks end), the folder goes away: the start of a new watch over it fails before any notice is on.
        w0.Dispose(); p.Watch = null;
        Directory.Delete(place, true);
        p.RealRunning = true;   // an answer thread of the place is running (K4): it is not this watch's, and must not keep the failed start from being let go
        try
        {
            var mi = typeof(WatchEngine).GetMethod("StartNewWatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var args = new object?[] { p, other, false, null };
            var r = mi.Invoke(e, args);
            Assert.Null(r);
            Assert.Contains("change notices cannot be received", (string?)args[3]);
            Assert.Null(p.Watch);
            Assert.Same(prior, p.Ledger);   // the ledger of before is put back with the watch's going
            // It went through the one way a watch is let go (TryDetach), in its `unstarted` form, and was let go (not refused for the answer thread of K4): a direct taking-off would leave no trace here.
            var d = Assert.Single(m.Detaches());
            Assert.True(Same(d.Place, place)); Assert.True(d.Unstarted); Assert.Equal("Detached", d.Result);
        }
        finally { p.RealRunning = false; }
        sc.Verify();
    }

    // ---- T28-12 (a regression: the place's own count decides, not the whole count) ----
    [Fact]
    public void T28_12_a_ring_in_hand_in_place_B_does_not_keep_place_A_from_building_its_watch_anew()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m);
        string a = t.Sub("A"), b = t.Sub("B");
        var e = Started(o, a, b);
        using var sc = new Scope(e);
        var pa = PlaceOf(e, a); var pb = PlaceOf(e, b); var wa0 = pa.Watch!; var wb0 = pb.Watch!;
        pa.NotifyFailed = true;
        var gate = sc.NewGate();
        m.AfterAck = (pl, ep) => { if (Same(pl, b)) gate.Hit(); };
        var ring = sc.Run(() => Ring(wb0, HeadRel(o, b, 0)));
        Assert.True(gate.Reached.Wait(10000));
        Assert.Equal(0, pa.Work);

        e.InspectPeriodic();
        Assert.NotSame(wa0, pa.Watch);   // A was built anew at once: B's ring is B's own business
        Assert.NotNull(pa.Watch);
        Assert.False(pa.NotifyFailed);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, b));
        Assert.Same(wb0, pb.Watch);

        gate.Open(); Join(ring);
        QuietOrFail(e, "after B's ring");
        sc.Verify();
    }

    // ======== N28 stage 2 ========

    private static object LockObject(DecoyWatch w, string rel)
    {
        var d = (IDictionary)typeof(DecoyWatch).GetField("_locks", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
        return d[rel] ?? throw new InvalidOperationException("no lock on " + rel);
    }

    private static bool LockIsBroken(object lk) => (bool)lk.GetType().GetProperty("IsBroken")!.GetValue(lk)!;

    // ---- T28-9 (the part with a lock that really broke): a periodic inspection leaves a place that is at work, and its broken lock, alone ----
    [Fact]
    public void T28_9d_a_broken_lock_that_holds_the_other_side_is_not_let_go_or_replaced_by_a_periodic_inspection()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place); string d0rel = HeadRel(o, place, 0); string full = Path.Combine(place, d0rel);
        var checkedBefore = p.LastChecked;
        var gate = sc.NewGate(); m.Episode = ep => gate.Hit();
        var child = kids.Delete(full);   // the other side's delete waits on the lock: the lock breaks and the ring is made; the handling is held at the mark
        Assert.True(gate.Reached.Wait(10000), "the ring was not made: notes=" + string.Join(" | ", e.Notes));
        object lk0 = LockObject(w0, d0rel);
        Assert.True(LockIsBroken(lk0), "the lock was not broken (the other side is not waiting on it)");   // (IsBroken: broken and not let go)

        e.InspectPeriodic();
        Assert.Equal(checkedBefore, p.LastChecked);              // the place was not inspected
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place)); // (it is P2 until the handling moves it)
        Assert.Same(w0, p.Watch);
        Assert.Same(lk0, LockObject(w0, d0rel));                 // not replaced: a replacement would have let the other side's delete through before the answer
        Assert.True(LockIsBroken(lk0));
        Assert.False(child.WaitForExit(700), "the other side's delete went through while the ring was in hand");
        Assert.True(File.Exists(full));

        gate.Open();
        Assert.True(Wait.Until(() => StateOf(e, place) == PlaceState.P6RangCleaning && !e.AnswersRunning), "the ring was not answered: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !File.Exists(full), 15000), "the delete did not finish after the answer");
        QuietOrFail(e, "after the ring");
        sc.Verify();
    }

    // ---- T28-10 (R28-h in the engine): a lock that is broken or was let go a moment ago is a gap, not retaken; once it has settled it is retaken ----
    [Fact]
    public void T28_10b_an_inspection_counts_a_decoy_that_is_there_without_a_lock_as_a_gap_and_takes_it_again_only_after_it_settled()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place); string d1 = HeadRel(o, place, 1);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place));
        Assert.True(w0.ReleaseLock(d1));   // let go by hand (its owner): no lock, and not a failed take
        Assert.Equal(0, w0.LockFailureCount);
        Assert.True(w0.SetReleasedAgeForTest(d1, -3_600_000));   // "let go this very moment", whatever the time the inspection takes to start (no sleep, no race with the threshold)

        e.InspectPeriodic();
        Assert.Same(w0, p.Watch);
        Assert.False(w0.HasLock(d1), "a lock let go a moment ago was taken again by the inspection");
        Assert.Equal(PlaceState.P3PartialGap, StateOf(e, place));   // the decoy is there without a lock: a gap (LockFailureCount is 0 and would have said "passed")
        Assert.Contains(e.Notes, n => n.Contains("1 decoy file(s) without a lock"));

        Assert.True(w0.SetReleasedAgeForTest(d1, DecoyWatch.RetakeSettleMs));   // let go at least the threshold ago (time only moves on)
        e.InspectPeriodic();
        Assert.True(w0.HasLock(d1), "a lock let go long ago was not taken again");
        Assert.Equal(PlaceState.P2Watching, StateOf(e, place));
        sc.Verify();
    }

    // ---- T28-11 (R28-d): an exception outside an answer ----
    [Fact]
    public void T28_11_an_exception_outside_an_answer_records_what_waited_empties_the_queue_gives_the_reservation_back_and_the_next_deletion_is_answered()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt"), real2 = Path.Combine(place, "zz_real_two.txt");
        var e = Started(o, place);
        using var sc = new Scope(e);
        File.WriteAllText(real, "data"); File.WriteAllText(real2, "data");
        RingByChild(e, o, m, kids, place);
        var p = PlaceOf(e, place);
        int rounds = 0;
        m.RealRound = pl => { if (Interlocked.Increment(ref rounds) == 1) throw new InvalidOperationException("outside an answer (test)"); };
        File.Delete(real);
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "TouchesUnansweredAtEnd"), 10000), "what was waiting was not recorded: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !p.RealRunning));
        Assert.Empty(p.RealPending); Assert.Equal(0, p.RealDropped);   // the queue was emptied together with the reservation (nothing is left waiting for a worker that is gone)
        Assert.False(e.AnswersRunning);                                  // the place's count is back to 0
        var rec = Assert.Single(Rings(o), r => r.Source == "TouchesUnansweredAtEnd");
        Assert.Equal("zz_real_report.txt", rec.Decoy, ignoreCase: true);
        Assert.Contains("1 touch(es) were waiting", rec.Detail);
        Assert.Contains(e.Notes, n => n.Contains("answering deletions in") && n.Contains("InvalidOperationException"));

        int before = e.RealResponseStats.Responses;
        File.Delete(real2);   // after the reservation was given back: a new worker is reserved for it and answers
        Assert.True(Wait.Until(() => e.RealResponseStats.Responses > before), "a deletion that came after the exception was never answered: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the second deletion");
        sc.Verify();
    }

    // ---- T28-11b: the outer exception with EVERYTHING in the worker's hand and in the queue; the record is made after the reservation was given back ----
    [Fact]
    public void T28_11b_an_exception_outside_an_answer_records_the_queue_the_count_and_the_batch_in_hand_and_a_new_deletion_gets_a_new_reservation_while_the_record_is_made()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m) with { RealBatchLimit = 2, RealPendingLimit = 3 }; string place = t.Sub("place");
        string[] names = Enumerable.Range(1, 11).Select(i => "zz_r" + i.ToString("00") + ".txt").ToArray();
        var e = Started(o, place);
        using var sc = new Scope(e);
        foreach (var n in names) File.WriteAllText(Path.Combine(place, n), "data");
        RingByChild(e, o, m, kids, place);
        var p = PlaceOf(e, place);
        void Del(int i) => File.Delete(Path.Combine(place, names[i]));
        // Round 1 is held before it takes its batch: files 1..6 come (the queue keeps 3, 3 are only counted).
        int rounds = 0; var roundGate = sc.NewGate();
        m.RealRound = pl => { if (Interlocked.Increment(ref rounds) == 1) roundGate.Hit(); };
        Del(0);
        Assert.True(roundGate.Reached.Wait(10000), "the answer thread did not start");
        for (int i = 1; i < 6; i++) Del(i);
        Assert.True(Wait.Until(() => QueueOf(e, p) is { Pending: 3, Dropped: 3 }), "the queue was not filled: " + QueueOf(e, p));
        // The round takes 2 (files 1, 2) and counts 3 in its hand (dropped); 1 stays in the queue. Then, in the mark right after the take, 4 more come (files 7..10): the queue is full again (3) and 2 are only counted.
        // The mark then throws: 3 + 2 (queue, count) + 2 + 3 (batch, count in hand) = 10, each part with its own number.
        int taken = 0; string? markProblem = null;
        m.RealTaken = pl =>
        {
            if (Interlocked.Increment(ref taken) != 1) return;
            for (int i = 6; i < 10; i++) Del(i);
            if (!Wait.Until(() => QueueOf(e, p) is { Pending: 3, Dropped: 2 }, 10000)) markProblem = "the queue was not filled in the mark: " + QueueOf(e, p);
            throw new InvalidOperationException("outside an answer, with a batch in hand (test)");
        };
        // The record is held (the test holds the engine's file lock) so that the state between the reservation given back and the record made can be observed.
        object io = typeof(WatchEngine).GetField("_io", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        var ioGate = sc.NewGate();
        var holder = sc.Run(() => { lock (io) ioGate.Hit(); });
        Assert.True(ioGate.Reached.Wait(10000), "the test could not take the engine's file lock");
        roundGate.Open();
        Assert.True(Wait.Until(() => QueueOf(e, p) is { Running: false, Recording: 1 }, 10000), "the reservation was not given back with the record still to be made: " + QueueOf(e, p) + " " + markProblem);
        Assert.Null(markProblem);
        Assert.Equal((0, 0, false, 1), QueueOf(e, p));        // the queue and the count were emptied in the section that gave the reservation back
        Assert.False(e.AnswersRunning);                        // the place's count is back to 0 ...
        Assert.False(e.QuietForTest(), "the engine said it had nothing in hand while a worker was still making its record");   // ... but the record is not done: a collector must wait for it
        Assert.False(e.QuietForTest(rearm: true));
        // A deletion that comes now reserves its own worker, and its answer starts although the old record is not done (the old worker does not hold the new reservation).
        int before = e.RealResponseStats.Responses;
        Del(10);
        Assert.True(Wait.Until(() => e.RealResponseStats.Responses > before, 10000), "a deletion that came while the old record was made did not get its answer: notes=" + string.Join(" | ", e.Notes));
        Assert.True(QueueOf(e, p).Recording == 1, "the old record was done although the file lock was held");
        Assert.DoesNotContain(Rings(o), r => r.Source == "TouchesUnansweredAtEnd");

        ioGate.Open(); Join(holder);
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "TouchesUnansweredAtEnd"), 10000), "what waited was not recorded: notes=" + string.Join(" | ", e.Notes));
        var rec = Assert.Single(Rings(o), r => r.Source == "TouchesUnansweredAtEnd");
        Assert.Contains("10 touch(es) were waiting", rec.Detail);   // queue 3 + queue count 2 + batch 2 + count in hand 3: leaving out any part gives another number
        Assert.Equal(names[2], rec.Decoy, ignoreCase: true);         // the first of the queue (the batch in hand is not the queue's first)
        QuietOrFail(e, "after the record was made");
        Assert.Equal(0, QueueOf(e, p).Recording);
        sc.Verify();
    }

    // ---- T28-11e (R28-d, the count of the records belongs to the engine): a place that was taken off the list while its worker still records is still "something in hand" ----
    [Fact]
    public void T28_11e_a_place_taken_off_the_list_while_its_worker_still_records_is_still_something_in_hand_for_the_engine()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        var e = Started(o, place);
        using var sc = new Scope(e);
        File.WriteAllText(real, "data");
        RingByChild(e, o, m, kids, place);
        var p = PlaceOf(e, place);
        int rounds = 0;
        m.RealRound = pl => { if (Interlocked.Increment(ref rounds) == 1) throw new InvalidOperationException("outside an answer (test)"); };
        object io = typeof(WatchEngine).GetField("_io", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        object state = typeof(WatchEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        var places = (List<PlaceRuntime>)typeof(WatchEngine).GetField("_places", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        var ioGate = sc.NewGate();
        var holder = sc.Run(() => { lock (io) ioGate.Hit(); });   // the record cannot be made while the test holds the engine's file lock
        Assert.True(ioGate.Reached.Wait(10000), "the test could not take the engine's file lock");
        File.Delete(real);
        Assert.True(Wait.Until(() => e.RecordingForTest == 1, 10000), "the worker did not reach its record: notes=" + string.Join(" | ", e.Notes));
        lock (state) places.Remove(p);   // the place is off the list (as after a removal) while the record is still to be made
        try
        {
            Assert.False(e.QuietForTest(), "the engine said it had nothing in hand while a worker was still making its record (its place was off the list)");
            Assert.False(e.QuietForTest(rearm: true));
        }
        finally { lock (state) places.Add(p); }   // back for the engine's own end (its watch is disposed through the list)
        ioGate.Open(); Join(holder);
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "TouchesUnansweredAtEnd"), 10000), "what waited was not recorded: notes=" + string.Join(" | ", e.Notes));
        QuietOrFail(e, "after the record was made");
        Assert.Equal(0, e.RecordingForTest);
        sc.Verify();
    }

    // ---- T28-11f (R28-d, the end of the service): a record that throws at the end must not lose what the end branch took out of the queue ----
    [Fact]
    public void T28_11f_when_the_record_at_the_end_of_the_service_throws_the_outer_catch_records_what_the_end_took_out()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        string r1 = Path.Combine(place, "zz_r1.txt"), r2 = Path.Combine(place, "zz_r2.txt");
        int nowThrows = 0;   // 1 = the next _now() throws (once)
        var e = new WatchEngine(o, () => { if (Interlocked.CompareExchange(ref nowThrows, 0, 1) == 1) throw new InvalidOperationException("the clock (test)"); return DateTimeOffset.Now; });
        e.Load(); Assert.Equal(AddPlaceResult.Added, e.AddPlace(place)); e.RunStartupInspection();
        using var sc = new Scope(e);
        // What the engine says at the very start of the outer catch (before it takes the lock): the end branch's reservation must still be counted (the count was never 0 between the end branch and the outer catch).
        int outerSeen = -1; bool outerQuiet = true;
        m.OuterCatch = pl => { outerSeen = e.RecordingForTest; outerQuiet = e.QuietForTest(); };
        File.WriteAllText(r1, "data"); File.WriteAllText(r2, "data");
        RingByChild(e, o, m, kids, place);
        var p = PlaceOf(e, place);
        int rounds = 0; var roundGate = sc.NewGate();
        m.RealRound = pl => { if (Interlocked.Increment(ref rounds) == 1) roundGate.Hit(); };   // the first round is held before it looks at the queue
        File.Delete(r1);
        Assert.True(roundGate.Reached.Wait(10000), "the answer thread did not start");
        File.Delete(r2);
        Assert.True(Wait.Until(() => QueueOf(e, p).Pending == 2, 10000), "the queue was not filled: " + QueueOf(e, p));
        e.Dispose();                                                  // the service ends while the worker holds its place in the round
        Interlocked.Exchange(ref nowThrows, 1);                       // the record of the end branch throws (its clock); the outer catch's record does not
        roundGate.Open();
        Assert.True(Wait.Until(() => Rings(o).Any(r => r.Source == "TouchesUnansweredAtEnd"), 10000), "what the end took out of the queue was not recorded: notes=" + string.Join(" | ", e.Notes));
        var rec = Assert.Single(Rings(o), r => r.Source == "TouchesUnansweredAtEnd");
        Assert.Contains("2 touch(es) were waiting", rec.Detail);
        Assert.Equal("zz_r1.txt", rec.Decoy, ignoreCase: true);       // the first of what was taken out
        Assert.True(Wait.Until(() => e.RecordingForTest == 0, 10000));
        Assert.Equal(1, Volatile.Read(ref outerSeen));   // the end branch's record failed and the outer catch took over: the reservation was held all the time (0 here = a window in which the engine looked quiet while a record was still to be made)
        Assert.False(outerQuiet, "the engine said it had nothing in hand between the failed record of the end branch and the outer catch's record");
        // The same count is noted once: the clock that threw left no note, so the retry did not note it twice.
        Assert.Equal(1, e.Notes.Count(n => n.Contains("touch(es) were waiting for an answer")));
        sc.Verify();
    }

    // ---- T28-14 (R28-g) ----
    [Fact]
    public void T28_14_the_locks_again_loop_of_a_watch_that_is_no_longer_the_places_does_not_take_decoys_off_the_places_list_of_rung_decoys()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place); string d1 = HeadRel(o, place, 1), d2 = HeadRel(o, place, 2);
        var gate = sc.NewGate(); int hits = 0;
        m.AfterRetake = pl => { if (Interlocked.Increment(ref hits) == 1) gate.Hit(); };
        Ring(w0, d1);   // a ring: handled to its end, then the locks-again loop starts on its own thread and stops at the mark after its first take
        Assert.True(gate.Reached.Wait(10000), "the locks-again loop did not reach its mark: notes=" + string.Join(" | ", e.Notes));
        // The loop took its watch (w0) at its start. Now the place has another watch (the window in which a watch is off the place and not yet disposed, made visible: w0 still holds its locks), and the place's list holds a decoy of the new one.
        p.Watch = null; p.Rung[d2] = 1;
        try
        {
            gate.Open();
            Assert.True(Wait.Until(() => !p.Rearming), "the loop did not end");
            Assert.True(p.Rung.ContainsKey(d2), "the loop of the old watch took a decoy of the place's list because the OLD watch holds a lock on it");
        }
        finally { p.Watch = w0; }   // back for the engine's own end, also when the check above failed (w0 holds the locks: a watch nobody disposes keeps the test's folder locked and the test never ends)
        sc.Verify();
    }

    // ---- T28-14b (R28-g): a watch of the place that is ANOTHER watch (not none) is not the old loop's watch either ----
    [Fact]
    public void T28_14b_the_locks_again_loop_of_a_watch_that_the_place_has_replaced_by_another_watch_does_not_take_decoys_off_the_places_list_of_rung_decoys()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place"), other = t.Sub("other");
        var e = Started(o, place, other);
        using var sc = new Scope(e);
        var w0 = WatchOf(e, place); var wOther = WatchOf(e, other); var p = PlaceOf(e, place); string d1 = HeadRel(o, place, 1), d2 = HeadRel(o, place, 2);
        Assert.NotSame(w0, wOther);
        var gate = sc.NewGate(); int hits = 0;
        m.AfterRetake = pl => { if (Same(pl, place) && Interlocked.Increment(ref hits) == 1) gate.Hit(); };
        Ring(w0, d1);
        Assert.True(gate.Reached.Wait(10000), "the locks-again loop did not reach its mark: notes=" + string.Join(" | ", e.Notes));
        p.Watch = wOther; p.Rung[d2] = 1;   // the place has ANOTHER watch now (not none): the old loop's watch is not the place's
        try
        {
            gate.Open();
            Assert.True(Wait.Until(() => !p.Rearming), "the loop did not end");
            Assert.True(p.Rung.ContainsKey(d2), "the loop of the old watch took a decoy of the place's list although the place's watch is another one (a check of 'has a watch' instead of 'is this watch')");
        }
        finally { p.Watch = w0; }
        sc.Verify();
    }

    // ---- T28-15 (R28 Start): an exception after the notices were on keeps the watch ----
    [Fact]
    public void T28_15_an_exception_after_the_change_notices_were_on_keeps_the_watch_and_records_the_problem_and_the_place_is_a_gap()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        m.NoticesOn = () => throw new IOException("the locks could not be taken (test)");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place);
        Assert.NotNull(p.Watch);                                                  // the watch lives: a ring may already be in hand
        Assert.Contains("IOException", p.Watch!.StartProblem);
        Assert.Contains(e.Notes, n => n.Contains("the watch started with a problem after its change notices were on"));
        Assert.DoesNotContain(m.Detaches(), d => d.Result == "Detached");       // not let go (the unstarted form is only for a failure BEFORE the notices)
        Assert.Equal(PlaceState.P3PartialGap, StateOf(e, place));                // the decoys without a lock are gaps
        m.NoticesOn = null;
        sc.Verify();
    }

    // ---- T28-16 (K4): the answer thread has taken its batch and is answering ----
    [Fact]
    public void T28_16_while_the_answer_thread_has_taken_its_batch_and_is_answering_a_cleanup_is_busy_and_the_watch_stays()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        string real = Path.Combine(place, "zz_real_report.txt");
        var e = Started(o, place);
        using var sc = new Scope(e);
        File.WriteAllText(real, "data");
        string d0 = RingByChild(e, o, m, kids, place);
        var w0 = WatchOf(e, place); var p = PlaceOf(e, place);
        var gate = sc.NewGate();
        m.AnswerAt = (pl, rels) => { if (rels.Contains("zz_real_report.txt")) gate.Hit(); };
        // The deletion is made after the clean-up's own checks (the mark of Resolve): the place's own count is what is asked there, not the early "a ring is being judged".
        m.BeforeSeal = () =>
        {
            File.Delete(real);
            Assert.True(gate.Reached.Wait(10000), "the answer to the deletion did not start");
            Assert.Empty(p.RealPending);                       // taken out: only the reservation (K4) tells that the place is at work
            Assert.True(p.RealRunning); Assert.Equal(0, p.Work);
        };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        m.BeforeSeal = null;
        Assert.True(rep.Busy); Assert.Equal(0, rep.PlacesReplaced);
        Assert.Equal(PlaceState.P6RangCleaning, StateOf(e, place));
        Assert.False(File.Exists(d0)); Assert.Same(w0, p.Watch);

        gate.Open();
        Assert.True(Wait.Until(() => !p.RealRunning), "the answer thread did not end");
        QuietOrFail(e, "after the answer");
        var rep2 = e.Resolve(ResolveAction.Unfreeze);
        Assert.False(rep2.Busy); Assert.Equal(1, rep2.PlacesReplaced);
        sc.Verify();
    }

    // ---- R28-i: Resolved is the number settled by this call ----
    [Fact]
    public void T28_5b_Resolved_is_the_number_of_opponents_settled_by_this_call_even_when_a_new_one_comes_in_meanwhile()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        string a = t.Sub("A");
        var e = Started(o, a);
        using var sc = new Scope(e);
        OpponentRings(e, o, m, src, kids, a, 0);
        Assert.Single(Status(e).Stopped!);
        m.SettleDone = () => { m.SettleDone = null; OpponentRings(e, o, m, src, kids, a, 1); };   // after the settlement, before what remains is read
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep.Resolved);     // the one this call settled (a difference of the numbers before and after would say 0)
        Assert.Equal(1, rep.Remaining);    // the new one
        Assert.Equal(0, rep.PlacesReplaced);
        var rep2 = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep2.Resolved); Assert.Equal(0, rep2.Remaining); Assert.Equal(1, rep2.PlacesReplaced); Assert.False(rep2.Busy);
        sc.Verify();
    }

    // ---- R28-i: an opponent that was found gone is counted in ResolvedGone (a part of Resolved), so the answer does not say it was ended ----
    [Fact]
    public void T28_5c_an_opponent_that_is_gone_when_the_settlement_comes_is_counted_in_ResolvedGone_and_the_answer_does_not_say_it_was_ended()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string a = t.Sub("A");
        var e = Started(o, a);
        using var sc = new Scope(e);
        // An opponent that was never in a job (nothing to end) and whose process does not exist (a PID that no process has): settled only because it is verified gone.
        var stopped = (List<StoppedParty>)typeof(WatchEngine).GetField("_stopped", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        object state = typeof(WatchEngine).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;
        lock (state) stopped.Add(new StoppedParty("ghost.exe", 0x7FFFFFF0, DateTimeOffset.Now.AddHours(-1), "culprit", false));
        var rep = e.Resolve(ResolveAction.Terminate);
        Assert.Equal(0, rep.Remaining); Assert.False(rep.Busy);
        Assert.Equal(1, rep.Resolved);
        Assert.Equal(1, rep.ResolvedGone);   // found gone, not ended by the settlement
        var r = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Equal(AdminResult.Done, r.Result); Assert.Equal(1, r.Resolved);
        Assert.DoesNotContain("終了しました", r.Message);
        Assert.Contains("1 件のプロセスが済みました（終了を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）", r.Message);
        Assert.DoesNotContain("終了した 0 件", r.Message);   // the report cannot split the total: no count of "ended" is said
        sc.Verify();
    }

    // ---- N30 (narrow): a row's version; the settlement of an operation settles only the rows that did not change meanwhile ----
    [Fact]
    public void T30_n1_the_same_opponent_answered_again_between_the_operation_and_its_settlement_is_not_settled_and_is_counted_remaining()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        string a = t.Sub("A");
        var e = Started(o, a);
        using var sc = new Scope(e);
        OpponentRings(e, o, m, src, kids, a, 0);
        var row = Assert.Single(Status(e).Stopped!);
        // the same process is answered again (a new freeze after the person's unfreeze): the row is written anew, between the operation and Resolve's settlement
        // B69: with nothing else new the service would ask the unfreeze once more by itself; the reader of the record stopping keeps it from doing so, so what is seen here is the one pass
        m.AfterOp = () => { m.AfterOp = null; e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { row with { Frozen = true, Note = null, Resolution = null } })); src.EndedWhyValue = "stopped (test)"; };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(0, rep.Resolved);
        Assert.Equal(1, rep.Remaining);
        Assert.Equal(0, rep.PlacesReplaced);
        var now = Assert.Single(Status(e).Stopped!);
        Assert.False(now.IsSettled);
        Assert.True(now.Frozen);   // the value of the new answer is kept
        Assert.Contains("片付けの操作の間に新しい検知が加わった", now.Note);
        sc.Verify();
    }

    [Fact]
    public void T30_n2_another_opponent_answered_between_the_operation_and_its_settlement_does_not_keep_the_first_from_being_settled()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        string a = t.Sub("A");
        var e = Started(o, a);
        using var sc = new Scope(e);
        var first = OpponentRings(e, o, m, src, kids, a, 0);
        m.AfterOp = () => { m.AfterOp = null; OpponentRings(e, o, m, src, kids, a, 1); };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep.Resolved);     // the first one is settled as before
        Assert.Equal(1, rep.Remaining);    // the new one
        var rows = Status(e).Stopped!;
        Assert.True(rows.Single(s => s.Pid == first.Id).IsSettled);
        var other = rows.Single(s => s.Pid != first.Id);
        Assert.False(other.IsSettled);
        Assert.DoesNotContain("片付けの操作の間に新しい検知が加わった", other.Note ?? "");
        sc.Verify();
    }

    [Fact]
    public void T30_n3_a_row_that_came_in_again_gets_the_note_also_when_the_operation_was_not_Done_for_it()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        var e = Started(o, t.Sub("A"));
        using var sc = new Scope(e);
        var child = kids.Sleeper();
        // a listed opponent that was never put in a job: the operation's result for it is "not in a job" (not Done), and it is alive (the OS check says Same)
        var row = new StoppedParty("ping.exe", child.Id, DateTimeOffset.FromFileTime(Id(child).StartFileTime), "culprit", true);
        e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { row }));
        m.AfterOp = () => { m.AfterOp = null; e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { row })); };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(0, rep.Resolved);
        Assert.Equal(1, rep.Remaining);
        var now = Assert.Single(Status(e).Stopped!);
        Assert.False(now.IsSettled);
        Assert.Contains("片付けの操作の間に新しい検知が加わった", now.Note);
        sc.Verify();
    }

    [Fact]
    public void T30_n4_a_row_that_came_in_again_and_is_found_gone_by_the_OS_check_is_settled_as_gone_and_counted_in_ResolvedGone()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        var e = Started(o, t.Sub("A"));
        using var sc = new Scope(e);
        var child = kids.Sleeper();
        var row = new StoppedParty("ping.exe", child.Id, DateTimeOffset.FromFileTime(Id(child).StartFileTime), "culprit", true);
        e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { row }));
        m.AfterOp = () => { m.AfterOp = null; e.Absorb(new StopOutcome(AttributionKind.Unique, "r", new[] { row })); child.Kill(); child.WaitForExit(10000); };
        var rep = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, rep.Resolved);
        Assert.Equal(1, rep.ResolvedGone);
        Assert.Equal(0, rep.Remaining);
        sc.Verify();
    }

    // ---- N29 (narrow): a watch is not registered after the service was disposed ----
    [Fact]
    public void T29_n1_a_watch_started_after_Dispose_is_not_registered_and_its_locks_are_not_left()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        var p = PlaceOf(e, place);
        string decoy = Path.Combine(place, HeadRel(o, place, 0));
        var ledger = LedgerStore.Load(o.LedgerFileFor(place)).Ledger!;
        e.Dispose();
        var args = new object?[] { p, ledger, false, null };
        DecoyWatch? w = null; DecoyWatch? left = null;
        try
        {
            w = (DecoyWatch?)typeof(WatchEngine).GetMethod("StartNewWatch", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(e, args);
            left = p.Watch;
            Assert.Null(w);
            Assert.NotNull((string?)args[3]);            // the same way as a failed start: a reason is given
            Assert.Null(left);                           // not registered
            using var fs = new FileStream(decoy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);   // no lock of a watch that was started
        }
        finally { left?.Dispose(); w?.Dispose(); }
    }

    // ---- R28-i: the answer to the person, for every combination of Busy x remaining x places replaced ----
    [Theory]
    [InlineData(false, 0, 0)] [InlineData(false, 0, 2)] [InlineData(false, 1, 0)] [InlineData(false, 1, 2)]
    [InlineData(true, 0, 0)] [InlineData(true, 0, 2)] [InlineData(true, 1, 0)] [InlineData(true, 1, 2)]
    public void R28_i_the_answer_to_a_settlement_does_not_say_nothing_was_cleaned_when_places_were(bool busy, int remaining, int replaced)
    {
        var rep = new ResolveReport(ResolveAction.Unfreeze, 3, remaining, replaced, busy);
        var r = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.Equal(3, r.Resolved); Assert.Equal(remaining, r.Remaining);
        bool complete = !busy && remaining == 0;
        Assert.Equal(complete ? AdminResult.Done : AdminResult.Incomplete, r.Result);
        // PlacesReplaced is the number of places that LEFT P6: no sentence says that the decoys were put back (that is each place's own state), and Busy is not said to be "a detection is being judged" only.
        if (replaced > 0)
        {
            Assert.DoesNotContain("置き直しました", r.Message); Assert.DoesNotContain("置き直して", r.Message);
            Assert.Contains("守る場所 " + replaced + " か所を点検し直しました", r.Message);
        }
        if (replaced > 0 && !complete)
        {
            Assert.DoesNotContain("片付けは進めていません", r.Message);   // some places were cleaned: it is not "nothing was done"
            Assert.Contains("もう一度", r.Message);
        }
        Assert.DoesNotContain("残りの片付け", r.Message);   // the report does not say that a rest of the clean-up exists (an opponent can come in after the last place was handled)
        Assert.DoesNotContain("まだ片付けられない場所", r.Message);   // nor that a place waits (a Busy report can be made by the early return before any place was looked at)
        if (busy)
        {
            Assert.Contains("判断中", r.Message); Assert.Contains("済んでいない", r.Message);   // a detection not finished OR being judged: the reason is not narrowed to one of them
            Assert.DoesNotContain("判定している途中", r.Message);
        }
        if (replaced == 0 && !complete && !busy) Assert.Contains("片付けは進めていません", r.Message);
        if (replaced == 0 && busy) Assert.DoesNotContain("点検しました", r.Message);
    }

    // ---- R28-i (what is said is what the report says): the unsettled count is in every Incomplete answer; "ended / unfrozen" is not said of opponents that were found gone ----
    [Theory]
    [InlineData(false, 0, 0)] [InlineData(false, 0, 2)] [InlineData(false, 1, 0)] [InlineData(false, 1, 2)]
    [InlineData(true, 0, 0)] [InlineData(true, 0, 2)] [InlineData(true, 1, 0)] [InlineData(true, 1, 2)]
    public void R28_i_the_answer_says_the_count_of_the_opponents_not_settled_and_assumes_no_other_place(bool busy, int remaining, int replaced)
    {
        var rep = new ResolveReport(ResolveAction.Terminate, 3, remaining, replaced, busy);
        var r = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        if (remaining > 0) Assert.Contains(remaining + " 件のプロセスを終了したと確かめられませんでした", r.Message);   // also with Busy, also when no place was cleaned
        else Assert.DoesNotContain("確かめられませんでした", r.Message);
        Assert.DoesNotContain("ほかの場所", r.Message);   // the report carries counts, not "another place"
        if (busy) { Assert.Contains("済んでいないプロセスがあるか", r.Message); Assert.Contains("判断中の検知があります", r.Message); }   // the reason is both: the report cannot tell which
        else Assert.DoesNotContain("判断中", r.Message);
    }

    [Theory]
    [InlineData(3, 0)] [InlineData(3, 1)] [InlineData(3, 3)] [InlineData(0, 0)]
    public void R28_i_an_opponent_found_gone_is_not_said_to_have_been_ended_or_unfrozen(int resolved, int gone)
    {
        foreach (var act in new[] { ResolveAction.Terminate, ResolveAction.Unfreeze })
        {
            string what = act == ResolveAction.Terminate ? "終了" : "フリーズの解除";
            string past = act == ResolveAction.Terminate ? "を終了しました" : "のフリーズを解除しました";
            var r = AdminCommands.SettleResponse(new ResolveReport(act, resolved, 0, 1, false, gone), act);
            Assert.Equal(AdminResult.Done, r.Result); Assert.Equal(resolved, r.Resolved); Assert.Equal(0, r.Remaining);   // the numbers keep their meaning: Resolved is everything settled by the call
            if (resolved == 0) Assert.DoesNotContain("0 件", r.Message);   // 1.5.1
            else if (gone == 0) { Assert.Contains(resolved + " 件のプロセス" + past, r.Message); Assert.DoesNotContain("いなくなって", r.Message); }
            else
            {
                Assert.DoesNotContain("件のプロセス" + past, r.Message);
                Assert.Contains(resolved + " 件のプロセスが済みました（" + what + "を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）", r.Message);
                Assert.DoesNotContain((act == ResolveAction.Terminate ? "終了した " : "フリーズを解除した ") + (resolved - gone) + " 件", r.Message);   // no split of the total: the report cannot say how many of them were ended / unfrozen
                Assert.DoesNotContain(" 件、すでに", r.Message);
            }
        }
    }

    // ---- the mark of TryDetach: once per call, with the result's name or "Threw"; an exception of the mark does not change the result ----
    [Fact]
    public void T28_6x_the_detach_mark_is_called_once_per_call_also_when_the_detach_throws_and_a_mark_that_throws_does_not_change_the_result()
    {
        using var t = new TempDir();
        var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        using var sc = new Scope(e);
        var p = PlaceOf(e, place);
        var tryDetach = typeof(WatchEngine).GetMethod("TryDetach", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Func<bool> boom = () => throw new InvalidOperationException("precondition (test)");
        var ex = Assert.Throws<TargetInvocationException>(() => { tryDetach.Invoke(e, new object?[] { p, boom, false, null }); });
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        var d = Assert.Single(m.Detaches());
        Assert.True(Same(d.Place, place)); Assert.Equal("Threw", d.Result);

        // A mark that throws: the watch is let go and the person's removal is answered as it would be.
        m.DetachTried = (pl, u, r) => throw new InvalidOperationException("the mark (test)");
        var rep = e.RemovePlace(place);
        Assert.Equal(RemovePlaceKind.Removed, rep.Kind);
        Assert.Equal(2, m.Detaches().Length); Assert.Equal("Detached", m.Detaches()[1].Result);
        Assert.Contains(e.Notes, n => n.Contains("AfterDetachTried"));
        sc.Verify();
    }

    // ---- the Scope itself (the four cases of its recovery) ----
    private static bool EngineDisposed(WatchEngine e) => (bool)typeof(WatchEngine).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(e)!;

    [Fact]
    public void Scope_a_task_that_threw_and_nobody_joined_fails_Verify_and_the_engine_is_still_disposed_by_Dispose_once_recovered()
    {
        using var t = new TempDir(); var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        var e = Started(o, place);
        var sc = new Scope(e);
        sc.Run(() => throw new InvalidOperationException("thrown by a task nobody joins"));
        var ex = Assert.Throws<InvalidOperationException>(() => sc.Verify());   // body passed + the task threw: reported
        Assert.Contains("thrown by a task nobody joins", ex.Message);
        sc.Dispose();
        Assert.True(sc.EngineDisposedByScope); Assert.True(EngineDisposed(e));   // recovered (the task ended): the engine is disposed, after the recovery
    }

    [Fact]
    public void Scope_a_check_or_a_disposal_that_throws_is_collected_and_never_covers_the_bodys_own_failure()
    {
        using var t1 = new TempDir(); using var t2 = new TempDir(); using var t3 = new TempDir(); var m = new Marks();
        var e1 = Started(Opt(t1, m), t1.Sub("p1"));
        var e2 = Started(Opt(t2, m), t2.Sub("p2"));
        var e3 = Started(Opt(t3, m), t3.Sub("p3"));
        try
        {
            // (1) body passed + the engine's check throws: Verify reports it; Dispose does not throw and does not dispose the engine under it
            var sc1 = new Scope(e1, taskWaitMs: 300, quietWaitMs: 300, quietOverride: () => throw new InvalidOperationException("the check threw (test)"));
            var ex1 = Assert.Throws<InvalidOperationException>(() => sc1.Verify());
            Assert.Contains("QuietForTest) threw", ex1.Message); Assert.Contains("the check threw (test)", ex1.Message);
            sc1.Dispose(); Assert.False(sc1.EngineDisposedByScope);
            // (2) body failed + the disposal throws: the exception that comes out is the body's own
            Action body2 = () =>
            {
                using var sc2 = new Scope(e2, disposeOverride: () => throw new InvalidOperationException("the disposal threw (test)"));
                throw new InvalidOperationException("the body failed first");
            };
            Assert.Equal("the body failed first", Assert.Throws<InvalidOperationException>(body2).Message);
            // (3) body passed (Verify returned) + the disposal throws: nobody else would see it, so Dispose reports it
            var sc3 = new Scope(e3, disposeOverride: () => throw new InvalidOperationException("the disposal threw (test)"));
            sc3.Verify();
            var ex3 = Assert.Throws<InvalidOperationException>(() => sc3.Dispose());
            Assert.Contains("disposing the engine threw", ex3.Message); Assert.Contains("the disposal threw (test)", ex3.Message);
        }
        finally { e1.Dispose(); e2.Dispose(); e3.Dispose(); }   // the test's own end (the overrides left the engines; a failed assertion must not leave their threads alive: the test host would not end)
    }

    [Fact]
    public void Scope_a_recovery_that_failed_is_reported_by_Verify_and_never_hides_the_bodys_own_failure_and_the_engine_is_left_undisposed()
    {
        using var t = new TempDir(); var m = new Marks(); var o = Opt(t, m); string place = t.Sub("place");
        // body passed + recovery failed: Verify reports it, Dispose does not throw, the engine is not disposed under the handling that is still running
        var e1 = Started(o, place);
        var stuck1 = new ManualResetEventSlim(false);
        var sc1 = new Scope(e1, taskWaitMs: 300, quietWaitMs: 300);
        sc1.Run(() => stuck1.Wait(30000));
        var ex = Assert.Throws<InvalidOperationException>(() => sc1.Verify());
        Assert.Contains("did not end within 300 ms", ex.Message);
        sc1.Dispose();   // does not throw
        Assert.False(sc1.EngineDisposedByScope); Assert.False(EngineDisposed(e1));
        stuck1.Set();
        // body failed + recovery failed: the exception of the body is the one that comes out
        var stuck2 = new ManualResetEventSlim(false);
        using var t2 = new TempDir();   // its own config folder: an engine that shares e1's config folder loads e1's place and waits for the locks e1 holds
        var e2 = Started(Opt(t2, m), t2.Sub("place2"));
        Action body = () =>
        {
            using var sc2 = new Scope(e2, taskWaitMs: 300, quietWaitMs: 300);
            sc2.Run(() => stuck2.Wait(30000));
            throw new InvalidOperationException("the body failed first");
        };
        var failure = Assert.Throws<InvalidOperationException>(body);
        Assert.Equal("the body failed first", failure.Message);
        Assert.False(EngineDisposed(e2));
        stuck2.Set();
        e1.Dispose(); e2.Dispose();   // the test's own end (the scopes left them)
    }

    // B70: a ring of another place that comes in during the clean-up and is still being judged when the answer is made: the answer says so (it said only that all went well).
    [Fact]
    public void B70_a_ring_of_another_place_still_being_judged_at_the_end_is_said()
    {
        using var t = new TempDir(); using var kids = new ChildSet();
        var m = new Marks(); var src = new FakeSource(); var o = Opt(t, m, src);
        string a = t.Sub("A"), b = t.Sub("B");
        var e = Started(o, a, b);
        using var sc = new Scope(e);
        OpponentRings(e, o, m, src, kids, a, 0);
        Assert.Equal(PlaceState.P2Watching, StateOf(e, b));
        var gate = sc.NewGate(); bool fired = false;
        m.EvalStart = pl =>
        {
            if (fired || !Same(pl, a)) return;
            fired = true;
            m.Episode = ep => gate.Hit();
            kids.Delete(Path.Combine(b, HeadRel(o, b, 0)));
            Assert.True(gate.Reached.Wait(10000), "ring in B not reached");
        };
        var rep = e.Resolve(ResolveAction.Terminate);
        m.EvalStart = null;
        Assert.True(fired);
        Assert.Equal((1, 0, 1, false, true), (rep.Resolved, rep.Remaining, rep.PlacesReplaced, rep.Busy, rep.RangDuring));
        var said = AdminCommands.SettleResponse(rep, ResolveAction.Terminate);
        Assert.Equal(CcCanary.Core.Ipc.AdminResult.Incomplete, said.Result);
        Assert.StartsWith("1 件のプロセスを終了しました。守る場所 1 か所", said.Message);
        Assert.EndsWith("その間に新しい検知があり、いま判断しています。状況を確かめてから、もう一度", said.Message);
        m.Episode = null; gate.Open();
        Assert.True(Wait.Until(() => StateOf(e, b) == PlaceState.P6RangCleaning && e.QuietForTest(), 20000), string.Join(" | ", e.Notes));

        // without a ring in hand the same report is done, in the words it had before
        var quiet = AdminCommands.SettleResponse(rep with { RangDuring = false }, ResolveAction.Terminate);
        Assert.Equal(CcCanary.Core.Ipc.AdminResult.Done, quiet.Result);
        Assert.DoesNotContain("新しい検知", quiet.Message);
    }
}
