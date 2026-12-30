namespace CcCanary.Core.Attribution;

/// <summary>
/// B51: the one clock the history is ordered on. The wall clock can jump (a time sync moved it back 3408 ms on a real machine); the ETW session's own time (TraceEvent.TimeStamp) is made once from a wall/QPC pairing
/// taken at the session's start and never follows a jump. Comparing the two made a ring's window miss the very requests it should hold, and made a new process look like another one.
/// So both sides are made from the same counter: a ring is stamped from its Stopwatch tick (the QPC the watchers already use), an ETW event from its own QPC (TimeStampQPC), by the same formula over ONE anchor (a wall time and a QPC taken together
/// once, when the clock is made, and never taken again). The wall clock is read again only by <see cref="WallFileTimeOf"/>, to compare a birth with the OS's own start time (that one is a wall time by nature).
/// All three inputs can be replaced by a test (a fake wall clock that jumps).
/// </summary>
public sealed class AttributionClock
{
    /// <summary>The one clock of the service (one anchor: events keep one order across a session being made again).</summary>
    public static AttributionClock Process { get; } = new();

    /// <summary>
    /// How far from "now" a QPC reading may be to be taken as a QPC at all: up to this far in the past (a reader that fell far behind), up to a second ahead. PROVISIONAL.
    /// Basis: the measuring tool puts the delivery delay's upper bound at 2 s (Round5Tests); a day is "a backlog that is certainly the limit". Review when: a real run has the distribution of (arrival QPC - event QPC).
    /// </summary>
    public static readonly TimeSpan PlausiblePast = TimeSpan.FromDays(1), PlausibleFuture = TimeSpan.FromSeconds(1);

    private readonly Func<long> _qpc;
    private readonly Func<DateTimeOffset> _wall;
    private readonly DateTimeOffset _anchorWall;
    private readonly long _anchorQpc;

    public long Frequency { get; }

    public AttributionClock(Func<long>? qpc = null, long? frequency = null, Func<DateTimeOffset>? wall = null)
    {
        _qpc = qpc ?? System.Diagnostics.Stopwatch.GetTimestamp;
        Frequency = frequency ?? System.Diagnostics.Stopwatch.Frequency;
        if (Frequency <= 0) throw new ArgumentOutOfRangeException(nameof(frequency));
        _wall = wall ?? (() => DateTimeOffset.UtcNow);
        var (aw, aq, _) = ReadPairAt(_qpc, _wall, Frequency);
        _anchorWall = aw.ToUniversalTime();
        _anchorQpc = aq;
        lock (_sampleGate) AddSampleLocked(_anchorQpc, 0);   // B51 fix 4: the anchor is the first sample (offset 0 by definition)
    }

    public long QpcNow => _qpc();

    /// <summary>
    /// B51 fix 5: the wall clock and the QPC read as one pair: QPC, wall, QPC, kept only when the two QPC readings are within 1 ms (the thread was not held up between them); the pair's QPC is the middle.
    /// Tried 3 times; when no try is tight, Tight is false (a caller that decides on it takes the safe side). PROVISIONAL: 1 ms and 3 tries. Review when: a real run reports pairs that were not tight.
    /// </summary>
    private static (DateTimeOffset Wall, long Q, bool Tight) ReadPairAt(Func<long> qpc, Func<DateTimeOffset> wall, long frequency)
    {
        long limit = frequency / 1000;
        (DateTimeOffset, long, bool) last = default;
        for (int i = 0; i < 3; i++)
        {
            long q1 = qpc(); var w = wall(); long q2 = qpc();
            last = (w, q1 + (q2 - q1) / 2, q2 - q1 <= limit);
            if (last.Item3) return last;
        }
        return last;
    }

    private (DateTimeOffset Wall, long Q, bool Tight) ReadPair() => ReadPairAt(_qpc, _wall, Frequency);


    private TimeSpan Span(long qpcDelta) => TimeSpan.FromTicks((long)((Int128)qpcDelta * TimeSpan.TicksPerSecond / Frequency));

    /// <summary>A QPC reading on the history's clock (UTC). Does not read the wall clock.</summary>
    public DateTimeOffset FrameOf(long qpc) => _anchorWall + Span(qpc - _anchorQpc);

    /// <summary>Now on the history's clock.</summary>
    public DateTimeOffset FrameNow => FrameOf(_qpc());

    /// <summary>
    /// A QPC reading as a WALL time (FILETIME) as the wall clock stands now: wall now minus the time since the reading. Read again every time (no anchor): the OS stamps a process's start with the wall clock,
    /// so a birth is compared with it on the wall clock as it is now. A birth that happened before a jump and is told after it comes out off by the jump (the caller then does not trust the OS's reading as the same process: B51 B4).
    /// </summary>
    public long WallFileTimeOf(long qpc)
    {
        var (wall, q, _) = ReadPair();
        return wall.UtcDateTime.ToFileTimeUtc() - Span(q - qpc).Ticks;
    }

    /// <summary>
    /// B51 fix 1: a WALL time (FILETIME, e.g. the OS's start time of a process) on the history's clock, as the wall clock stands now: the history's now minus how long ago that wall time was by the wall clock. Read again every time.
    /// Exact when the wall clock has not jumped since the wall time was stamped (the frame of a process born after the last jump); off by the jump for one stamped before a jump (a rundown row of a process that was running before it).
    /// </summary>
    public DateTimeOffset FrameOfWallFileTime(long fileTime)
    {
        var (wall, q, _) = ReadPair();
        return FrameOf(q) - (wall.ToUniversalTime() - DateTimeOffset.FromFileTime(fileTime));
    }

    // B51 fix 4: samples of (QPC, wall - history's clock) so that "did the wall clock jump between this QPC and now" can be answered. A sample is kept when 100 ms of QPC passed since the last kept one or the offset moved by more than 1 ms
    // (so a burst of events does not push the older samples out); the real source also samples about every SessionSupervisor.LossPollMs. PROVISIONAL sizes: 1024 samples (at least about 100 s back), 100 ms, 1 ms.
    // Review when: a real run shows births told later than the samples reach back (they are then not given the OS's identity: named, not frozen).
    private const int SampleMax = 1024;
    private readonly object _sampleGate = new();
    private readonly (long Q, long Off)[] _samples = new (long, long)[SampleMax];
    private int _sampleHead, _sampleCount;

    private long OffsetTicks(DateTimeOffset wall, long q) => (wall.ToUniversalTime() - FrameOf(q)).Ticks;

    private void AddSampleLocked(long q, long off)
    {
        if (_sampleCount > 0)
        {
            var last = _samples[(_sampleHead - 1 + SampleMax) % SampleMax];
            if (q < last.Q) return;   // an older reading than the last kept (another thread): the order is kept by QPC
            bool spaced = Span(q - last.Q) >= TimeSpan.FromMilliseconds(100);
            bool moved = Math.Abs(off - last.Off) > TimeSpan.TicksPerMillisecond;
            if (!spaced && !moved) return;
        }
        _samples[_sampleHead] = (q, off);
        _sampleHead = (_sampleHead + 1) % SampleMax;
        if (_sampleCount < SampleMax) _sampleCount++;
    }

    /// <summary>B51 fix 4: reads the wall clock and the QPC once and keeps the pair as a sample (see the fields). The real source calls it on its watching tick.</summary>
    public void Sample()
    {
        var (wall, q, tight) = ReadPair();
        if (!tight) return;   // a pair that was not read together is not kept (it would look like a move of the offset)
        lock (_sampleGate) AddSampleLocked(q, OffsetTicks(wall, q));
    }

    /// <summary>B51 fix 5: what the samples say about the wall clock between a QPC reading and now.</summary>
    public enum JumpCheck { None, Moved, NoSample, Untight }

    /// <summary>
    /// B51 fix 4/5: whether the wall clock may have jumped between the QPC reading &lt;paramref name="qpc"/&gt; and now: from the last kept sample at or before that reading to now (the reading made now included), the offset between the wall clock and
    /// the history's clock spans more than &lt;paramref name="tolerance"/&gt; (the largest minus the smallest: a move up and a move down are added, fix 5) = Moved. NoSample = no kept sample reaches back to that reading.
    /// Untight = the reading made now was not a tight pair. Only None lets a caller trust the wall clock across the stretch. A jump up to one sample spacing BEFORE the reading is also told as Moved (the samples cannot place it closer;
    /// the source samples on every event it receives and on its 200 ms tick, so that stretch is short).
    /// </summary>
    public JumpCheck JumpSince(long qpc, long tolerance)
    {
        var (wall, q, tight) = ReadPair();
        if (!tight) return JumpCheck.Untight;
        long nowOff = OffsetTicks(wall, q);
        lock (_sampleGate)
        {
            AddSampleLocked(q, nowOff);
            int from = -1;
            for (int k = 0; k < _sampleCount; k++)
            {
                int idx = (_sampleHead - 1 - k + 2 * SampleMax) % SampleMax;
                if (_samples[idx].Q <= qpc) { from = k; break; }
            }
            if (from < 0) return JumpCheck.NoSample;
            long min = nowOff, max = nowOff;
            for (int k = 0; k <= from; k++)
            {
                long off = _samples[(_sampleHead - 1 - k + 2 * SampleMax) % SampleMax].Off;
                if (off < min) min = off;
                if (off > max) max = off;
            }
            return max - min > tolerance ? JumpCheck.Moved : JumpCheck.None;
        }
    }

    /// <summary>B51 fix 4: true unless &lt;see cref="JumpSince"/&gt; says None.</summary>
    public bool MayHaveJumpedSince(long qpc, long tolerance) => JumpSince(qpc, tolerance) != JumpCheck.None;

    /// <summary>The reading can be a QPC of this machine (not in the future, not older than <see cref="PlausiblePast"/>). A source whose readings fail this falls back to its own time and says so.</summary>
    public bool Plausible(long qpc)
    {
        long now = _qpc();
        // Int128: a day of ticks times a GHz-class counter frequency does not fit in a long.
        Int128 future = (Int128)PlausibleFuture.Ticks * Frequency / TimeSpan.TicksPerSecond, past = (Int128)PlausiblePast.Ticks * Frequency / TimeSpan.TicksPerSecond;
        return (Int128)qpc <= (Int128)now + future && (Int128)qpc >= (Int128)now - past;
    }
}
