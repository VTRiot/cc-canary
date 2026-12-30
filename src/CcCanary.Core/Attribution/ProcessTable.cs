using CcCanary.Core.Freeze;

namespace CcCanary.Core.Attribution;

/// <summary>One process as recorded from its birth. EndFileTime null = no end seen yet.</summary>
public sealed record ProcessRecord(ProcessIdentity Identity, int ParentPid, string? ImageName, string? ImagePath, string? CommandLine, long? EndFileTime, long? BirthFrame = null, bool IdentityUnconfirmed = false)
{
    public int Pid => Identity.Pid;
    /// <summary>The OS's start time: the identity of the process. Compared only with the OS's own value (never with an event's time: see <see cref="LifeStart"/>).</summary>
    public long Start => Identity.StartFileTime;
    /// <summary>
    /// B51: where the process's life begins on the clock the events' times are made on (<see cref="AttributionClock"/>). The birth event's time on that clock when the source gave it (BornAt), else the OS start time (the old behaviour).
    /// Every comparison of a life with an event's time (alive at, parent before child, the order of a PID's users) uses this; a jump of the wall clock moves Start (the OS stamps it with the wall clock) but not this.
    /// </summary>
    public long LifeStart => BirthFrame ?? Start;

    /// <summary>The name to show: the file name of the image path, else the recorded image name, else "pid N".</summary>
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrEmpty(ImagePath)) return Path.GetFileName(ImagePath);
            return string.IsNullOrEmpty(ImageName) ? "pid " + Pid : ImageName;
        }
    }
}

/// <summary>
/// The record of process births and ends, kept all the time (design: "鳴ってから親を引かない。中継の bash が先に消えるため").
/// A PID is never trusted alone: every lookup names the start time, or a moment that the process must have been alive at.
/// Ended processes are kept for <see cref="Retention"/> (PROVISIONAL 30 minutes) so a relay that already ended can still be walked through; at most <see cref="MaxRecords"/> are kept.
/// B66: an ended one that has a record with no end seen somewhere below it is kept past that time, as long as that one runs: a job left running by a shell that ended long ago is still below its AI agent.
/// </summary>
public sealed class ProcessTable
{
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
    public const int MaxRecords = 200_000;
    /// <summary>A parent must not have ended more than this before its child began (clock and rounding differences between sources). PROVISIONAL.</summary>
    public const long ParentEndSlackTicks = 50 * TimeSpan.TicksPerMillisecond;
    public const int MaxChainDepth = 64;
    /// <summary>B63-1: how long <see cref="KnownChildless"/> waits for the record (PROVISIONAL): the longest wait it can add to a freeze, for each process it is asked about.</summary>
    public const int KnownChildlessWaitMs = 20;

    private readonly object _gate = new();
    private readonly Dictionary<int, List<ProcessRecord>> _byPid = new();
    private readonly Dictionary<int, int> _namedAsParent = new();   // B63-1: how many records name this PID as their parent (see KnownChildless)
    private int _count;
    private int _sincePrune;
    // B51: the newest time seen on the events' clock (a birth's frame, an end told OnClock). Prune measures "now" on it once anything on that clock has been told (a birth that carried a frame, or an end that said OnClock;
    // the wall clock may have jumped; the ends are on the events' clock). Until then it is the wall clock as before.
    private long _latestFrame;
    private bool _frameSeen;

    public int Count { get { lock (_gate) return _count; } }

    public void Add(ProcessBirth b)
    {
        lock (_gate)
        {
            if (!_byPid.TryGetValue(b.Identity.Pid, out var list)) _byPid[b.Identity.Pid] = list = new List<ProcessRecord>();
            long? frame = b.BornAt?.UtcDateTime.ToFileTimeUtc();
            // The same process told twice (a start event and a rundown row) is one record. B51 fix 1 [3]: but when the wall clock went back, a later process of the same PID can get the SAME OS start time as an earlier one: a birth whose
            // frame is after the end already seen on that record is a LATER life, a record of its own (told by the order on the events' clock; the freezing side still checks the OS, which gives the same pair for whichever runs).
            // A birth with no frame, or a record with no end seen, cannot be told apart: the same process (as before).
            int i = list.FindLastIndex(r => r.Start == b.Identity.StartFileTime && !(r.EndFileTime is long e && frame is long f && f > e));
            var rec = new ProcessRecord(b.Identity, b.ParentPid, b.ImageName, b.ImagePath, b.CommandLine, null, frame, b.Unconfirmed);
            if (i >= 0)
            {
                // The same process told twice (a start event and a rundown row): keep the richer facts, keep an end already seen.
                var old = list[i];
                list[i] = rec with
                {
                    ImageName = rec.ImageName ?? old.ImageName,
                    ImagePath = rec.ImagePath ?? old.ImagePath,
                    CommandLine = rec.CommandLine ?? old.CommandLine,
                    ParentPid = rec.ParentPid != 0 ? rec.ParentPid : old.ParentPid,
                    EndFileTime = old.EndFileTime,
                    // The frame a start event gave is the exact one; a rundown row's frame is made from the OS's start time and the wall clock's offset now (off by a jump): it never replaces one that is there.
                    BirthFrame = b.Rundown ? old.BirthFrame ?? rec.BirthFrame : rec.BirthFrame ?? old.BirthFrame,
                    // B51 fix 4: confirmed once = confirmed (the OS gave this very pair for it at least once)
                    IdentityUnconfirmed = old.IdentityUnconfirmed && rec.IdentityUnconfirmed,
                };
                NameParentLocked(old.ParentPid, -1); NameParentLocked(list[i].ParentPid, +1);
                list.Sort((x, y) => x.LifeStart.CompareTo(y.LifeStart));
            }
            else { list.Add(rec); NameParentLocked(rec.ParentPid, +1); list.Sort((x, y) => x.LifeStart.CompareTo(y.LifeStart)); _count++; }
            // B51 fix 2 [4]: "now" for the retention moves only by a frame that was KEPT (a rundown row's frame that lost to the start event's is off by a jump and must not move it).
            bool kept = i < 0 ? frame is not null : list.Exists(r => r.Start == b.Identity.StartFileTime && r.BirthFrame == frame && frame is not null);
            if (kept && frame is long fr) { _frameSeen = true; if (fr > _latestFrame) _latestFrame = fr; }
            if (++_sincePrune >= 4096 || _count > MaxRecords) { _sincePrune = 0; PruneLocked(PruneNow()); }
        }
    }

    public void End(ProcessDeath d)
    {
        long end = d.Time.UtcDateTime.ToFileTimeUtc();
        lock (_gate)
        {
            if (!_byPid.TryGetValue(d.Pid, out var list)) return;
            // B51 fix 1 [3]: two lives of a PID can share the OS start time: the end is of the one that has not ended (the latest such).
            int i = d.StartFileTime is long s
                ? list.FindLastIndex(r => r.Start == s && r.EndFileTime is null)
                : list.FindLastIndex(r => r.EndFileTime is null);
            if (i < 0) return;
            if (d.OnClock) { _frameSeen = true; if (end > _latestFrame) _latestFrame = end; }
            list[i] = list[i] with { EndFileTime = end };
        }
    }

    /// <summary>
    /// The record of this identity (PID and OS start time). Two lives of a PID can share the pair (B51 fix 1 [3]: the wall clock went back): the one with no end seen, else the latest. The OS gives the same pair for whichever runs,
    /// so the freezing side asks for the pair and gets the current life.
    /// </summary>
    public ProcessRecord? Find(ProcessIdentity id)
    {
        lock (_gate) return CurrentLocked(id.Pid, id.StartFileTime);
    }

    private ProcessRecord? CurrentLocked(int pid, long start)
        => _byPid.TryGetValue(pid, out var l) ? l.FindLast(r => r.Start == start && r.EndFileTime is null) ?? l.FindLast(r => r.Start == start) : null;

    /// <summary>
    /// The records of this PID that were alive at the moment (born at or before it, not ended before it). Normally 0 or 1; more than one means the record is inconsistent (an end was missed).
    /// </summary>
    public IReadOnlyList<ProcessRecord> AliveAt(int pid, DateTimeOffset when)
    {
        long t = when.UtcDateTime.ToFileTimeUtc();
        lock (_gate)
        {
            if (!_byPid.TryGetValue(pid, out var l)) return Array.Empty<ProcessRecord>();
            return l.Where(r => r.LifeStart <= t + ParentEndSlackTicks && (r.EndFileTime is null || r.EndFileTime >= t - ParentEndSlackTicks)).ToList();
        }
    }

    /// <summary>The records with no end seen yet (oldest first). The record's own word only: the caller checks the OS before acting on one.</summary>
    public IReadOnlyList<ProcessRecord> Alive()
    {
        lock (_gate) return _byPid.Values.SelectMany(l => l).Where(r => r.EndFileTime is null).OrderBy(r => r.LifeStart).ThenBy(r => r.Pid).ToList();
    }

    /// <summary>All records of this PID (oldest first).</summary>
    public IReadOnlyList<ProcessRecord> ByPid(int pid)
    {
        lock (_gate) return _byPid.TryGetValue(pid, out var l) ? l.ToList() : Array.Empty<ProcessRecord>();
    }

    /// <summary>
    /// The parent of a process: the record of its parent PID that was born before it and had not ended before it began. Null when there is none
    /// (the parent is not in the record, or ended before the child began: the parent PID the child carries is then stale and must not be followed).
    /// </summary>
    public ProcessRecord? ParentOf(ProcessRecord child)
    {
        if (child.ParentPid <= 0) return null;
        lock (_gate)
        {
            if (!_byPid.TryGetValue(child.ParentPid, out var l)) return null;
            for (int i = l.Count - 1; i >= 0; i--)
            {
                var p = l[i];
                if (p.LifeStart > child.LifeStart) continue;           // born after the child: a later user of the PID
                if (p.EndFileTime is long e && e < child.LifeStart - ParentEndSlackTicks) return null;   // the latest earlier one was already gone: stale
                return p.Identity == child.Identity ? null : p;
            }
            return null;
        }
    }

    /// <summary>The parents above a process, nearest first. Stops at a missing parent, a loop or <see cref="MaxChainDepth"/>.</summary>
    public IReadOnlyList<ProcessRecord> Ancestors(ProcessIdentity id) => Find(id) is { } start ? Ancestors(start) : Array.Empty<ProcessRecord>();

    /// <summary>B49-6: the parents above this very record (the version of it the caller already read), nearest first: the caller's own reading of the process and the chain above it come from the same version of its record.</summary>
    public IReadOnlyList<ProcessRecord> Ancestors(ProcessRecord start)
    {
        var res = new List<ProcessRecord>();
        ProcessRecord? cur = start;
        var seen = new HashSet<ProcessIdentity> { start.Identity };
        while (cur is not null && res.Count < MaxChainDepth)
        {
            var p = ParentOf(cur);
            if (p is null || !seen.Add(p.Identity)) break;
            res.Add(p);
            cur = p;
        }
        return res;
    }

    /// <summary>
    /// The live children of every process, by the identity of the parent: a record with no end seen yet whose parent (see <see cref="ParentOf"/>) is that process AND that began strictly after the parent began
    /// (a child cannot be older than its parent; a record whose parent PID was reused later, or whose parent had ended before it began, has no parent here and is in nobody's list).
    /// Each list is oldest first. The record's own word only: the caller checks each against the OS before acting on one.
    /// </summary>
    public IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessRecord>> LiveChildren() => ChildrenWhere(r => r.EndFileTime is null);

    /// <summary>
    /// B44 fix 1: the children of every process by the same rule as <see cref="LiveChildren"/> (the parent is found by <see cref="ParentOf"/> and the child began strictly after it), but the ones with an end seen are in the lists too.
    /// For walking down THROUGH a relay that has ended (or that the OS no longer has) to the live processes below it. The record's own word only; what lay below a process the record has dropped cannot be found through it (an ended one is dropped after <see cref="Retention"/>, but not while something runs below it).
    /// </summary>
    public IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessRecord>> Children() => ChildrenWhere(_ => true);

    /// <summary>
    /// B66: <see cref="Children"/> and, from the same reading, the processes that have a record with no end seen somewhere below them, by the same parent-child rule.
    /// The walk below a culprit does not let its ordinary limit cut a relay that is in this set. The record's own word only: a lost end leaves the marks above it; a wrong end gives none.
    /// </summary>
    public (IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessRecord>> Children, IReadOnlySet<ProcessIdentity> LiveBelow) ChildrenAndLiveBelow()
    {
        var liveBelow = new HashSet<ProcessIdentity>();
        return (ChildrenWhere(_ => true, liveBelow), liveBelow);
    }

    /// <summary>
    /// B63-1: true only when the process is in the record and <see cref="Children"/> would hold nothing for it (the same rule, ended ones too). Not in the record (dropped meanwhile) = false: its children cannot be told.
    /// It is asked in the middle of a freeze and the record's lock is shared with the answers of the other places, so no map is made: when nobody names the PID as its parent (nearly always, for whom this is asked about)
    /// it is known at once; else (a child, or a PID used again) one look over the record.
    /// </summary>
    public bool KnownChildless(ProcessIdentity id)
    {
        // Another place's answer may hold the record for a second while it makes its map of children: a freeze that is under way does not wait for that (not told in time = not known).
        if (!Monitor.TryEnter(_gate, KnownChildlessWaitMs)) return false;
        try
        {
            if (CurrentLocked(id.Pid, id.StartFileTime) is not { } me) return false;
            if (!_namedAsParent.ContainsKey(id.Pid)) return true;
            foreach (var lives in _byPid.Values)
                foreach (var rec in lives)
                    if (rec.ParentPid == id.Pid && rec.LifeStart > me.LifeStart && ReferenceEquals(ParentOf(rec), me) && ReferenceEquals(rec, CurrentLocked(rec.Pid, rec.Start))) return false;
            return true;
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>For the tests: runs something while the record is held (as another place's answer does).</summary>
    internal void WhileHeldForTest(Action act) { lock (_gate) act(); }

    /// <summary>For the tests: the numbers kept by <see cref="NameParentLocked"/> are what a count over the whole record gives.</summary>
    internal bool NamedAsParentAgreesForTest()
    {
        lock (_gate)
        {
            var now = _byPid.Values.SelectMany(l => l).GroupBy(r => r.ParentPid).ToDictionary(g => g.Key, g => g.Count());
            return now.Count == _namedAsParent.Count && now.All(kv => _namedAsParent.GetValueOrDefault(kv.Key) == kv.Value);
        }
    }

    /// <summary>One more (or one fewer) record in the table names this PID as its parent. Under the lock, wherever a record comes in, goes out or changes its parent PID.</summary>
    private void NameParentLocked(int parentPid, int by)
    {
        int n = _namedAsParent.GetValueOrDefault(parentPid) + by;
        if (n > 0) _namedAsParent[parentPid] = n; else _namedAsParent.Remove(parentPid);
    }

    /// <summary>The parent in whose list of children this record is, or null when it is in nobody's list: <see cref="ParentOf"/>, begun strictly before it, and the current life of its pair. Under the lock.</summary>
    private ProcessRecord? ListedParentLocked(ProcessRecord child)
    {
        var parent = ParentOf(child);
        if (parent is null || child.LifeStart <= parent.LifeStart) return null;
        // B51 fix 1 [3]: the map is keyed by the pair; when two lives of a PID share it, the children are the current life's only (an older life's children would otherwise be frozen as the new one's descendants)
        // The only record of its PID is the current life of its pair: the look through the list (made for every record, and again on the way up) is for a PID that has been used again.
        return _byPid[parent.Pid].Count == 1 || ReferenceEquals(parent, CurrentLocked(parent.Pid, parent.Start)) ? parent : null;
    }

    /// <param name="liveBelow">B66: when given, filled with everyone above a record with no end seen (see <see cref="ChildrenAndLiveBelow"/>; <paramref name="take"/> must then take the records with no end seen).</param>
    private IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessRecord>> ChildrenWhere(Func<ProcessRecord, bool> take, HashSet<ProcessIdentity>? liveBelow = null)
    {
        var map = new Dictionary<ProcessIdentity, List<ProcessRecord>>();
        lock (_gate)
        {
            var unended = new List<ProcessRecord>();
            foreach (var rec in _byPid.Values.SelectMany(l => l).Where(take).OrderBy(r => r.LifeStart).ThenBy(r => r.Pid))
            {
                if (liveBelow is not null && rec.EndFileTime is null) unended.Add(rec);
                // B66: an older life that shares its pair with a later one is in nobody's list: whoever took it for a child would ask the OS about the later life, and find the later life's children under its key
                if (_byPid[rec.Pid].Count > 1 && !ReferenceEquals(rec, CurrentLocked(rec.Pid, rec.Start))) continue;
                if (ListedParentLocked(rec) is not { } parent) continue;
                if (!map.TryGetValue(parent.Identity, out var kids)) map[parent.Identity] = kids = new List<ProcessRecord>();
                kids.Add(rec);
            }
            // B66: up from each of them to the first one already marked (the start falls strictly on the way up, so there is no loop). There are a few hundred of them, however many records there are.
            foreach (var rec in unended)
                for (var p = ListedParentLocked(rec); p is not null && liveBelow!.Add(p.Identity); p = ListedParentLocked(p)) { }
        }
        return map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ProcessRecord>)kv.Value);
    }

    private static long NowFileTime() => DateTime.UtcNow.ToFileTimeUtc();

    /// <summary>B51: "now" for the retention: the newest time on the events' clock once a birth carried a frame or an end said OnClock (a jump of the wall clock must not make a relay that ended a moment ago look old), else the wall clock as before.</summary>
    private long PruneNow() => _frameSeen ? _latestFrame : NowFileTime();

    private void PruneLocked(long now)
    {
        long cut = now - Retention.Ticks;
        // B66: dropping a relay that something still runs under would cut that one off from its AI agent, both ways (the agent would not be frozen for what it does, nor it for what the agent does).
        // The links kept are the ones the way UP uses (ParentOf; the lists of children hold a part of them), and each record is kept for itself: two lives of a PID can share the pair (B51 fix 1 [3]), and only the one it runs under stays.
        var keep = new HashSet<ProcessRecord>(ReferenceEqualityComparer.Instance);
        foreach (var rec in _byPid.Values.SelectMany(l => l).Where(r => r.EndFileTime is null))
            for (var p = ParentOf(rec); p is not null && keep.Add(p); p = ParentOf(p)) { }
        bool Drop(ProcessRecord r) => r.EndFileTime is long e && e < cut && !keep.Contains(r);
        foreach (var pid in _byPid.Keys.ToList())
        {
            var l = _byPid[pid];
            foreach (var r in l) if (Drop(r)) NameParentLocked(r.ParentPid, -1);
            int removed = l.RemoveAll(Drop);
            _count -= removed;
            if (l.Count == 0) _byPid.Remove(pid);
        }
        if (_count > MaxRecords)
        {
            // Over the cap even after the time cut: drop the oldest ended ones first, and the ones with something running below them last.
            var ended = _byPid.Values.SelectMany(x => x).Where(r => r.EndFileTime is not null).OrderBy(r => keep.Contains(r)).ThenBy(r => r.EndFileTime).Take(_count - MaxRecords).ToList();
            foreach (var r in ended)
                if (_byPid.TryGetValue(r.Pid, out var l) && l.Remove(r)) { NameParentLocked(r.ParentPid, -1); _count--; if (l.Count == 0) _byPid.Remove(r.Pid); }
        }
    }
}
