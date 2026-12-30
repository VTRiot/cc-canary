using CcCanary.Core.Freeze;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Attribution;

public enum AttributionKind { Unique, Multiple, Unknown }

public enum UnknownWhy { None, NoEvent, UnresolvedProcess, Inconsistent, EventsLost }

/// <summary>Who did it. Unique: exactly one process (PID and start time). Multiple: more than one candidate. Unknown: not decided (never a guess).
/// LossInWindow (N4 fix 1, design D5): the ring is in a stretch the history lost events in. For a Multiple answer it is the only place that says so (Kind stays Multiple: the candidates are still the ones to freeze); Unique and "no record" are already Unknown (EventsLost) then.</summary>
public sealed record AttributionResult(AttributionKind Kind, IReadOnlyList<ProcessIdentity> Candidates, string Reason, UnknownWhy Why = UnknownWhy.None, bool LossInWindow = false);

/// <summary>
/// Matches a decoy that rang to the process that touched it, from the record of processes and file requests (design "鳴ってから止まるまで" 2:
/// 要求と、操作の記録を結び、主を引く). Pure matching over what was recorded: no clock reads for decisions, no guessing.
/// A PID alone never names a process: it is resolved to the process that held it at the time of the request; if that cannot be said it is Unknown.
/// </summary>
public sealed class AttributionBook
{
    /// <summary>
    /// Request time window around the ring: from "ring time - before" to "ring time + after". Not fixed numbers: the service sets them from the saved settings
    /// (default 2 s before, 100 ms after; calibrated by the person in the detail settings). The same settings carry the deadline the StopResponder waits for the record (default 3 s).
    /// </summary>
    public AttributionSettings Settings
    {
        get => _settings;
        set
        {
            if (value.Problem() is { } p) throw new ArgumentException(p, nameof(value));
            _settings = value;
        }
    }
    private volatile AttributionSettings _settings = AttributionSettings.Default;
    /// <summary>File requests are kept this long (the window plus margin).</summary>
    public static readonly TimeSpan EventRetention = TimeSpan.FromSeconds(30);
    public const int MaxEvents = 100_000;

    private readonly object _gate = new();
    private readonly LinkedList<FileOpen> _events = new();
    private readonly List<LostInterval> _losses = new();
    // N4 fix 3: the stretches as they were REGISTERED (each with its number; not joined, so a stretch that joined an older one is still told as new), for "did a stretch that touches these times come in after number n".
    private readonly List<(long Seq, LostInterval Interval)> _lossLog = new();
    private long _lossSeq;
    private const int LossLogMax = 1024;
    // N4 fix 5: the highest number of a registration that was taken out of the log (the count limit or the retention): an answer that began before it cannot say whether that stretch touched its times, so it is told as "may have" (the safe side).
    private long _lossDroppedSeq;
    // B45-2: the stretches the answer's matching reads (_losses) that were taken out by the retention, each with the order it was taken out in (_dropTick goes up by one for each). The registration number above cannot say "taken out
    // after the answer began" for a stretch registered BEFORE it began (that number is not above the number the answer read), so an answer whose matching missed such a stretch would be told as "nothing missed".
    private readonly List<(long Tick, LostInterval Interval)> _dropLog = new();
    private long _dropTick;
    // PROVISIONAL (仮置き): the most taken-out stretches kept. Basis: the same thinking as LossLogMax; more than this taken out while one answer waits only happens when the source lost events more than ~30 times a second, and then the safe side is right. Review when: a real run shows an answer that waited past this many.
    private const int DropLogMax = 1024;
    private long _dropOverflowTick;
    private readonly Func<string, bool>? _keep;
    private readonly Func<int, string?, bool>? _isSelf;

    public ProcessTable Processes { get; } = new();

    /// <param name="keepPath">Which file paths are worth keeping (the guarded places). Null = keep every candidate request.</param>
    /// <param name="isSelf">(pid, image path or null) -> the request is CC Canary's own and never counts as a candidate. Null = nobody is left out.</param>
    public AttributionBook(Func<string, bool>? keepPath = null, Func<int, string?, bool>? isSelf = null) { _keep = keepPath; _isSelf = isSelf; }

    public void Add(ProcessBirth b) => Processes.Add(b);
    public void End(ProcessDeath d) => Processes.End(d);

    public void Add(FileOpen e)
    {
        // B60 R2: the OS itself (Idle 0, System 4) is never "who did it". What it does for another (a delete that came through a share) is told by that other's own request;
        // counted, it would name a process that cannot be stopped, or make two candidates out of one.
        if (e.Pid is 0 or 4) return;
        if (!IsCandidateKind(e.Kind) && e.Kind != FileOpKind.Create) return;   // nothing else can matter
        if (_keep is not null && !_keep(e.Path)) return;
        lock (_gate)
        {
            _events.AddLast(e);
            while (_events.Count > MaxEvents) _events.RemoveFirst();
            var cut = e.Time - EventRetention;
            while (_events.First is { } f && f.Value.Time < cut) _events.RemoveFirst();
        }
    }

    /// <summary>
    /// The source says it may have missed requests in this stretch. A ring whose request window touches a stretch is never "unique": a request of another process may be the one that was missed
    /// (design: Unknown is never a guess). Overlapping stretches are joined; stretches older than EventRetention (measured from the newest) are dropped, as the requests are.
    /// </summary>
    public void AddLoss(LostInterval l)
    {
        lock (_gate)
        {
            _lossLog.Add((++_lossSeq, l));
            if (_lossLog.Count > LossLogMax)
            {
                int over = _lossLog.Count - LossLogMax;
                _lossDroppedSeq = Math.Max(_lossDroppedSeq, _lossLog[over - 1].Seq);
                _lossLog.RemoveRange(0, over);
            }
            if (l.To != DateTimeOffset.MaxValue)
            {
                var logCut = l.To - EventRetention;
                foreach (var x in _lossLog) if (x.Interval.To < logCut) _lossDroppedSeq = Math.Max(_lossDroppedSeq, x.Seq);
                _lossLog.RemoveAll(x => x.Interval.To < logCut);
            }
            for (int i = _losses.Count - 1; i >= 0; i--)
            {
                var o = _losses[i];
                if (o.From <= l.To && o.To >= l.From) { l = new LostInterval(o.From < l.From ? o.From : l.From, o.To > l.To ? o.To : l.To); _losses.RemoveAt(i); }
            }
            _losses.Add(l);
            if (l.To != DateTimeOffset.MaxValue)
            {
                var cut = l.To - EventRetention;
                foreach (var x in _losses) if (x.To < cut) JournalDrop(x);
                _losses.RemoveAll(x => x.To < cut);
            }
        }
    }

    // Called under _gate. A stretch taken out of what the matching reads (not out of the log: the count limit leaves _losses as it was, so the matching still sees it).
    private void JournalDrop(LostInterval x)
    {
        _dropLog.Add((++_dropTick, x));
        if (_dropLog.Count > DropLogMax)
        {
            int over = _dropLog.Count - DropLogMax;
            _dropOverflowTick = Math.Max(_dropOverflowTick, _dropLog[over - 1].Tick);
            _dropLog.RemoveRange(0, over);
        }
    }

    /// <summary>B45-2: where the registrations and the taking-outs stood, both read in one lock (an answer reads this when it begins; LossMissedSince asks with it).</summary>
    public readonly record struct LossMark(long Registered, long Dropped);

    public LossMark CurrentLossMark { get { lock (_gate) return new LossMark(_lossSeq, _dropTick); } }

    /// <summary>N4 fix 3: the number of the last stretch registered (0 = none yet). Read before an answer; the answer's end asks LossRegisteredSince with it.</summary>
    public long LossSeq { get { lock (_gate) return _lossSeq; } }

    /// <summary>
    /// N4 fix 3 (design D5): true when a stretch the source may have missed requests in was registered AFTER number <paramref name="seq"/> (LossSeq read earlier) and touches the window of one of these times (the same test as Attribute's). An answer that
    /// was made before the stretch came in cannot have seen it; the caller then says the owner is not known.
    /// N4 fix 5: the window is the one the answer's matching used (given by the caller, never read here: a change of the settings meanwhile would make the two tests differ), and a registration that was taken out of the log
    /// since the number was read (the count limit or the retention) is told as "may have touched" (the stretch is gone, so it cannot be tested: the safe side is the acknowledgement).
    /// </summary>
    public bool LossRegisteredSince(long seq, IReadOnlyList<(string Path, DateTimeOffset Time)> touched, AttributionSettings win)
    {
        var wb = TimeSpan.FromMilliseconds(win.WindowBeforeMs);
        var wa = TimeSpan.FromMilliseconds(win.WindowAfterMs);
        lock (_gate) return _lossDroppedSeq > seq || _lossLog.Any(x => x.Seq > seq && touched.Any(t => x.Interval.From <= t.Time + wa && x.Interval.To >= t.Time - wb));
    }

    /// <summary>
    /// B45-2: "did the history miss something this answer did not see" for an answer that began at <paramref name="mark"/>. True when (a) LossRegisteredSince says so (a stretch registered after the answer began that touches its times, or one registered after it that was taken out of the log),
    /// or (b) a stretch the matching reads was taken out by the retention after the answer began and touched the window of one of the times (the matching may have run without it, whenever it was registered), or (c) so many were taken out since that the control list overflowed (it cannot be tested: the safe side).
    /// The window is the one the answer's matching used (given by the caller).
    /// </summary>
    public bool LossMissedSince(LossMark mark, IReadOnlyList<(string Path, DateTimeOffset Time)> touched, AttributionSettings win)
    {
        var wb = TimeSpan.FromMilliseconds(win.WindowBeforeMs);
        var wa = TimeSpan.FromMilliseconds(win.WindowAfterMs);
        lock (_gate)
            return _lossDroppedSeq > mark.Registered
                || _lossLog.Any(x => x.Seq > mark.Registered && touched.Any(t => x.Interval.From <= t.Time + wa && x.Interval.To >= t.Time - wb))
                || _dropOverflowTick > mark.Dropped
                || _dropLog.Any(x => x.Tick > mark.Dropped && touched.Any(t => x.Interval.From <= t.Time + wa && x.Interval.To >= t.Time - wb));
    }

    // access rights that make an open able to change or remove a file (winnt.h values)
    public const uint AccessDelete = 0x00010000, AccessGenericWrite = 0x40000000, AccessGenericAll = 0x10000000;
    public const uint AccessWriteData = 0x2, AccessAppendData = 0x4, AccessWriteEa = 0x10, AccessDeleteChild = 0x40, AccessWriteAttributes = 0x100;
    public const uint DestructiveAccessMask = AccessDelete | AccessGenericWrite | AccessGenericAll | AccessWriteData | AccessAppendData | AccessWriteEa | AccessDeleteChild | AccessWriteAttributes;

    public static bool IsDestructiveAccess(uint access) => (access & DestructiveAccessMask) != 0;
    public static bool IsCandidateKind(FileOpKind k) => k is FileOpKind.Delete or FileOpKind.Rename or FileOpKind.SetInfo or FileOpKind.CreateDeleteOnClose or FileOpKind.Write;

    public static string NormPath(string p) => p.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();

    /// <summary>
    /// A delete / rename / write request counts. A plain open counts whatever access it asks for: the real sources do not say the access (ETW's open event carries none, and the lock's notice did not either in 680 of 680 measured rings),
    /// so an unknown access is never taken as harmless. Only an open that is KNOWN to be read-only (its own access, or the access the lock break reported for the opener) is left out.
    /// </summary>
    private static bool IsCandidate(FileOpen e, uint? lockAccess)
    {
        if (IsCandidateKind(e.Kind)) return true;
        if (e.Kind != FileOpKind.Create) return false;
        return !((e.DesiredAccess ?? lockAccess) is uint a && !IsDestructiveAccess(a));
    }

    /// <summary>The request touches one of the paths within its window, or renames a folder above one (design: 祖先の改名).</summary>
    private static bool Touches(FileOpen e, Dictionary<string, List<DateTimeOffset>> byPath, TimeSpan before, TimeSpan after)
    {
        bool InWindow(List<DateTimeOffset> times) => times.Any(t => e.Time >= t - before && e.Time <= t + after);
        string ep = NormPath(e.Path);
        if (byPath.TryGetValue(ep, out var own) && InWindow(own)) return true;
        if (e.Kind != FileOpKind.Rename) return false;
        string prefix = ep + "\\";
        foreach (var (path, times) in byPath)
            if (path.StartsWith(prefix, StringComparison.Ordinal) && InWindow(times)) return true;
        return false;
    }

    private string? ImagePathOf(FileOpen e)
    {
        var alive = Processes.AliveAt(e.Pid, e.Time);
        ProcessRecord? r = e.StartFileTime is long s ? alive.FirstOrDefault(x => x.Start == s) : alive.Count == 1 ? alive[0] : null;
        return r?.ImagePath;
    }

    /// <summary>Who touched this decoy (or any path under a place: an ordinary file in P6 is asked the same way) around the moment it rang.</summary>
    public AttributionResult Attribute(string decoyPath, DateTimeOffset ringTime, uint? lockAccess = null)
        => Attribute(new[] { (decoyPath, ringTime) }, lockAccess);

    /// <summary>
    /// Who touched any of these paths, each around its own time (one answer for the whole batch: a storm of deletions in P6 is answered once, not once per file).
    /// A request counts when it touches one of the paths (or renames a folder above one) within that path's window. Several processes across the batch = Multiple.
    /// </summary>
    public AttributionResult Attribute(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, uint? lockAccess = null)
        => Attribute(touched, lockAccess, _settings);

    /// <summary>The same, with the values to use given by the caller (an answer that asks again and again keeps the values it began with).</summary>
    public AttributionResult Attribute(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, uint? lockAccess, AttributionSettings win)
    {
        // win is one reading for the whole call: a change of the settings never splits a decision
        if (touched.Count == 0) return new AttributionResult(AttributionKind.Unknown, Array.Empty<ProcessIdentity>(), "nothing to look for", UnknownWhy.NoEvent);
        var r = Decide(touched, lockAccess, win);
        // A hole in the record inside the window: "one process" and "nobody" are both unsafe words. Several candidates stay several but are marked as in a hole (D5: the person's acknowledgement is needed, and B44: the live registered AI agents are frozen with them, since the real owner may be one the lost events hid), the other Unknowns say their own reason.
        if (r.Kind is AttributionKind.Unique or AttributionKind.Multiple || (r.Kind == AttributionKind.Unknown && r.Why == UnknownWhy.NoEvent))
        {
            var wb = TimeSpan.FromMilliseconds(win.WindowBeforeMs);
            var wa = TimeSpan.FromMilliseconds(win.WindowAfterMs);
            bool lost;
            lock (_gate) lost = _losses.Any(l => touched.Any(t => l.From <= t.Time + wa && l.To >= t.Time - wb));
            if (lost) return r.Kind == AttributionKind.Multiple ? r with { LossInWindow = true } : new AttributionResult(AttributionKind.Unknown, r.Candidates, "the history has a hole in the window (events were lost); " + r.Reason, UnknownWhy.EventsLost);
        }
        return r;
    }

    private AttributionResult Decide(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, uint? lockAccess, AttributionSettings win)
    {
        TimeSpan before = TimeSpan.FromMilliseconds(win.WindowBeforeMs), after = TimeSpan.FromMilliseconds(win.WindowAfterMs);
        // path -> the times it was touched (a path asked for twice keeps both windows)
        var byPath = new Dictionary<string, List<DateTimeOffset>>();
        foreach (var (path, time) in touched)
        {
            string n = NormPath(path);
            if (!byPath.TryGetValue(n, out var times)) byPath[n] = times = new List<DateTimeOffset>();
            times.Add(time);
        }
        var lo = touched.Min(t => t.Time) - before;
        var hi = touched.Max(t => t.Time) + after;
        List<FileOpen> hits = new();
        lock (_gate)
        {
            foreach (var e in _events)
            {
                if (e.Time < lo || e.Time > hi || !IsCandidate(e, lockAccess)) continue;
                if (Touches(e, byPath, before, after)) hits.Add(e);
            }
        }
        // CC Canary's own requests (its inspections, restores) are never "who did it".
        if (_isSelf is not null) hits = hits.Where(e => !_isSelf(e.Pid, ImagePathOf(e))).ToList();
        if (hits.Count == 0) return new AttributionResult(AttributionKind.Unknown, Array.Empty<ProcessIdentity>(), "no request on the decoy in the window", UnknownWhy.NoEvent);

        var keys = new List<ProcessIdentity>();
        foreach (var e in hits)
        {
            var alive = Processes.AliveAt(e.Pid, e.Time);
            ProcessIdentity id;
            if (e.StartFileTime is long s)
            {
                // The source named the start time. The record must not say that a different process held the PID then.
                if (alive.Count > 0 && alive.All(r => r.Start != s))
                    return new AttributionResult(AttributionKind.Unknown, keys, "the request names a start time that disagrees with the record for PID " + e.Pid, UnknownWhy.Inconsistent);
                id = new ProcessIdentity(e.Pid, s);
            }
            else
            {
                if (alive.Count == 0) return new AttributionResult(AttributionKind.Unknown, keys, "no record of the process that held PID " + e.Pid + " at the request", UnknownWhy.UnresolvedProcess);
                if (alive.Count > 1) return new AttributionResult(AttributionKind.Unknown, keys, "PID " + e.Pid + " has more than one live record at the request (an end was missed)", UnknownWhy.Inconsistent);
                id = alive[0].Identity;
            }
            if (!keys.Contains(id)) keys.Add(id);
        }
        return keys.Count == 1
            ? new AttributionResult(AttributionKind.Unique, keys, "one process in " + hits.Count + " request(s)")
            : new AttributionResult(AttributionKind.Multiple, keys, keys.Count + " processes in " + hits.Count + " request(s)");
    }
}