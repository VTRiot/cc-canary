using CcCanary.Core.Freeze;

namespace CcCanary.Core.Attribution;

/// <summary>
/// B51: the raw values of an ETW event -> the events of the history, with every time put on the <see cref="AttributionClock"/>. The real source (EtwAttributionSource) only wires TraceEvent to this; it is pure over its inputs
/// so a jump of the wall clock can be played in a test (the ETW session itself cannot be run there).
/// </summary>
public sealed class EtwEventMapper
{
    private readonly AttributionClock _clock;
    private readonly Func<int, ProcessIdentity?> _osIdentity;
    private readonly Action<string>? _problem;
    private readonly Func<int, string?> _imagePathOf;
    private int _implausible, _mismatch;

    /// <param name="osIdentity">pid -> the OS's own identity of the process (PID and start time), or null when it cannot be read.</param>
    /// <param name="problem">Told once, the first time a QPC reading does not look like a QPC and the event's own time is used instead.</param>
    public EtwEventMapper(AttributionClock clock, Func<int, ProcessIdentity?> osIdentity, Action<string>? problem = null, Func<int, string?>? imagePathOf = null)
    {
        _clock = clock; _osIdentity = osIdentity; _problem = problem; _imagePathOf = imagePathOf ?? ImagePath.Of;
    }

    // The place of the image, only for a name that is judged by it (AgentRegistry.NeedsPlace), and only for a process whose identity the OS confirmed both before and after the reading.
    private string? PlaceOf(ProcessIdentity id, string? image)
    {
        if (!AgentRegistry.NeedsPlace(image)) return null;
        string? path = _imagePathOf(id.Pid);
        return path is not null && _osIdentity(id.Pid) == id ? path : null;
    }

    /// <summary>How many events had a QPC reading that was not plausible (their time is the event's own time: a jump of the wall clock is not covered for them).</summary>
    public int ImplausibleCount => Volatile.Read(ref _implausible);

    /// <summary>
    /// B51 fix 1 [7] / fix 5: how many births (start events whose QPC was plausible) were NOT given the OS's identity (Unconfirmed: named but never frozen): the samples saw the wall clock move between the birth and its arrival,
    /// or did not reach back to it, or the pair read now was not tight, or the OS's start time for the PID is further from the birth than the tolerance. The Problem line says which. Not counted: a rundown row, a QPC that was not plausible
    /// (that is <see cref="ImplausibleCount"/>), a process the OS cannot read when the samples vouch for the stretch (it ended: normal for a short-lived one).
    /// </summary>
    public int MismatchCount => Volatile.Read(ref _mismatch);

    private void CountMismatch(int pid, AttributionClock.JumpCheck jump, long? osStart, long eventStart)
    {
        // B51 fix 5: the reason is told as it was decided: the samples saw the wall clock move / did not reach back / the pair read now was not tight / the OS's start time is too far from the birth
        string why = jump switch
        {
            AttributionClock.JumpCheck.Moved => "the wall clock moved by more than the tolerance between the birth and its arrival (samples)",
            AttributionClock.JumpCheck.NoSample => "no sample of the wall clock reaches back to the birth",
            AttributionClock.JumpCheck.Untight => "the wall clock and the QPC could not be read together now",
            _ => "the OS's start time for the PID is " + (osStart is long os0 ? (os0 - eventStart) / TimeSpan.TicksPerMillisecond + " ms" : "?") + " from the birth's moment (more than the tolerance)",
        };
        int n = Interlocked.Increment(ref _mismatch);
        // Told when the count is a power of two (1, 2, 4, 8 ...): the count still reaches the notes without a line per birth. PROVISIONAL; review when a real run shows how often it happens.
        if ((n & (n - 1)) == 0)
            _problem?.Invoke("B4: " + n + " birth(s) so far not given the OS's identity (unconfirmed: named but never frozen); last: PID " + pid + ", " + why);
    }

    private bool Usable(long qpc)
    {
        if (_clock.Plausible(qpc)) return true;
        if (Interlocked.Increment(ref _implausible) == 1)
            _problem?.Invoke("an ETW event's QPC reading does not look like this machine's QPC (" + qpc + "); the event's own time is used for such events, and a jump of the wall clock is not covered for them");
        return false;
    }

    /// <summary>
    /// A process start (or a rundown row). Null = nothing to record (a rundown row of a process that cannot be read now).
    /// The OS's start time is the exact identity; the event's moment is only near it, so the OS's reading is taken when it is within <see cref="StopResponder.StartToleranceTicks"/> of the moment on the wall clock as it stands now
    /// (a rundown row: always). Otherwise the identity is made from that moment (the wall time as it stands now, not the session's old pairing). The birth is told to the table on the history's clock (BornAt), not the wall's.
    /// </summary>
    public ProcessBirth? Birth(int pid, int parentPid, string? image, string? commandLine, DateTime eventTime, long qpc, bool rundown)
    {
        var os = _osIdentity(pid);
        if (rundown)
        {
            // A row for a process that was already running: the OS's own start time is the identity (the row's QPC is the rundown moment, not the birth: not read). Its place on the history's clock is that start time moved by the
            // wall clock's offset as it stands now (BornAt; B51 fix 1 [2]): a process that began after the last jump is exact, one that began before a jump is off by the jump.
            if (os is not { } r) return null;   // a process we cannot read now: its start time would be the rundown moment, not its own
            return new ProcessBirth(r, parentPid, image, PlaceOf(r, image), commandLine, _clock.FrameOfWallFileTime(r.StartFileTime), Rundown: true);
        }
        bool usable = Usable(qpc);
        long eventStart = usable ? _clock.WallFileTimeOf(qpc) : eventTime.ToUniversalTime().ToFileTimeUtc();
        // B51 fix 4: when the wall clock may have jumped between the birth and now, the gap between the OS's start time and the converted birth no longer tells the birth interval (a successor born before a jump can come within the tolerance),
        // so the OS's reading is not taken then: the identity is made from the event (named, not frozen). Without a jump the gap is the real interval and only a PID reused inside the tolerance passes (B53, older than B51).
        var jump = usable ? _clock.JumpSince(qpc, StopResponder.StartToleranceTicks) : AttributionClock.JumpCheck.None;
        bool jumped = jump != AttributionClock.JumpCheck.None;
        ProcessIdentity id;
        bool unconfirmed = false;
        if (os is { } o && !jumped && Math.Abs(o.StartFileTime - eventStart) <= StopResponder.StartToleranceTicks) id = o;
        else
        {
            id = new ProcessIdentity(pid, eventStart);
            // B51 fix 5: a stretch the samples cannot vouch for makes the birth unconfirmed whether or not the OS can be read; a gap to the OS's start time does too
            if (usable && (jumped || os is not null)) { unconfirmed = true; CountMismatch(pid, jump, os?.StartFileTime, eventStart); }
        }
        // B51 fix 4: a birth whose OS reading was refused carries Unconfirmed: the check before freezing compares the made-up pair with whoever holds the PID then, and a successor could come within the tolerance of it
        return new ProcessBirth(id, parentPid, image, os == id && !unconfirmed ? PlaceOf(id, image) : null, commandLine, usable ? _clock.FrameOf(qpc) : null, Unconfirmed: unconfirmed);
    }

    public ProcessDeath Death(int pid, DateTime eventTime, long qpc)
    {
        _clock.Sample();   // B51 fix 5: every event received is a chance to see the wall clock move (so a jump is placed close to when it happened)
        return DeathCore(pid, eventTime, qpc);
    }

    private ProcessDeath DeathCore(int pid, DateTime eventTime, long qpc)
        => Usable(qpc) ? new(pid, null, _clock.FrameOf(qpc), OnClock: true) : new(pid, null, new DateTimeOffset(eventTime.ToUniversalTime()));

    public FileOpen File(int pid, string dosPath, DateTime eventTime, long qpc, FileOpKind kind)
    {
        _clock.Sample();   // B51 fix 5: as in Death
        return FileCore(pid, dosPath, eventTime, qpc, kind);
    }

    private FileOpen FileCore(int pid, string dosPath, DateTime eventTime, long qpc, FileOpKind kind)
        => new(pid, null, dosPath, Usable(qpc) ? _clock.FrameOf(qpc) : new DateTimeOffset(eventTime.ToUniversalTime()), kind);
}
