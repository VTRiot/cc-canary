namespace CcCanary.Core.Attribution;

/// <summary>What the supervisor needs from the real session (ETW). Tests give their own.</summary>
public interface ISessionHost
{
    /// <summary>The number of events the OS dropped in the current session so far (cumulative, from 0 at each session start). null = cannot be read now.</summary>
    long? ReadEventsLost();
    /// <summary>Why the session's reader ended while nobody asked it to stop; null = still reading.</summary>
    string? ReaderEndedWhy();
    /// <summary>Lets the ended session go. Must not throw (or the supervisor ignores it).</summary>
    void Teardown();
    /// <summary>Makes a new session. Throws when it cannot.</summary>
    void Restart();
}

/// <summary>
/// Watches the source's session so a hole in the record is never taken for "nobody did it".
/// Each Tick (the real source calls it about every LossPollMs): (1) the dropped-event count went up since the last good reading -> the stretch
/// since the last good reading (widened by Margin on both sides) is reported as lost; (2) the reader ended -> the stretch from the last good reading until the new session runs is
/// reported as lost (it grows with every Tick while down), a restart is tried every RetryInterval, at most MaxRestarts times in a row; when that is used up the loss is open-ended (To = MaxValue).
/// A session that ran HealthyAfter before it ended does not count the earlier tries. No clock reads of its own: the time is given. All numbers are PROVISIONAL (see the report).
/// </summary>
public sealed class SessionSupervisor
{
    /// <summary>How often the real source calls Tick (ms). PROVISIONAL: the OS's count is cumulative, so a coarser poll only widens the reported stretch.</summary>
    public const int LossPollMs = 200;
    /// <summary>Added before and after a stretch: the count may move a moment before we read it, and event times and our clock are not the same clock. PROVISIONAL.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(500);
    /// <summary>Wait between tries to make a new session. PROVISIONAL.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);
    /// <summary>Tries in a row before giving up (then the record is missing for good until the service restarts). PROVISIONAL.</summary>
    public const int MaxRestarts = 5;
    /// <summary>A session that ran this long before ending resets the count of tries. PROVISIONAL.</summary>
    public static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(60);

    private enum Phase { Running, Down, GaveUp }

    private readonly ISessionHost _host;
    private readonly Action<LostInterval> _lost;
    private readonly Action<string> _problem;
    private Phase _phase = Phase.Running;
    private long _lastLost;
    private DateTimeOffset _lastGood, _startedAt, _downFrom, _retryAt;
    private int _restarts;
    private bool _lossActive, _readFailNoted;

    public SessionSupervisor(ISessionHost host, Action<LostInterval> lost, Action<string> problem, DateTimeOffset now)
    {
        _host = host; _lost = lost; _problem = problem;
        SessionStarted(now);
    }

    public bool GaveUp => _phase == Phase.GaveUp;

    private void SessionStarted(DateTimeOffset now) { _lastLost = 0; _lastGood = _startedAt = now; _lossActive = false; _readFailNoted = false; }

    public void Tick(DateTimeOffset now)
    {
        switch (_phase)
        {
            case Phase.Running:
                if (_host.ReaderEndedWhy() is { } why) { EnterDown(now, why); return; }
                long? n = _host.ReadEventsLost();
                if (n is null)
                {
                    if (!_readFailNoted) { _readFailNoted = true; _problem("the number of dropped events cannot be read; losses are not seen until it can"); }
                    return;   // _lastGood stays: the unread stretch is included in the next report
                }
                _readFailNoted = false;
                if (n.Value > _lastLost)
                {
                    _lost(new LostInterval(_lastGood - Margin, now + Margin));
                    if (!_lossActive) _problem("the OS dropped " + (n.Value - _lastLost) + " event(s) (" + n.Value + " in this session); rings in this stretch are not attributed");
                    _lossActive = true;
                    _lastLost = n.Value;
                }
                else _lossActive = false;
                _lastGood = now;
                return;

            case Phase.Down:
                _lost(new LostInterval(_downFrom, now + Margin));
                if (now < _retryAt) return;
                try { _host.Restart(); }
                catch (Exception e)
                {
                    _problem("making a new session failed: " + e.GetType().Name + ": " + e.Message);
                    ScheduleRetry(now);
                    return;
                }
                _phase = Phase.Running;
                SessionStarted(now);
                _problem("a new session runs; the stretch while it was down stays not attributed");
                return;
        }
    }

    private void EnterDown(DateTimeOffset now, string why)
    {
        _problem("the session's reader ended: " + why);
        try { _host.Teardown(); } catch (Exception) { /* the old session is gone either way */ }
        if (now - _startedAt >= HealthyAfter) _restarts = 0;
        _downFrom = _lastGood - Margin;
        _phase = Phase.Down;
        _lost(new LostInterval(_downFrom, now + Margin));
        ScheduleRetry(now);
    }

    private void ScheduleRetry(DateTimeOffset now)
    {
        if (_restarts >= MaxRestarts)
        {
            _phase = Phase.GaveUp;
            _lost(new LostInterval(_downFrom, DateTimeOffset.MaxValue));
            _problem("gave up making a new session after " + MaxRestarts + " tries; nothing is recorded now and rings are not attributed");
            return;
        }
        _restarts++;
        _retryAt = now + RetryInterval;
    }
}
