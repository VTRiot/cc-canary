using CcCanary.Core.Freeze;

namespace CcCanary.Core.Attribution;

/// <summary>
/// A process was born (ETW Kernel-Process start, or a rundown row for one that was already running). ImagePath / CommandLine may be unknown.
/// BornAt (B51) = when, on the clock the requests' Time is made on (AttributionClock): the process table orders lives against requests with it, while Identity.StartFileTime stays the OS's own value (the wall clock may jump).
/// Null = not told (a test, or a source whose QPC was not plausible): the identity's start time is used as the birth.
/// Rundown (B51 fix 1) = a row of the start-up / session-made-again rundown (the process was already running), not the start event itself: its BornAt is the OS's start time moved onto the history's clock as the wall clock stands now (a jump of the wall clock between the real birth and
/// now moves it by the jump), so it never replaces the BornAt a start event gave for the same process.
/// </summary>
/// <remarks>Unconfirmed (B51 fix 4): the source did not take the OS's reading as this process (the wall clock may have jumped between the birth and when it was told, or the OS gave another start time): the identity is made from the event. Such a process is named but never frozen.</remarks>
public sealed record ProcessBirth(ProcessIdentity Identity, int ParentPid, string? ImageName, string? ImagePath, string? CommandLine, DateTimeOffset? BornAt = null, bool Rundown = false, bool Unconfirmed = false);

/// <summary>
/// A process ended. StartFileTime null = the source did not say which one: the latest record of that PID that is still alive is meant.
/// OnClock (B51 fix 1) = Time is on the history's clock (AttributionClock): only such an end moves the process table's own "now" for the retention (the default, false, keeps the old behaviour: the time is whatever the source's clock was).
/// </summary>
public sealed record ProcessDeath(int Pid, long? StartFileTime, DateTimeOffset Time, bool OnClock = false);

public enum FileOpKind { Create, CreateDeleteOnClose, Delete, Rename, SetInfo, Write }

/// <summary>
/// A request on a file (ETW FileIo). StartFileTime null = the source only knows the PID; the process table says which process held that PID at Time.
/// DesiredAccess = the access mask of a Create when the source can tell (the kernel file-IO provider cannot: null).
/// </summary>
public sealed record FileOpen(int Pid, long? StartFileTime, string Path, DateTimeOffset Time, FileOpKind Kind, uint? DesiredAccess = null);

/// <summary>
/// A stretch of time in which the source may have missed requests (the OS dropped events, or the session was down). To = DateTimeOffset.MaxValue: still missing, no end.
/// Times are the same clock as the requests' Time (UTC wall time).
/// </summary>
public readonly record struct LostInterval(DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// The door the history of processes and file requests comes through. The real one (ETW, SYSTEM only) lives in the service; tests use their own.
/// Events may be raised on any thread.
/// </summary>
public interface IAttributionSource : IDisposable
{
    event Action<ProcessBirth>? Born;
    event Action<ProcessDeath>? Died;
    event Action<FileOpen>? Opened;
    /// <summary>The source may have missed requests in this stretch (AttributionBook.AddLoss). A real source raises it from a thread of its own.</summary>
    event Action<LostInterval>? Lost;
    /// <summary>The source had trouble (the session stopped, a restart failed, events were dropped). For the service's notes; never an exception from the source's thread.</summary>
    event Action<string>? Problem;
    /// <summary>
    /// N4 fix 2 (design D2: "ETW が動かない"): why the flow is not being read NOW (the reader ended, the session is gone and not yet made again), or null while it runs. Read by the owner when it answers a ring: a ring answered while this is
    /// not null is a detection whose owner is not known, whatever the record still says. Null for a source that cannot tell (the default).
    /// </summary>
    string? EndedWhy => null;
    /// <summary>B95: who can say that a lock break was a write of a decoy's permissions or owner, or null for a source that cannot (the default: such a break rings).</summary>
    Watch.IPermissionCheck? PermissionCheck => null;
    /// <summary>
    /// B51: the time on the clock this source stamps its events with (and the lost stretches) for a moment given as Stopwatch.GetTimestamp ticks, or null when the source has no clock of its own (the engine then uses the wall clock).
    /// The ring is asked about on this clock so that a jump of the wall clock cannot pull the requests out of the window.
    /// </summary>
    DateTimeOffset? AttributionTimeOf(long stopwatchTicks) => null;
    /// <summary>Starts the flow. Throws when the source cannot run (for ETW: not administrator).</summary>
    void Start();
    void Stop();
}
