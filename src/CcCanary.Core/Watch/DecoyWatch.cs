using System.Diagnostics;
using CcCanary.Core.Decoys;

namespace CcCanary.Core.Watch;

public enum RingSource { Lock, Change, ChangeFailure }

/// <summary>
/// N4 fix 2: one count shared by the watches of an owner. Advanced (under the advancing watch's own _gate) each time a ring is made (K1) or an ordinary file's deletion is received (K3); it only goes up.
/// What it answers: "did a ring or a deletion come into ANY of the watches between my first read and now" (see DecoyWatch.Generation, TrySeal).
/// </summary>
public sealed class GenerationCounter
{
    private long _n;
    public long Value => Interlocked.Read(ref _n);
    internal void Advance() => Interlocked.Increment(ref _n);
}

/// <summary>
/// One "ring" (鳴った): the first thing that happened (the lock breaking or a change notice, whichever came first) and how many more
/// events followed since. FollowCount keeps growing until the owner calls DecoyWatch.Acknowledge.
/// </summary>
public sealed class RingEpisode
{
    private int _follow;
    public long FirstTimestamp { get; }
    public RingSource Source { get; }
    /// <summary>The decoy (relative path). Null for a failure of the change notices.</summary>
    public string? Rel { get; }
    public LockBreak? Lock { get; }
    public DecoyChange? Change { get; }
    public string? FailureMessage { get; }
    public int FollowCount => Volatile.Read(ref _follow);
    /// <summary>1.4.1: DecoyWatch.NotOpenOnly as it was just before the first touch of this ring was counted.</summary>
    public long NotOpenOnlyBefore { get; internal init; }

    internal RingEpisode(long ts, RingSource source, string? rel, LockBreak? lk, DecoyChange? ch, string? failure)
    { FirstTimestamp = ts; Source = source; Rel = rel; Lock = lk; Change = ch; FailureMessage = failure; }

    internal void AddFollow() => Interlocked.Increment(ref _follow);
}

/// <summary>The touches of decoys that came while a ring was being handled (not the first one): relative path and the tick of each. Dropped = how many came beyond DecoyWatch.MaxFollowUps (counted, not kept: who did those is not known).</summary>
public readonly record struct FollowUps(IReadOnlyList<(string Rel, long Ts)> Items, int Dropped, string? Failure = null, long FailureTs = 0)
{
    public static readonly FollowUps None = new(Array.Empty<(string, long)>(), 0);
}

/// <summary>"Usable decoys n / Total" (the screen shows 使える囮 n／256).</summary>
public sealed record UsableDecoys(int Usable, int Total);

/// <summary>
/// The watch over one guarded folder's decoys: a lock on every decoy file plus change notices. Whichever comes first starts one ring (Rang);
/// later events in the same episode only raise FollowCount. Call Acknowledge when the ring has been handled so the next one raises Rang again.
/// </summary>
public sealed class DecoyWatch : IDisposable
{
    private readonly string _root;
    private readonly DecoyLedger _ledger;
    private readonly TimeSpan _maxHold;
    private readonly int _bufferBytes;
    private readonly object _gate = new();
    /// <summary>PROVISIONAL (仮置き): how long after a lock was let go the decoy may be locked again. Basis: the other side's pending open completes within moments of the release; measured only as "a gap exists" (a ring doubled under load with no wait). Review when the real holders are measured.</summary>
    public const int RetakeSettleMs = 500;
    private readonly object _retakeGate = new(); // one re-take at a time: the engine's ring handler and the inspection may both ask (two takes of one decoy would leak a lock)
    private readonly Dictionary<string, DecoyLock> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _lockable;
    private ChangeWatcher? _changes;
    private RingEpisode? _current;
    private List<(string Rel, long Ts)> _followUps = new();
    private int _followDropped;
    private string? _followFailure;   // a failure of the change notices that came while a ring was being answered (the first one; the owner records it and builds the watch anew)
    private long _followFailureTs;
    /// <summary>PROVISIONAL (仮置き): the most touches kept for one ring. Basis: a ring has at most the decoy count (a few hundred) of distinct decoys and a few notices each; more than this in the seconds one answer takes is a storm, and the answer then takes "some were not seen" (the registered agents are frozen too). Not measured.</summary>
    public const int MaxFollowUps = 1024;
    private bool _started, _disposed;
    private volatile bool _listening;
    /// <summary>The start is over: the change notices are on and the locks were asked for. Until then the owner must not call the place watched.</summary>
    public bool Listening => _listening;
    // N28 (R28): the seal. A sealed watch makes no new ring and takes no new deletion; it is only ever let go afterwards (WatchEngine.TryDetach).
    private bool _sealed;
    private int _realInFlight;   // K3: deletions of ordinary files received (under _gate) and not yet handed over to the owner (the owner's entry returned)
    private int _asking;         // B95: lock breaks waiting for the answer "was it a permission write?": in hand like a ring (under _gate)

    /// <summary>
    /// N4 fix 2: the owner's count of "a ring was made (K1) or a deletion was received (K3)" over all its watches, advanced under this watch's _gate at the moment each is made (set before Start; null = not counted).
    /// The owner reads it BEFORE it asks the other watches whether they are idle, and TrySeal asks it again under the sealing watch's _gate: a ring or a deletion that came into ANOTHER watch after that
    /// watch was read (and was not sealed yet) moves the count, so the seal is refused instead of letting the first place go while a detection is in hand elsewhere.
    /// </summary>
    public GenerationCounter? Generation { get; set; }

    /// <summary>
    /// 1.4.1: the owner's count, over all its watches, of what reached a watch and was NOT a lock broken by a write-only open: a delete or other lock break, any change notice, a failure of the notices,
    /// a deletion of an ordinary file. Set before Start; null = not counted.
    /// </summary>
    public GenerationCounter? NotOpenOnly { get; set; }

    /// <summary>Tests only: runs on the thread that made a ring, after the ring (K1) exists and before Rang is raised. Set before Start. Production leaves it empty.</summary>
    public Action<RingEpisode>? AfterEpisodeMade { get; set; }

    /// <summary>Tests only: runs on the change watcher's thread, after a deletion of an ordinary file was received (K3 counted) and before the owner's entry. Set before Start. Production leaves it empty.</summary>
    public Action<DecoyChange>? AfterRealDeleteReceived { get; set; }

    /// <summary>When the start went on after the change notices were on and then failed (the watch lives; the decoys without a lock count as gaps): what failed. Null otherwise.</summary>
    public string? StartProblem { get; private set; }

    /// <summary>When set, a lock of this watch asks it for its upper bound at the moment it breaks (set before Start). Null = the fixed maxHold of the constructor.</summary>
    public Func<TimeSpan>? HoldLimitAtBreak { get; set; }

    /// <summary>Tests only: runs inside Start, after the change notices are on and before the locks are taken.</summary>
    public Action? AfterNoticesOn { get; set; }

    /// <summary>B95: asked about a lock break that a permission or owner write makes (set before Start). Null = such a break rings at once, as any other.</summary>
    public IPermissionCheck? PermissionCheck { get; set; }

    /// <summary>Raised once per episode, on a worker thread.</summary>
    public event Action<RingEpisode>? Rang;

    /// <summary>
    /// A file or folder that is not a decoy was deleted while GuardAll is on. Not part of an episode (no Acknowledge): every deletion is raised, on the change watcher's thread,
    /// so the handler must only note it down and answer elsewhere (the engine coalesces them).
    /// </summary>
    public event Action<DecoyChange>? RealDeleted;

    private volatile bool _guardAll;

    /// <summary>On (the engine sets it when the place goes to P6) = the deletion of an ordinary file in the place is a signal too (RealDeleted).</summary>
    public bool GuardAll
    {
        get => _guardAll;
        set { _guardAll = value; var cw = _changes; if (cw is not null) cw.GuardAll = value; }
    }

    public DecoyWatch(string root, DecoyLedger ledger, TimeSpan? maxHold = null, int changeBufferBytes = 65536)
    {
        string? problem = LedgerStore.Validate(ledger);
        if (problem is not null) throw new ArgumentException("Ledger is not usable: " + problem, nameof(ledger));
        _root = Path.GetFullPath(root);
        // at a drive root only what is in the two decoy folders is locked and listened to, whatever else a record may say
        if (Places.PlacePaths.IsRootPlace(_root)) ledger = ledger with { Entries = ledger.Entries.Where(e => Places.PlacePaths.IsRootScope(e.Rel, e.IsDirectory)).ToList() };
        _ledger = ledger;
        _maxHold = maxHold ?? DecoyLock.DefaultMaxHold;
        _bufferBytes = changeBufferBytes;
        _lockable = ledger.Entries.Where(e => !e.IsDirectory).Select(e => e.Rel).ToList(); // a lock lives on a file, not on a folder
    }

    /// <summary>Starts the change notices first, then takes the locks, so nothing falls between them.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed) throw new InvalidOperationException("already started or disposed");
            _started = true;
        }
        var cw = new ChangeWatcher(_root, _ledger, _bufferBytes);
        cw.Notified += c => Note(RingSource.Change, c.Rel, c.Timestamp, null, c, null);
        cw.Failed += (ts, msg) => Note(RingSource.ChangeFailure, null, ts, null, null, msg);
        cw.RealDeleted += c =>
        {
            // R28-b: the deletion is received under _gate (K3 counted), the owner is called outside it, and the count is taken back when the owner's entry returned. After the seal nothing is received.
            lock (_gate) { if (_disposed || _sealed) return; _realInFlight++; Generation?.Advance(); NotOpenOnly?.Advance(); }
            try
            {
                AfterRealDeleteReceived?.Invoke(c);
                if (!_disposed) RealDeleted?.Invoke(c);
            }
            finally { lock (_gate) _realInFlight--; }
        };
        _changes = cw;
        cw.GuardAll = _guardAll;
        // The whole start is one step for the re-take: a ring that comes in once the notices are on makes the engine put locks back at once, and a re-take that ran before the first locks were taken
        // would take every decoy (and the start then fails to take them again: each wait for the other's lock is seconds). A re-take waits for the start to end, then sees what is held.
        lock (_retakeGate)
        {
            cw.Start();   // a failure here is a failure to start: no notice has come yet, the caller may throw the watch away
            try
            {
                AfterNoticesOn?.Invoke();
                foreach (var rel in _lockable) TakeLock(rel);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                // R28: the notices are on, so a ring may already be being handled: this is not "the start failed" (the owner would drop the watch under it). The watch lives; what was not locked is a gap.
                lock (_gate)
                {
                    StartProblem = e.GetType().Name + ": " + e.Message;
                    foreach (var rel in _lockable) if (!_locks.ContainsKey(rel)) _failed.Add(rel);
                }
            }
        }
        _listening = true;
    }

    private bool TakeLock(string rel)
    {
        // nothing behind a link is locked: it is somebody else's file, however alike (the inspection reports it, and it counts as missing its lock)
        var (lk, _) = Places.PlacePaths.PassesALink(_root, rel) ? default : DecoyLock.TryAcquire(Path.Combine(_root, rel), _maxHold, HoldLimitAtBreak);
        lock (_gate)
        {
            if (lk is null || _disposed) { _failed.Add(rel); lk?.Dispose(); return false; }
            _failed.Remove(rel);
            _locks[rel] = lk;
        }
        // A lock that breaks while another ring is being answered is kept for its own answer, which comes after that one: its bound must not run out before then (DecoyLock.MarkQueued).
        // Only where the asker owns the bound (HoldLimitAtBreak: the engine); a fixed bound given with maxHold stays what it is.
        lk.Broken += (l, b) =>
        {
            // Design "要求の読み方": access given by the OS and nothing but reading in it = not a detection; the lock is returned and taken again. (A reader reaches this only when it shares nothing.)
            if (b.IsReadOnlyRequest) { LetReaderGo(rel, l); return; }
            // B95: not asked while this place is answering a ring or waiting for its clean-up: those breaks go on exactly as before.
            if (b.MayBePermissionWrite && PermissionCheck is { } check && TryBeginAsk())
            {
                check.Ask(l.Path, b.Timestamp, yes =>
                {
                    if (!yes) { RingByLock(rel, l, b, endsAsk: true); return; }
                    Interlocked.Increment(ref _permissionBreaks);
                    LetGoAndRetake(rel, l);
                    lock (_gate) _asking--;
                });
                return;
            }
            RingByLock(rel, l, b, endsAsk: false);
        };
        return true;
    }

    private void RingByLock(string rel, DecoyLock l, LockBreak b, bool endsAsk)
    {
        if (Note(RingSource.Lock, rel, b.Timestamp, b, null, null, endsAsk) && HoldLimitAtBreak is not null) l.MarkQueued();
    }

    // The count of rings and deletions moves here too: what waits may turn out to be a ring, and a clean-up that read this watch as idle just before must not go on.
    private bool TryBeginAsk()
    {
        lock (_gate)
        {
            if (_disposed || _sealed || _current is not null || _guardAll) return false;
            _asking++;
            Generation?.Advance();
            return true;
        }
    }

    private int _permissionBreaks;
    /// <summary>B95: how many breaks by a write of the permissions or the owner were let go without a ring.</summary>
    public int PermissionBreakCount => Volatile.Read(ref _permissionBreaks);

    private int _readOnlyBreaks;
    /// <summary>How many breaks by an opener that was known to only read were let go without a ring.</summary>
    public int ReadOnlyBreakCount => Volatile.Read(ref _readOnlyBreaks);

    /// <summary>PROVISIONAL (仮置き): how many times (RetakeSettleMs apart) the lock is asked for again after a reader that shares nothing was let through, about 10 s. A reader that stays longer is picked up by the next inspection (RetakeMissing).</summary>
    private const int ReaderRetakeTries = 20;

    // An opener that came in the same break after the reader is not told apart by the OS: the change notices still report what it deletes or writes.
    private void LetReaderGo(string rel, DecoyLock lk)
    {
        Interlocked.Increment(ref _readOnlyBreaks);
        LetGoAndRetake(rel, lk);
    }

    private void LetGoAndRetake(string rel, DecoyLock lk)
    {
        lk.Release();
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < ReaderRetakeTries; i++)
            {
                await Task.Delay(RetakeSettleMs).ConfigureAwait(false);
                lock (_retakeGate)
                {
                    lock (_gate)
                        if (_disposed || (_locks.TryGetValue(rel, out var now) && !ReferenceEquals(now, lk))) return;   // taken again by someone else meanwhile
                    if (!File.Exists(Path.Combine(_root, rel)) || Retake(rel)) return;
                }
            }
        });
    }

    /// <summary>Returns true when the event came while a ring was being answered (it is kept as a follow-up for its own answer, which comes after that one).</summary>
    internal bool Note(RingSource source, string? rel, long ts, LockBreak? lk, DecoyChange? ch, string? failure, bool endsAsk = false)
    {
        RingEpisode? fresh = null;
        bool followUp = false;
        lock (_gate)
        {
            if (endsAsk) _asking--;   // B95: in the same step as the ring is made, so it is in hand all along
            if (_disposed || _sealed) return false;
            long before = NotOpenOnly?.Value ?? 0;
            if (source != RingSource.Lock || lk is not { IsWriteOpenOnly: true }) NotOpenOnly?.Advance();   // every touch passes here, the follow-ups too
            if (_current is null) { _current = fresh = new RingEpisode(ts, source, rel, lk, ch, failure) { NotOpenOnlyBefore = before }; Generation?.Advance(); }
            else
            {
                followUp = true;
                _current.AddFollow();
                // Keep which decoy and when: a touch that came while the ring was being answered may be another opponent's, and the owner answers it after (see Acknowledge).
                if (rel is not null && source != RingSource.ChangeFailure)
                {
                    if (_followUps.Count < MaxFollowUps) _followUps.Add((rel, ts)); else _followDropped++;
                }
                // A failure of the change notices while a ring is answered is not a touch, but it must not be lost either: notices were lost, so the owner records it and builds the watch anew.
                if (source == RingSource.ChangeFailure && _followFailure is null) { _followFailure = failure ?? "the change notices failed"; _followFailureTs = ts; }
            }
        }
        if (fresh is not null) { AfterEpisodeMade?.Invoke(fresh); Rang?.Invoke(fresh); }
        return followUp;
    }

    /// <summary>The ring in progress, or null.</summary>
    public RingEpisode? Current { get { lock (_gate) return _current; } }

    /// <summary>
    /// The ring has been handled: the next event starts a new ring. Returns the touches of decoys that came meanwhile (they were only counted in FollowCount before): the owner answers them,
    /// because the same decoy touched again, or another decoy touched, may be a different opponent. Taking them and ending the ring is one step, so none falls between.
    /// </summary>
    public FollowUps Acknowledge()
    {
        lock (_gate)
        {
            _current = null;
            var r = _followUps.Count == 0 && _followDropped == 0 && _followFailure is null ? FollowUps.None : new FollowUps(_followUps, _followDropped, _followFailure, _followFailureTs);
            _followUps = new List<(string Rel, long Ts)>(); _followDropped = 0; _followFailure = null; _followFailureTs = 0;
            return r;
        }
    }

    /// <summary>
    /// For the owner that ended an episode which was not a ring of a decoy (a failure of the change notices) while decoys were touched: those touches are not "follow-ups of a ring", they are rings.
    /// The first of them starts a new episode (Rang is raised for it, on the calling thread); the rest, and the count of the ones not kept, become that episode's follow-ups. (Which of the lock or the notice
    /// saw them first is not kept with a follow-up: the episode says Change, and the attribution looks at the time only.) Nothing happens when there is nothing to re-raise.
    /// </summary>
    public void Reraise(FollowUps f)
    {
        if (f.Items.Count == 0) return;
        RingEpisode? fresh = null;
        lock (_gate)
        {
            if (_disposed || _sealed) return;
            if (_current is null)
            {
                _current = fresh = new RingEpisode(f.Items[0].Ts, RingSource.Change, f.Items[0].Rel, null, null, null) { NotOpenOnlyBefore = NotOpenOnly?.Value ?? 0 };
                NotOpenOnly?.Advance();   // 1.4.1: a ring made of leftovers is never "only opened" (what they were was counted before this ring began)
                Generation?.Advance();
                for (int i = 1; i < f.Items.Count; i++) { _current.AddFollow(); AddFollowUp(f.Items[i].Rel, f.Items[i].Ts); }
            }
            else
                for (int i = 0; i < f.Items.Count; i++) { _current.AddFollow(); AddFollowUp(f.Items[i].Rel, f.Items[i].Ts); }   // an episode began meanwhile: they are its follow-ups
            _followDropped += f.Dropped;
        }
        if (fresh is not null) { AfterEpisodeMade?.Invoke(fresh); Rang?.Invoke(fresh); }
    }

    /// <summary>
    /// R28: the "attempt to seal". Under the watch's own lock (_gate): when no ring is open (K1: from the making of the ring to Acknowledge) and no deletion of an ordinary file is being handed over (K3), the watch is sealed
    /// (it makes no more rings and receives no more deletions) and true is returned; otherwise nothing is changed and false is returned. The caller (WatchEngine.TryDetach) calls it inside its own _state (the order is _state then _gate, never the reverse).
    /// </summary>
    /// <param name="stillValid">N4 fix 2: asked under _gate after the ring and deletion checks and just before the seal is set (nothing else here takes a lock; it must only read). False = not sealed, false is returned (a refusal changes nothing, as for a ring in hand). Null = no further check.</param>
    public bool TrySeal(Func<bool>? stillValid = null)
    {
        lock (_gate)
        {
            if (_disposed) return true;
            if (_current is not null || _realInFlight > 0 || _asking > 0) return false;
            if (stillValid is not null && !stillValid()) return false;
            _sealed = true;
            return true;
        }
    }

    /// <summary>
    /// R28: runs `act` under the watch's own lock (_gate) only while no ring is open (K1). The check and the act are one step against the making of a ring (Note takes _gate too): a ring is made
    /// either before it (false is returned, `act` is not run) or after it (the act has been done). `act` must only set fields (no lock of its own, no call back into the watch). Returns whether `act` ran.
    /// </summary>
    public bool RunIfNoOpenEpisode(Action act)
    {
        lock (_gate)
        {
            if (_current is not null) return false;
            act();
            return true;
        }
    }

    /// <summary>True while a ring is open (K1): made and not yet acknowledged.</summary>
    public bool HasOpenEpisode { get { lock (_gate) return _current is not null; } }

    /// <summary>
    /// N4 fix 1: no ring is open (K1) and no deletion of an ordinary file is being handed over (K3) in this watch, read under its own lock (_gate). For the engine's clean-up, which asks it of the OTHER places' watches
    /// inside its own _state section (the order is _state then _gate, as for TrySeal; nothing here takes another lock). The watch of the place being let go is asked by TrySeal, in the same section.
    /// </summary>
    public bool IsIdle { get { lock (_gate) return _current is null && _realInFlight == 0 && _asking == 0; } }

    /// <summary>
    /// Tests only: no ring is open (K1) and no deletion of an ordinary file is waiting to be handed over (K3) in ANY of the given watches, read while the _gate of every one of them is held at once
    /// (nested in the order of the list), so "all of them were idle at the same moment" is true, not a row of separate readings. The caller (the engine's QuietForTest) holds its _state first: the order is _state, then
    /// the watches' gates; no code takes one watch's gate while holding another's, and none takes _state under a gate. False as soon as one is not idle.
    /// </summary>
    /// <param name="watches">The watches to read.</param>
    public static bool AllIdleForTest(IReadOnlyList<DecoyWatch> watches) => AllIdleFrom(watches, 0, null);

    /// <summary>
    /// As AllIdleForTest, with a mark: internal (the tests' assemblies only), because the mark runs arbitrary code while the gates are held (a public entry would let a caller break the order _state, then the gates).
    /// </summary>
    /// <param name="afterRead">Called with the index of a watch right after it was read as idle, while its gate is still held (and the gates before it): what a test does there shows whether the readings are taken at one moment or one after the other.</param>
    internal static bool AllIdleForTest(IReadOnlyList<DecoyWatch> watches, Action<int> afterRead) => AllIdleFrom(watches, 0, afterRead);

    private static bool AllIdleFrom(IReadOnlyList<DecoyWatch> ws, int i, Action<int>? afterRead)
    {
        if (i == ws.Count) return true;
        lock (ws[i]._gate)
        {
            if (ws[i]._current is not null || ws[i]._realInFlight > 0 || ws[i]._asking > 0) return false;
            afterRead?.Invoke(i);
            return AllIdleFrom(ws, i + 1, afterRead);
        }
    }

    private void AddFollowUp(string rel, long ts) { if (_followUps.Count < MaxFollowUps) _followUps.Add((rel, ts)); else _followDropped++; }   // call under _gate

    /// <summary>Tests only: sets how long ago the lock of one decoy was let go (see DecoyLock.SetReleasedAgeForTest). False when there is no such lock.</summary>
    internal bool SetReleasedAgeForTest(string rel, long ageMs)
    {
        DecoyLock? lk;
        lock (_gate) _locks.TryGetValue(rel, out lk);
        if (lk is null) return false;
        lk.SetReleasedAgeForTest(ageMs);
        return true;
    }

    /// <summary>Returns the lock on one decoy (the other side's open goes on). False when there was no lock.</summary>
    public bool ReleaseLock(string rel)
    {
        DecoyLock? lk;
        lock (_gate) _locks.TryGetValue(rel, out lk);
        if (lk is null) return false;
        lk.Release();
        return true;
    }

    /// <summary>Returns the lock on one decoy only if it has broken (someone waits on it). A healthy lock is left alone. True when one was returned.</summary>
    public bool ReleaseBrokenLock(string rel)
    {
        DecoyLock? lk;
        lock (_gate) _locks.TryGetValue(rel, out lk);
        if (lk is null || !lk.IsBroken) return false;
        lk.Release();
        return true;
    }

    /// <summary>Sets the upper bound (counted from the break) of the broken lock on one decoy. No effect on a lock that has not broken.</summary>
    public void SetHoldLimit(string rel, TimeSpan total)
    {
        DecoyLock? lk;
        lock (_gate) _locks.TryGetValue(rel, out lk);
        lk?.SetHoldLimit(total);
    }

    public void ReleaseAll()
    {
        List<DecoyLock> all;
        lock (_gate) all = _locks.Values.ToList();
        foreach (var l in all) l.Release();
    }

    /// <summary>Takes a lock again on one decoy (after it was released or broken). False when it could not be taken.</summary>
    public bool Retake(string rel)
    {
        lock (_retakeGate)
        {
            DecoyLock? old;
            lock (_gate)
            {
                if (_disposed || !_lockable.Contains(rel, StringComparer.OrdinalIgnoreCase)) return false;
                _locks.Remove(rel, out old);
            }
            old?.Dispose();
            return TakeLock(rel);
        }
    }

    /// <summary>
    /// Takes the lock again on every decoy that has none now: no lock at all, or a lock that was let go at least RetakeSettleMs ago (the same condition as RetakeReleased: R28-h). A broken lock that still holds the other side
    /// is left alone (a retake would let go of it and the other side's open would complete at once), and so is a lock let go a moment ago (it settles first). Returns how many decoy files that are there are still without a lock (MissingLockCount).
    /// </summary>
    public int RetakeMissing()
    {
        lock (_retakeGate)   // the list of the ones to take is made inside the gate: a take in progress (Start) is finished first, and what it took is not taken again
        {
            List<string> need;
            lock (_gate)
                need = _lockable.Where(r =>
                {
                    if (!_locks.TryGetValue(r, out var l)) return true;
                    return !l.IsHeld && l.ReleasedForMs >= RetakeSettleMs;
                }).ToList();
            foreach (var r in need) Retake(r);
        }
        return MissingLockCount;
    }

    /// <summary>
    /// Takes the lock again on every decoy file that is still there, has no lock now, and whose old lock (if any) was let go at least RetakeSettleMs ago. A broken lock that still holds the other side
    /// is left alone, and so is one that was let go a moment ago: the other side's pending open completes just after the release, and a lock taken in that gap would be broken by it at once (a second ring for the same touch).
    /// Returns how many decoy files that still exist are without a lock afterwards (including the ones still being held by their break).
    /// </summary>
    public int RetakeReleased()
    {
        lock (_retakeGate)   // as in RetakeMissing: the list is made inside the gate
        {
            List<string> need;
            lock (_gate)
                need = _lockable.Where(r =>
                {
                    if (!_locks.TryGetValue(r, out var l)) return true;
                    return !l.IsHeld && l.ReleasedForMs >= RetakeSettleMs;
                }).ToList();
            foreach (var r in need)
                if (File.Exists(Path.Combine(_root, r))) Retake(r);
        }
        string[] all;
        lock (_gate) all = _lockable.ToArray();
        return all.Count(r => !HasLock(r) && File.Exists(Path.Combine(_root, r)));
    }

    public bool HasLock(string rel)
    {
        lock (_gate) return _locks.TryGetValue(rel, out var l) && l.IsHeld;
    }

    /// <summary>How many decoy files the last attempt could not lock (opened elsewhere without sharing, gone, ...).</summary>
    public int LockFailureCount { get { lock (_gate) return _failed.Count; } }

    /// <summary>R28-h: how many decoy files that are there have no lock now (not held: never taken, broken, or let go). Counted from the files and the locks as they are now, not from the history of failed takes (LockFailureCount keeps a file that is gone, and a failure that a later take made good only as the take records it).</summary>
    public int MissingLockCount
    {
        get
        {
            string[] all;
            lock (_gate) all = _lockable.ToArray();
            return all.Count(r => !HasLock(r) && File.Exists(Path.Combine(_root, r)));
        }
    }

    /// <summary>How many decoy files hold a lock now.</summary>
    public int LockedCount { get { lock (_gate) return _locks.Values.Count(l => l.IsHeld); } }

    /// <summary>
    /// "Usable decoys": the decoy file and its folder match the ledger and the file still has its lock. Without a report the check is by name and size only
    /// (attribute reads), so that the status does not read every decoy each time;
    /// the content hash check (DecoyPlacer.Verify) is left to the caller, who passes its report in.
    /// </summary>
    public UsableDecoys CountUsable(VerifyReport? report = null)
    {
        report ??= QuickReport();
        int usable = DecoyPlacer.CountUsable(_ledger, report, HasLock);
        int total = _ledger.Entries.Count(e => e.Kind == DecoyKind.HeadFile);
        return new UsableDecoys(usable, total);
    }

    /// <summary>Existence and size of every ledger entry, read from the directory (no file data is opened).</summary>
    private VerifyReport QuickReport()
    {
        var ok = new List<string>(); var missing = new List<string>(); var modified = new List<string>();
        foreach (var e in _ledger.Entries)
        {
            string p = Path.Combine(_root, e.Rel);
            if (Places.PlacePaths.PassesALink(_root, e.Rel)) { modified.Add(e.Rel); continue; }
            if (e.IsDirectory) { if (Directory.Exists(p)) ok.Add(e.Rel); else if (File.Exists(p)) modified.Add(e.Rel); else missing.Add(e.Rel); continue; }
            if (Directory.Exists(p)) { modified.Add(e.Rel); continue; }
            var fi = new FileInfo(p);
            if (!fi.Exists) missing.Add(e.Rel); else if (fi.Length != e.Size) modified.Add(e.Rel); else ok.Add(e.Rel);
        }
        return new VerifyReport(ok, missing, modified, new List<string>());
    }

    public void Dispose()
    {
        List<DecoyLock> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = _locks.Values.ToList();
            _locks.Clear();
        }
        _changes?.Dispose();
        foreach (var l in all) l.Dispose();
    }
}
