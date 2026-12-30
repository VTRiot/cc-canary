using System.Diagnostics;
using System.Text.Json;

namespace CcCanary.Service;

/// <summary>What the history answer takes: replaced as a whole, never changed. From = the start (UTC) of the first slot (null = nothing kept yet).</summary>
internal sealed record WatchedSnapshot(DateTimeOffset? From, byte[] Minutes);

/// <summary>
/// 1.4: how long, in each 15 minute slot, the service judged that it was watching every guarded place. Kept in history\watched.json (seconds).
/// Every member but Snapshot belongs to the writer of the detection records.
/// </summary>
internal sealed class WatchedTime
{
    public const string FileName = "watched.json", AsideName = "watched.1.json";
    private const long SlotTicks = 15 * TimeSpan.TicksPerMinute;
    private const int SlotSeconds = 900, MaxSlots = 35 * 96;                       // PROVISIONAL (仮置き): 35 days
    private const double MaxGapSeconds = 10, MaxClockDifferenceSeconds = 2;        // PROVISIONAL (仮置き)
    private const int SaveSeconds = 300, PublishSeconds = 60;                      // PROVISIONAL (仮置き)
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // UpTo = the latest moment already counted (null in a file without it: the end of its last slot is taken).
    private sealed record Body(int Format, DateTimeOffset? From, double[] Seconds, DateTimeOffset? UpTo = null);

    private readonly string _dir;
    private readonly Action<string> _note;
    private readonly Func<bool> _abandoned;
    private readonly SortedDictionary<long, double> _slots = new();   // slot number (UTC ticks / 15 min) to seconds
    private bool _loaded, _loadNoted, _saveNoted, _was, _wasWatched;
    private DateTimeOffset _wasWall;
    private long _wasStamp, _savedStamp, _publishedStamp;
    private long _upTo;   // UTC ticks: what lies before it was counted or passed over, and is never counted again (a clock put back runs through the same time twice)
    private volatile WatchedSnapshot? _snapshot;

    public WatchedTime(string dir, Action<string> note, Func<bool>? abandoned = null)
    {
        _dir = dir;
        _note = note;
        _abandoned = abandoned ?? (() => false);
    }

    /// <summary>null = the watched time cannot be used (not read yet, or it cannot be read). Read by any thread.</summary>
    public WatchedSnapshot? Snapshot => _snapshot;

    private string Path_ => Path.Combine(_dir, FileName);

    private bool Linked() => IsLinkEntry(_dir) || IsLinkEntry(Path_);

    private static bool IsLinkEntry(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    /// <summary>One round of the writer. watched = what it saw in this round; wall and stamp (Stopwatch) were taken together.</summary>
    public void Tick(bool watched, DateTimeOffset wall, long stamp)
    {
        if (!EnsureLoaded(wall, stamp)) { _was = false; return; }
        if (_was && _wasWatched && watched)
        {
            double elapsed = (stamp - _wasStamp) / (double)Stopwatch.Frequency;
            // a sleep, a stop or a change of the clock: that round adds nothing
            if (elapsed > 0 && elapsed <= MaxGapSeconds && Math.Abs((wall - _wasWall).TotalSeconds - elapsed) <= MaxClockDifferenceSeconds) Add(wall, elapsed);
        }
        _was = true;
        _wasWatched = watched;
        _wasWall = wall;
        _wasStamp = stamp;
        if (Seconds(stamp, _publishedStamp) >= PublishSeconds) Publish(wall, stamp);
        if (Seconds(stamp, _savedStamp) >= SaveSeconds) Save(wall, stamp);
    }

    private static double Seconds(long now, long then) => (now - then) / (double)Stopwatch.Frequency;

    // backwards from the wall time, a part for each slot it crosses
    private void Add(DateTimeOffset wall, double seconds)
    {
        long end = wall.UtcTicks;
        seconds = Math.Min(seconds, (end - _upTo) / (double)TimeSpan.TicksPerSecond);
        if (seconds <= 0) return;
        _upTo = end;
        while (seconds > 0.0000001)
        {
            long slot = (end - 1) / SlotTicks;
            double part = Math.Min(seconds, (end - slot * SlotTicks) / (double)TimeSpan.TicksPerSecond);
            _slots[slot] = Math.Min(SlotSeconds, _slots.GetValueOrDefault(slot) + part);
            seconds -= part;
            end = slot * SlotTicks;
        }
    }

    // Older than 35 days goes; a slot later than now was written under a clock that was ahead, and goes too (it would be counted as watched before its time).
    private void Trim(DateTimeOffset wall)
    {
        long now = wall.UtcTicks / SlotTicks;
        foreach (long k in _slots.Keys.Where(k => k <= now - MaxSlots || k > now).ToArray()) _slots.Remove(k);
        _upTo = Math.Min(_upTo, (now + 1) * SlotTicks);   // nothing later than this slot is kept, so nothing later can be counted twice
    }

    internal void Publish(DateTimeOffset wall, long stamp)
    {
        _publishedStamp = stamp;
        if (!_loaded) return;
        Trim(wall);
        var (from, seconds) = Flat();
        _snapshot = new WatchedSnapshot(from, seconds.Select(s => (byte)Math.Min(15, (int)Math.Ceiling(s / 60.0))).ToArray());
    }

    private (DateTimeOffset? From, double[] Seconds) Flat()
    {
        if (_slots.Count == 0) return (null, Array.Empty<double>());
        long first = _slots.Keys.First(), last = _slots.Keys.Last();
        var all = new double[last - first + 1];
        foreach (var (k, v) in _slots) all[k - first] = v;
        return (new DateTimeOffset(first * SlotTicks, TimeSpan.Zero), all);
    }

    internal bool EnsureLoaded(DateTimeOffset wall, long stamp)
    {
        if (_loaded) return true;
        try
        {
            if (Linked()) return false;   // the writer of the records says that once
            Body? body = null;
            byte[]? bytes = null;
            try
            {
                using var fs = new FileStream(Path_, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length <= HistoryReading.MaxFileBytes) { bytes = new byte[(int)fs.Length]; fs.ReadExactly(bytes); }
                else bytes = Array.Empty<byte>();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            if (bytes is not null)
            {
                try { body = JsonSerializer.Deserialize<Body>(bytes, Json); }
                catch (JsonException) { }
                if (body is not { Format: 1, Seconds.Length: <= MaxSlots } || (body.Seconds.Length > 0 && body.From is null)
                    || body.From is { } f && f.UtcTicks % SlotTicks != 0 || body.Seconds.Any(s => !(s >= 0 && s <= SlotSeconds)))
                {
                    File.Move(Path_, Path.Combine(_dir, AsideName), true);
                    _note("the record of the watched time was not readable: kept as " + AsideName + " and started anew");
                }
                else
                {
                    for (int i = 0; i < body.Seconds.Length; i++)
                        if (body.Seconds[i] > 0) _slots[body.From!.Value.UtcTicks / SlotTicks + i] = body.Seconds[i];
                    if (_slots.Count > 0)
                    {
                        long last = _slots.Keys.Last();
                        _upTo = body.UpTo is { } u && u.UtcTicks >= last * SlotTicks + (long)(_slots[last] * TimeSpan.TicksPerSecond) - TimeSpan.TicksPerMillisecond ? u.UtcTicks : (last + 1) * SlotTicks;
                    }
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return Unusable("could not be read: " + e.GetType().Name); }
        _loaded = true;
        _savedStamp = stamp;
        Publish(wall, stamp);
        return true;
    }

    private bool Unusable(string why)
    {
        if (!_loadNoted) { _loadNoted = true; _note("the record of the watched time " + why + " (tried again later)"); }
        return false;
    }

    /// <summary>A temporary file, then put in place. A failure is noted once and tried again in the next period.</summary>
    public void Save(DateTimeOffset wall, long stamp)
    {
        _savedStamp = stamp;
        if (!_loaded || _abandoned()) return;
        try
        {
            if (Linked()) return;
            Trim(wall);
            if (_slots.Count == 0 && !File.Exists(Path_)) return;   // nothing was ever watched: no file, no folder
            var (from, seconds) = Flat();
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Body(1, from, seconds.Select(s => Math.Round(s, 3)).ToArray(), _upTo == 0 ? null : new DateTimeOffset(_upTo, TimeSpan.Zero)), Json);
            Directory.CreateDirectory(_dir);
            string temp = Path_ + ".tmp";
            if (IsLinkEntry(temp)) return;
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            if (_abandoned()) return;
            File.Move(temp, Path_, true);
            _saveNoted = false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!_saveNoted) { _saveNoted = true; _note("could not write the record of the watched time: " + e.GetType().Name); }
        }
    }
}
