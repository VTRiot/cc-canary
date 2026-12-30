namespace CcCanary.Core.Ipc;

// 1.4: what the status pipe says about the past (request kind IpcProtocol.ReadHistoryKind). Only times, places, verdicts (with the program's file name), counts of how it ended, and the watched time.
// No record id, no chain, no name / PID / start time / role / command line of an opponent, no decoy name, no file name.

public sealed record HistoryVerdictInfo(string Kind, string? Name);

/// <summary>How the opponents of one detection ended, each counted once. NotFrozenYet / FrozenYet = no result yet. NoBreakdown = a result this version does not know, and the ones left out of the record.</summary>
public sealed record HistoryOutcomes(int Terminated, int Unfrozen, int Gone, int LeftRunning, int FrozenYet, int NotFrozenYet, int NoBreakdown);

public sealed record HistoryItem(
    DateTimeOffset At, bool Resumed, DateTimeOffset SavedAt, DateTimeOffset? EndedAt,
    IReadOnlyList<string> Places, int PlacesTotal,
    IReadOnlyList<HistoryVerdictInfo> Verdicts, int VerdictsTotal,
    HistoryOutcomes Outcomes, bool AwaitingAck,
    DateTimeOffset? LastRungAt = null);   // the last time a decoy rang or a file was deleted for it; null = not said (an older record or service, or nothing since a restart)

/// <summary>
/// Ok=false: could not be read now. NotShown: records that were not put in (size, or older than the newest ones opened). Unreadable: records opened and not readable.
/// WatchedMinutes: one byte (0-15) for each 15 minute slot from WatchedFrom (UTC); null = the watched time cannot be used; empty = nothing kept yet.
/// Unwritten: detections whose record could not be written (as they stand) since the service started; an older service does not say it (0).
/// </summary>
public sealed record HistoryResponse(
    int Format, bool Ok, IReadOnlyList<HistoryItem> Items, int NotShown, int Unreadable,
    DateTimeOffset? WatchedFrom, byte[]? WatchedMinutes, DateTimeOffset AnsweredAt, int Unwritten = 0)
{
    public const int CurrentFormat = 1;
    public static HistoryResponse Failed(DateTimeOffset now) => new(CurrentFormat, false, Array.Empty<HistoryItem>(), 0, 0, null, null, now);
}

public enum HistorySupport { Supported, TooOld, VersionUnreadable }

public static class HistoryVersions
{
    private static readonly Version First = new(1, 4, 0);

    /// <summary>Asked of the version in the status answer before the history is asked for.</summary>
    public static HistorySupport Of(string? serviceVersion) =>
        !Version.TryParse(serviceVersion, out var v) ? HistorySupport.VersionUnreadable : v < First ? HistorySupport.TooOld : HistorySupport.Supported;
}
