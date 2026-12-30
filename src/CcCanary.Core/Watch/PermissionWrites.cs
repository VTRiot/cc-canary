using System.Diagnostics;

namespace CcCanary.Core.Watch;

/// <summary>Answers "was this lock break a write of the decoy's permissions or owner?". The answer is given exactly once, either on the caller's thread (known at once) or later on a pool thread.</summary>
public interface IPermissionCheck
{
    /// <param name="path">The decoy (full path).</param>
    /// <param name="brokeAt">Stopwatch ticks of the break.</param>
    /// <param name="answer">True = Windows recorded a permission / owner write of this decoy at that moment. False = it did not say so in time (the break is then a ring).</param>
    void Ask(string path, long brokeAt, Action<bool> answer);
}

/// <summary>
/// B95: the permission writes (Kernel-File event 31) that were heard, kept for a short time, and the lock breaks waiting for one. Nothing here waits on a thread: an answer comes when the record arrives or by a timer.
/// Closed (the start, and after the reading of the record ended) = every question is answered false at once. One record answers one break only.
/// </summary>
public sealed class PermissionWrites : IPermissionCheck, IDisposable
{
    /// <summary>A record counts for a break when it is stamped between this long before the break ... (measured: 0.1 to 24 ms before; docs/03 section 24).</summary>
    public const int BeforeBreakMs = 100;
    /// <summary>... and this long after it.</summary>
    public const int AfterBreakMs = 20;
    /// <summary>PROVISIONAL (仮置き): how long after its break a question waits for the record: half of the 1 s the lock has beyond the deadline. Measured: 320/320 within 127 ms. Review when: a real run shows a late record.</summary>
    public const int WaitMs = 500;
    /// <summary>How often the record is asked to hand over its buffers while a break waits (the measured way).</summary>
    public const int FlushEveryMs = 50;
    /// <summary>PROVISIONAL (仮置き): how long an unused record is kept, and how many at most (beyond: the oldest is forgotten = that break rings).</summary>
    private const int KeepMs = 2000, MaxRecords = 4096;
    /// <summary>Tests only: another wait, so that a test does not depend on how fast the machine is just then.</summary>
    internal int WaitLimitMs { get; init; } = WaitMs;

    private sealed class Pending
    {
        public required string Path;
        public required long BrokeAt;
        public required Action<bool> Answer;
        public Timer? Timer;
    }

    private readonly object _gate = new();
    private readonly LinkedList<(string Path, long Ts, object Record)> _records = new();   // one Record object per event: its paths (a volume mounted twice) are used up together
    private readonly List<Pending> _pending = new();
    private readonly Action _flush;
    private readonly AutoResetEvent _asked = new(false);
    private Thread? _flusher;
    private bool _open, _disposed;

    /// <param name="flush">Asks the source of the records to hand over what it holds. Called on a thread of this object only, while a break waits; what it throws is ignored.</param>
    public PermissionWrites(Action flush) => _flush = flush;

    /// <summary>The records are being heard from now on.</summary>
    public void Open() { lock (_gate) if (!_disposed) _open = true; }

    /// <summary>The records are not being heard: what was kept is thrown away, and every waiting break is answered false.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _open = false;
            _records.Clear();
            foreach (var p in _pending) Deliver(p, false);
            _pending.Clear();
        }
    }

    /// <summary>A permission or owner write was recorded on a decoy. paths = the names the one file has; ts = the event's own QPC.</summary>
    public void Noted(IReadOnlyList<string> paths, long ts)
    {
        lock (_gate)
        {
            if (!_open) return;
            int best = -1;
            for (int i = 0; i < _pending.Count; i++)
            {
                var p = _pending[i];
                if (InWindow(ts, p.BrokeAt) && Has(paths, p.Path) && (best < 0 || p.BrokeAt < _pending[best].BrokeAt)) best = i;
            }
            if (best >= 0)
            {
                var p = _pending[best];
                _pending.RemoveAt(best);
                Deliver(p, true);
                return;
            }
            var record = new object();
            foreach (var path in paths) _records.AddLast((path, ts, record));
            long old = Stopwatch.GetTimestamp() - Ticks(KeepMs);
            while (_records.First is { } first && (_records.Count > MaxRecords || first.Value.Ts < old)) _records.RemoveFirst();
        }
    }

    public void Ask(string path, long brokeAt, Action<bool> answer)
    {
        bool now;
        lock (_gate)
        {
            var left = TimeSpan.FromMilliseconds(WaitLimitMs) - Stopwatch.GetElapsedTime(brokeAt);
            if (!_open || left <= TimeSpan.Zero) now = false;
            else if (Take(path, brokeAt)) now = true;
            else
            {
                var p = new Pending { Path = path, BrokeAt = brokeAt, Answer = answer };
                _pending.Add(p);
                p.Timer = new Timer(_ => Expire(p), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                p.Timer.Change(left, Timeout.InfiniteTimeSpan);
                if (_flusher is null) { _flusher = new Thread(FlushLoop) { IsBackground = true, Name = "CcCanary permission record flush" }; _flusher.Start(); }
                _asked.Set();
                return;
            }
        }
        answer(now);   // outside the gate: a false answer is a ring, and the ring is answered on this thread
    }

    private bool Take(string path, long brokeAt)   // under _gate
    {
        for (var n = _records.First; n is not null; n = n.Next)
        {
            if (!InWindow(n.Value.Ts, brokeAt) || !string.Equals(n.Value.Path, path, StringComparison.OrdinalIgnoreCase)) continue;
            object record = n.Value.Record;
            for (var m = _records.First; m is not null;)
            {
                var next = m.Next;
                if (ReferenceEquals(m.Value.Record, record)) _records.Remove(m);
                m = next;
            }
            return true;
        }
        return false;
    }

    private void Expire(Pending p)
    {
        lock (_gate) if (!_pending.Remove(p)) return;
        p.Timer?.Dispose();
        p.Answer(false);   // on this thread (the timer's own pool thread) and outside the gate: a ring must not wait for a second work item
    }

    // Each answer has a work item of its own: a false one runs the whole handling of a ring, which must not hold up the reader of the record, the timers or another answer.
    private static void Deliver(Pending p, bool yes)
    {
        p.Timer?.Dispose();
        ThreadPool.QueueUserWorkItem(_ => p.Answer(yes));
    }

    private void FlushLoop()
    {
        while (true)
        {
            bool waiting;
            lock (_gate) { if (_disposed) return; waiting = _pending.Count > 0; }
            if (waiting) { try { _flush(); } catch (Exception e) when (e is not OutOfMemoryException) { } }
            _asked.WaitOne(waiting ? FlushEveryMs : Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            t = _flusher;
        }
        Close();
        _asked.Set();
        t?.Join(1000);
    }

    private static bool Has(IReadOnlyList<string> paths, string path)
    {
        foreach (var p in paths) if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static long Ticks(int ms) => ms * Stopwatch.Frequency / 1000;

    private static bool InWindow(long ts, long brokeAt) => ts >= brokeAt - Ticks(BeforeBreakMs) && ts <= brokeAt + Ticks(AfterBreakMs);
}
