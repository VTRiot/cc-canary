using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service;

// 1.4: the record of each detection ("回"): a small summary of what the service knows now, one file per detection. Nothing is guessed afterwards from appended lines.

internal sealed record HistoryParty(string Name, int Pid, DateTimeOffset StartedAt, string Role, bool Frozen, bool EverFrozen, string? Outcome);   // Frozen = now; EverFrozen = confirmed at least once
internal sealed record HistoryLink(string Name, int Pid, string? Passed);
internal sealed record HistoryVerdict(string Kind, string? Name);

internal sealed record HistoryBody(
    int Format, string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ResumedAt,
    DateTimeOffset SavedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedAt,
    IReadOnlyList<string> Places, IReadOnlyList<HistoryVerdict> Verdicts, IReadOnlyList<IReadOnlyList<HistoryLink>> Chains,
    IReadOnlyList<HistoryParty> Parties, int Omitted, bool Acknowledged, bool AwaitingAck, bool PersonActed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastRungAt = null);

/// <summary>What one answer says for the record, made outside the engine's lock.</summary>
internal sealed record HistoryFacts(HistoryVerdict Verdict, IReadOnlyList<(ProcessIdentity Candidate, IReadOnlyList<HistoryLink> Links, bool Known)> Chains)
{
    public const string Ai = "AI", Script = "Script", Unknown = "Unknown";
    public static readonly HistoryVerdict NotKnown = new(Unknown, null);
    public static readonly HistoryFacts None = new(NotKnown, Array.Empty<(ProcessIdentity, IReadOnlyList<HistoryLink>, bool)>());
    public const int MaxChains = 8, MaxLinks = 16;

    public static HistoryFacts Of(StopOutcome o, AgentRegistry agents)
    {
        var kind = DetectionVerdict.Judge(o.Kind, o.AckReasons, o.Lineages, agents);
        var verdict = kind == VerdictKind.Unknown
            ? DetectionVerdict.KnownName(o.Kind, o.AckReasons, o.Lineages) is { } name ? new HistoryVerdict(Unknown, name) : NotKnown   // 1.4.1: the name, when the one opponent is known
            : new HistoryVerdict(kind == VerdictKind.Ai ? Ai : Script, o.Lineages![0].Self!.DisplayName);
        var chains = new List<(ProcessIdentity, IReadOnlyList<HistoryLink>, bool)>();
        foreach (var l in (o.Lineages ?? Array.Empty<Lineage>()).Take(MaxChains))
        {
            var links = new List<HistoryLink> { new(l.Self?.DisplayName ?? "pid " + l.Id.Pid, l.Id.Pid, DetectionVerdict.Passing(l.Self)) };
            links.AddRange(l.Above.Take(MaxLinks - 1).Select(a => new HistoryLink(a.DisplayName, a.Pid, DetectionVerdict.Passing(a))));
            chains.Add((l.Id, links, l.Self is not null));
        }
        return new HistoryFacts(verdict, chains);
    }
}

/// <summary>The open detection, in memory. Every member but the last group is guarded by the engine's _state; the last group belongs to the writer alone.</summary>
internal sealed class HistoryEpisode
{
    public const int MaxParties = 256, MaxPlaces = 64, MaxVerdicts = 32, MaxOmittedCounted = 4096;
    public readonly string Id = Guid.NewGuid().ToString("N");
    public readonly long StartTick = System.Diagnostics.Stopwatch.GetTimestamp();
    public long LastTick = System.Diagnostics.Stopwatch.GetTimestamp();   // the last thing noted
    public long RungTick;   // the last time a decoy rang or a file was deleted for this detection (0 = not since this record began)
    public int Judging;   // rings noted here whose handling is not over
    public bool Resumed;
    public readonly HashSet<string> Places = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<HistoryVerdict> Verdicts = new();
    public readonly Dictionary<ProcessIdentity, IReadOnlyList<HistoryLink>> Chains = new();
    public readonly Dictionary<ProcessIdentity, HistoryParty> Parties = new();
    public readonly Dictionary<ProcessIdentity, HistoryParty> Omitted = new();   // never also in Parties; kept so that one that comes back keeps what was seen first
    private readonly HashSet<ProcessIdentity> _chainsWithoutRecord = new();
    public bool Acknowledged, PersonActed;
    public long Version;

    // the writer's own
    public DateTimeOffset? WallStart;
    public string? FileName;
    public long WrittenVersion = -1;
    public volatile bool Writing;   // from before the first byte until WrittenVersion is set: it may already be on the disk
    public bool WrittenAwaiting;
    public long WrittenRungTick;
    public bool Failed;   // the last writing of it failed: what is on the disk (if anything) is not what is known
    private long _rungWallTick;
    private DateTimeOffset _rungWall;

    public void Place(string place) { if (Places.Count < MaxPlaces && Places.Add(place)) Version++; }
    /// <summary>Full = the names are no longer added, but a kind (AI / Script / Unknown) seen for the first time always is.</summary>
    public void Verdict(HistoryVerdict v)
    {
        if (Verdicts.Contains(v)) return;
        if (Verdicts.Count >= MaxVerdicts)
        {
            if (Verdicts.Any(x => x.Kind == v.Kind)) return;
            v = new HistoryVerdict(v.Kind, null);
        }
        Verdicts.Add(v);
        Version++;
    }

    /// <summary>The first chain of a candidate stays, unless it was made without the candidate's record and this one has it.</summary>
    public void Chain(ProcessIdentity candidate, IReadOnlyList<HistoryLink> links, bool known = true)
    {
        if (Chains.ContainsKey(candidate))
        {
            if (known && _chainsWithoutRecord.Remove(candidate)) { Chains[candidate] = links; Version++; }
            return;
        }
        if (Chains.Count >= HistoryFacts.MaxChains) return;
        Chains[candidate] = links;
        if (!known) _chainsWithoutRecord.Add(candidate);
        Version++;
    }

    /// <summary>A signal came: memory only (this is on the way from the ring to the freeze). Not a change of Version: the writer compares the tick.</summary>
    public void Rang() => RungTick = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>
    /// The writer only: the wall time of the last signal, fixed once for each tick, counted back from the clock as it is now (so a later day is that day on the wall), never before the start.
    /// </summary>
    public DateTimeOffset? RungAt(DateTimeOffset now, long asked)
    {
        long tick = Volatile.Read(ref RungTick);
        if (tick == 0) return null;
        if (tick != _rungWallTick)
        {
            _rungWall = now + TimeSpan.FromSeconds((tick - asked) / (double)System.Diagnostics.Stopwatch.Frequency);
            _rungWallTick = tick;
        }
        return _rungWall < WallStart ? WallStart : _rungWall;
    }

    public void Ack() { if (!Acknowledged) { Acknowledged = true; Version++; } }
    public void Acted() { if (!PersonActed) { PersonActed = true; Version++; } }

    /// <summary>The same process (PID and start time) is one party: its name and role stay as first seen, the latest state wins, and "was ever frozen" is kept.</summary>
    public void Party(ProcessIdentity id, StoppedParty row, bool wasFrozen)
    {
        if (Parties.TryGetValue(id, out var was))
        {
            var now = was with { Frozen = row.Frozen, EverFrozen = was.EverFrozen || wasFrozen, Outcome = row.Resolution };
            if (now != was) { Parties[id] = now; Version++; }
            return;
        }
        var made = Omitted.TryGetValue(id, out var before)
            ? before with { Frozen = row.Frozen, EverFrozen = before.EverFrozen || wasFrozen, Outcome = row.Resolution }
            : new HistoryParty(row.Name, row.Pid, row.StartedAt, row.Role, row.Frozen, wasFrozen, row.Resolution);
        if (Parties.Count >= MaxParties)
        {
            // Full: the ones not settled are kept first. A settled one makes room for one that is not.
            ProcessIdentity? settled = null;
            if (row.Resolution is null)
                foreach (var kv in Parties) if (kv.Value.Outcome is not null) { settled = kv.Key; break; }
            if (settled is null) { LeaveOut(id, made); return; }
            LeaveOut(settled.Value, Parties[settled.Value]);
            Parties.Remove(settled.Value);
        }
        Omitted.Remove(id);
        Parties[id] = made;
        Version++;
    }

    private void LeaveOut(ProcessIdentity id, HistoryParty p)
    {
        if (Omitted.ContainsKey(id)) { Omitted[id] = p; return; }
        if (Omitted.Count >= MaxOmittedCounted) return;
        Omitted[id] = p;
        Version++;
    }

    /// <summary>The writer only, once WallStart is fixed.</summary>
    public DateTimeOffset At(long tick) => WallStart!.Value + TimeSpan.FromSeconds((tick - StartTick) / (double)System.Diagnostics.Stopwatch.Frequency);

    public HistoryBody Copy(DateTimeOffset savedAt, DateTimeOffset? endedAt, bool awaiting, DateTimeOffset? lastRungAt) => new(1, Id,
        Resumed ? null : WallStart, Resumed ? WallStart : null, savedAt, endedAt, Places.ToArray(), Verdicts.ToArray(), Chains.Values.ToArray(),
        Parties.Values.ToArray(), Omitted.Count, Acknowledged, awaiting, PersonActed, lastRungAt);
}

/// <summary>The files of the detection records (in the settings folder, which only SYSTEM and administrators write).</summary>
internal static class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex Name = new(@"\A[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}\.json\z", RegexOptions.CultureInvariant);
    private static readonly Regex Temp = new(@"\A[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}\.json\.tmp\z", RegexOptions.CultureInvariant);

    public static string FileNameOf(DateTimeOffset start, string id) =>
        start.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "-" + id + ".json";

    public static bool IsRecordName(string name) => Name.IsMatch(name);

    public static bool IsLink(string dir) => Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0;

    /// <summary>A temporary file, flushed, then put in place (power loss is not promised). abandoned = the writer was given up: nothing more goes to the disk (false).</summary>
    public static bool Save(string dir, string name, HistoryBody body, Action<string>? beforePublish, Func<bool> abandoned)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (abandoned()) return false;
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name), temp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            beforePublish?.Invoke(temp);
            if (abandoned()) return false;
            File.Move(temp, path, true);
            return true;
        }
        catch
        {
            // only our own temporary file; the version before it was not touched
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static bool Plain(string file) => (File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;

    public static void RemoveLeftTemps(string dir)
    {
        foreach (string f in Directory.GetFiles(dir))
            if (Temp.IsMatch(Path.GetFileName(f)) && Plain(f)) File.Delete(f);
    }

    /// <summary>Removes the oldest (by name) beyond the limit, never one of the kept names; one that cannot be removed is passed over. False = still over the limit (tried again later).</summary>
    public static bool Prune(string dir, int limit, IReadOnlyCollection<string?> keep)
    {
        var records = Directory.GetFiles(dir).Where(f => Name.IsMatch(Path.GetFileName(f)) && Plain(f)).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();
        int over = records.Count - limit;
        foreach (string f in records)
        {
            if (over <= 0) break;
            if (keep.Contains(Path.GetFileName(f))) continue;
            try { File.Delete(f); over--; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return over <= 0;
    }
}

public sealed partial class WatchEngine
{
    // PROVISIONAL (仮置き): how often the writer looks, how long a normal end waits for it, how many records are kept, and the size at which rings.jsonl is set aside at the start.
    internal static readonly TimeSpan HistoryPeriodDefault = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan HistoryStopWait = TimeSpan.FromSeconds(2);
    private const int HistoryStopWriteMs = 500;   // of the wait above, what is left for the last writing
    internal const int HistoryLimitDefault = 1000;
    internal const long RingsSetAsideBytes = 8 * 1024 * 1024;

    private HistoryEpisode? _episode;                  // guarded by _state
    private readonly object _historyTick = new();      // one writer's round at a time (the engine never takes it)
    private readonly ManualResetEventSlim _historyWake = new(false);
    private Thread? _historyThread;
    private long _historyStopBy;                       // Environment.TickCount64 by which the last copy must be over
    private volatile bool _historyStopping, _historyAbandoned;
    private const int MaxEndedKept = 32;               // PROVISIONAL (仮置き): ended detections kept in memory while nothing can be written
    private readonly List<(HistoryEpisode Episode, long EndTick)> _over = new();              // guarded by _state: ended before the writer looked (SplitHistoryIfOver)
    private readonly List<(string Name, HistoryBody Body, bool OnDisk)> _endedUnwritten = new();   // the writer's own
    private bool _historyNoted, _historyLinkNoted, _pruneNoted, _pruneDue;
    private int _historyLost;   // detections given up before their record was on the disk as it stands (too many were waiting)
    private int _unwritten;     // what the history answer says: not on the disk as known. Set by the writer at each round; read without a lock
    private readonly HashSet<ProcessIdentity> _restoredFrozen = new();   // of the rows taken over from the run before: those the file said were frozen

    private string HistoryDir => Path.Combine(_opt.ConfigDir, "history");

    // 1.4: the watched time (the writer's own; the answer takes its snapshot).
    private WatchedTime? _watchedTime;
    private WatchedTime Watched => _watchedTime ?? Interlocked.CompareExchange(ref _watchedTime, new WatchedTime(HistoryDir, Note, () => _historyAbandoned), null) ?? _watchedTime;

    /// <summary>The history answer. It takes none of the engine's locks (_state, _io, _historyTick).</summary>
    public HistoryResponse ReadHistory(DateTimeOffset now) => HistoryReading.Read(HistoryDir, Watched.Snapshot, now, unwritten: Volatile.Read(ref _unwritten));

    /// <summary>Tests only: hands the current value of the watched time to the answer now (in the product: once a minute).</summary>
    internal void PublishWatchedForTest() { lock (_historyTick) Watched.Publish(_now(), System.Diagnostics.Stopwatch.GetTimestamp()); }

    /// <summary>
    /// Call under _state. True = there is a guarded place, the start inspection is over, and every place is being watched (the same facts as HasDeadWatch: a listening watch and no lost notices;
    /// and P2, P6, or being inspected again from P2). One pass over the places, nothing else.
    /// </summary>
    private bool WatchedNow() => !_disposed && !_startupRunning && _places.Count > 0 && _places.All(p => !Blind(p)
        && (p.State is PlaceState.P2Watching or PlaceState.P6RangCleaning || (p.State == PlaceState.P1Inspecting && p.Prior == PlaceState.P2Watching)));

    private static readonly TimeSpan WatchedSeenWithin = TimeSpan.FromSeconds(1);   // PROVISIONAL (仮置き)

    /// <summary>Tests only.</summary>
    internal bool WatchedNowForTest() { lock (_state) return WatchedNow(); }

    // ---- the memory (every one is called under _state; no clock, no disk, and nothing goes out but OutOfMemoryException) ----

    private void Recording(Action<HistoryEpisode> change)
    {
        try { change(_episode ??= new HistoryEpisode()); _episode.LastTick = System.Diagnostics.Stopwatch.GetTimestamp(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Note("the detection record could not be noted: " + e.GetType().Name); }
    }

    // Over = every opponent settled, nothing waits for the person, no place on guard.
    private bool DetectionOver() => !_acks.AnyAwaiting && _stopped.All(s => s.IsSettled) && _places.All(p => p.State != PlaceState.P6RangCleaning);

    /// <summary>
    /// Called (under _state) by a new ring before it is noted: when the detection before it is over and only the writer has not looked yet (a slow disk), it ends here and the ring begins another.
    /// Every other way in needs a place on guard, so it comes after such a ring. A ring noted in it that is still being judged keeps it open.
    /// </summary>
    private void SplitHistoryIfOver()
    {
        if (_episode is not { Judging: 0 } ep || !DetectionOver()) return;
        if (_over.Count >= MaxEndedKept)   // as KeepEnded
        {
            _over.RemoveAt(Math.Max(0, _over.FindIndex(x => !x.Episode.Writing && Volatile.Read(ref x.Episode.WrittenVersion) < 0)));
            Interlocked.Increment(ref _historyLost);
        }
        _over.Add((ep, ep.LastTick));
        _episode = null;
    }

    /// <summary>A change to the open detection only: none is made for it.</summary>
    private void RecordingIfOpen(Action<HistoryEpisode> change) { if (_episode is not null) Recording(change); }

    /// <summary>Made outside the engine's lock.</summary>
    private HistoryFacts HistoryFactsOf(StopOutcome outcome)
    {
        try { return HistoryFacts.Of(outcome, _opt.Agents ?? AgentRegistry.Default()); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Note("the detection record could not be judged: " + e.GetType().Name);
            return HistoryFacts.None;
        }
    }

    private static void RecordAnswer(HistoryEpisode ep, HistoryFacts facts, bool unsure)
    {
        ep.Verdict(unsure ? HistoryFacts.NotKnown : facts.Verdict);
        foreach (var (candidate, links, known) in facts.Chains) ep.Chain(candidate, links, known);
    }

    // ---- the start and the end ----

    /// <summary>At the end of Load: a detection that was not over when the run before ended goes on as a new record; then the writer starts.</summary>
    private void StartHistory()
    {
        lock (_state)
        {
            var guarded = _places.Where(p => p.State == PlaceState.P6RangCleaning).Select(p => p.Path).ToList();
            if (guarded.Count > 0 || _stopped.Any(s => !s.IsSettled))
                Recording(ep =>
                {
                    ep.Resumed = true;
                    foreach (var place in guarded) ep.Place(place);
                    foreach (var row in _stopped) ep.Party(IdOf(row), row, _restoredFrozen.Contains(IdOf(row)));
                });
        }
        if (_historyThread is not null) return;
        _historyThread = new Thread(HistoryLoop) { IsBackground = true, Name = "detection record" };
        _historyThread.Start();
    }

    private void HistoryLoop()
    {
        try
        {
            HistoryRound(StartupTidy);
            HistoryRound(() => Watched.EnsureLoaded(_now(), System.Diagnostics.Stopwatch.GetTimestamp()));
            var period = _opt.HistoryPeriod ?? HistoryPeriodDefault;
            while (!_historyStopping)
            {
                _historyWake.Wait(period);
                if (_historyStopping) break;
                HistoryRound(HistoryOnce);
            }
            // A normal end: wait until nothing is being judged (within the limit, less what the writing itself may need), then copy once. No end is put on the record.
            while (Environment.TickCount64 < Volatile.Read(ref _historyStopBy) - HistoryStopWriteMs)
            {
                lock (_state) if (_ringsInFlight == 0) break;
                Thread.Sleep(10);
            }
            if (!_historyAbandoned) HistoryRound(HistoryOnce);
            if (!_historyAbandoned) HistoryRound(() => Watched.Save(_now(), System.Diagnostics.Stopwatch.GetTimestamp()));
        }
        catch (Exception e) { Note("the writer of the detection records stopped: " + e.GetType().Name); }
    }

    // Whatever goes wrong in a round, the writer goes on (an exception out of its thread would end the service).
    private void HistoryRound(Action round)
    {
        try { lock (_historyTick) round(); }
        catch (Exception e)
        {
            if (!_historyNoted) { _historyNoted = true; Note("could not keep the detection record: " + e.GetType().Name + ": " + e.Message); }
        }
    }

    /// <summary>Tests only: forgets the open detection, so that a test sees which path begins one by itself.</summary>
    internal void DropHistoryEpisodeForTest() { lock (_state) _episode = null; }

    /// <summary>Tests only: one round of the writer, now.</summary>
    internal void HistoryTickForTest() => HistoryRound(HistoryOnce);

    private void StartupTidy()
    {
        if (!Directory.Exists(HistoryDir) || LinkedHistory()) return;
        _pruneDue = true;
        HistoryStore.RemoveLeftTemps(HistoryDir);
        PruneHistory(Array.Empty<string?>());
    }

    private bool LinkedHistory()
    {
        if (!HistoryStore.IsLink(HistoryDir)) return false;
        if (!_historyLinkNoted) { _historyLinkNoted = true; Note("the folder of the detection records is a link: nothing is written or removed there"); }
        return true;
    }

    // As AnyWatchNotIdle, without the tests' mark (the writer must not run it).
    private bool AnyWatchBusyForHistory()
    {
        long g0 = _gen.Value;
        foreach (var q in _places) if (q.Watch is { } w && !w.IsIdle) return true;
        return _gen.Value != g0;
    }

    private void HistoryOnce()
    {
        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        DateTimeOffset now = _now();   // before the lock: the clock is never asked under _state
        long asked = System.Diagnostics.Stopwatch.GetTimestamp();
        // The wall time of the start and the name are fixed once, the first time they are made; the other times of the record are counted from it (a clock that is set back cannot put the end before the start).
        void Fix(HistoryEpisode e)
        {
            if (e.WallStart is not null) return;
            var wall = now + TimeSpan.FromSeconds((e.StartTick - asked) / (double)System.Diagnostics.Stopwatch.Frequency);
            e.FileName = HistoryStore.FileNameOf(wall, e.Id);
            e.WallStart = wall;
        }

        HistoryEpisode? ep;
        (HistoryEpisode Episode, long EndTick)[] over;
        bool watched;
        lock (_state) { ep = _episode; over = _over.ToArray(); _over.Clear(); watched = WatchedNow(); }
        // The time of this round was taken before the lock. After a long wait for it, what was seen is not what was true at that time.
        watched &= System.Diagnostics.Stopwatch.GetElapsedTime(before) < WatchedSeenWithin;
        foreach (var (o, end) in over) { Fix(o); KeepEnded(o, o.Copy(o.At(System.Diagnostics.Stopwatch.GetTimestamp()), o.At(end), false, o.RungAt(now, asked))); }   // nobody changes these any more
        HistoryBody? body = null;
        long version = 0, rung = 0;
        bool awaiting = false, ended = false, current = false;
        if (ep is not null)
        {
            Fix(ep);
            lock (_state)
                if (ReferenceEquals(_episode, ep))   // else it ended in between: the next round has it
                {
                    awaiting = _acks.AnyAwaiting;
                    ended = !_disposed && _ringsInFlight == 0 && DetectionOver() && !AnyWatchBusyForHistory();
                    version = ep.Version;
                    rung = ep.RungTick;
                    current = true;
                    var copied = ep.At(System.Diagnostics.Stopwatch.GetTimestamp());   // not before the last thing noted in it
                    if (ended || version != ep.WrittenVersion || awaiting != ep.WrittenAwaiting || rung != ep.WrittenRungTick) body = ep.Copy(copied, ended ? copied : null, awaiting, ep.RungAt(now, asked));
                    if (ended) _episode = null;
                }
        }
        if (ended) { KeepEnded(ep!, body!); body = null; }

        var kept = new HashSet<string?> { ep?.FileName };
        foreach (var last in _endedUnwritten.ToArray())
        {
            kept.Add(last.Name);
            if (!WriteHistory(last.Name, last.Body)) continue;
            _endedUnwritten.Remove(last);
            _pruneDue = true;
        }
        if (body is not null)
        {
            bool first = ep!.WrittenVersion < 0;
            ep.Writing = true;
            bool written = WriteHistory(ep.FileName!, body);
            if (written)
            {
                Volatile.Write(ref ep.WrittenVersion, version); ep.WrittenAwaiting = awaiting; ep.WrittenRungTick = rung;
                if (first) _pruneDue = true;
            }
            ep.Failed = !written;
            ep.Writing = false;
        }
        else if (current) ep!.Failed = false;   // the disk already has what is known
        // after the writing: the ended ones still waiting, the ones given up, and the open one when its last writing failed
        Volatile.Write(ref _unwritten, _endedUnwritten.Count + Volatile.Read(ref _historyLost) + (!ended && ep is { Failed: true } ? 1 : 0));
        PruneHistory(kept);
        Watched.Tick(watched, now, asked);   // after the records: a failure or a slow disk of the watched time does not hold them up
    }

    // Too many: one that never reached the disk goes first (the others have an older version there that would stay without an end).
    private void KeepEnded(HistoryEpisode e, HistoryBody body)
    {
        if (_endedUnwritten.Count >= MaxEndedKept)
        {
            int at = _endedUnwritten.FindIndex(x => !x.OnDisk);
            Interlocked.Increment(ref _historyLost);   // whichever goes, one record stays short of what is known
            if (at < 0 && e.WrittenVersion < 0) return;   // all the others are on the disk, this one is not
            _endedUnwritten.RemoveAt(at < 0 ? 0 : at);
        }
        _endedUnwritten.Add((e.FileName!, body, e.WrittenVersion >= 0));
    }

    private bool WriteHistory(string name, HistoryBody body)
    {
        try
        {
            _opt.BeforeHistoryWrite?.Invoke(Path.Combine(HistoryDir, name));
            if (_historyAbandoned || LinkedHistory()) return false;
            if (!HistoryStore.Save(HistoryDir, name, body, _opt.BeforeHistoryPublish, () => _historyAbandoned)) return false;
            _historyNoted = false;
            return true;
        }
        catch (Exception e)
        {
            if (!_historyNoted) { _historyNoted = true; Note("could not write the detection record: " + e.GetType().Name + ": " + e.Message); }
            return false;
        }
    }

    // keep = the records of this round (the open one, and those that ended: written now or still to be written)
    private void PruneHistory(IReadOnlyCollection<string?> keep)
    {
        if (!_pruneDue || _historyAbandoned || !Directory.Exists(HistoryDir) || LinkedHistory()) return;
        try
        {
            if (HistoryStore.Prune(HistoryDir, _opt.HistoryLimit ?? HistoryLimitDefault, keep)) { _pruneDue = false; _pruneNoted = false; return; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!_pruneNoted) { _pruneNoted = true; Note("old detection records could not be removed (tried again later)"); }
    }

    /// <summary>The last part of Dispose: the writer is woken for one last copy and waited for; past the limit it is given up (it touches the disk no more).</summary>
    private void StopHistory()
    {
        if (_historyThread is not { } t) return;
        Volatile.Write(ref _historyStopBy, Environment.TickCount64 + (long)HistoryStopWait.TotalMilliseconds);
        _historyStopping = true;
        _historyWake.Set();
        if (!t.Join(HistoryStopWait)) _historyAbandoned = true;
    }

    /// <summary>At the start: a ring record that has grown large is set aside (one older file is kept). The lines are not changed; a failure leaves both as they are.</summary>
    private void SetAsideLargeRings()
    {
        try
        {
            var f = new FileInfo(_opt.RingsFile);
            if (f.Exists && f.Length > RingsSetAsideBytes) File.Move(_opt.RingsFile, Path.Combine(_opt.ConfigDir, "rings.1.jsonl"), true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not set the large ring record aside: " + e.Message); }
    }
}
