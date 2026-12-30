using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CcCanary.Core.Settings;
using CcCanary.Core.State;

namespace CcCanary.Core.Ipc;

// The agreement between the watching service and the screen (tray).
// Today only one request exists: read the status. Design doc "自分の守り": a screen without privilege may only ask for limited things.
public static class IpcProtocol
{
    public const string DefaultPipeName = "CcCanary.Status.v1";
    public const string ReadStatusKind = "ReadStatus";
    public const string ReadHistoryKind = "ReadHistory";   // 1.4 (same pipe, answered with HistoryResponse)
    // Upper bound for one message body (request or answer). Anything longer is refused (never allocated).
    public const int MaxMessageBytes = 128 * 1024;   // B72: a list of 257 opponents taken over after a restart (one more value in each) must fit where the list before it did

    public static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
    };

    // For the history answer only: Japanese text must not grow into \uXXXX (the answer has the same size limit).
    public static readonly JsonSerializerOptions HistoryJson = new(Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

public sealed record StatusRequest(string Kind);

// Usable/Total: "使える囮 n／256" (head decoys that match the record and still have their lock). LastChecked: when the place was last inspected (null: not yet).
public sealed record PlaceStatus(string Path, PlaceState State, int UsableDecoys = 0, int TotalDecoys = 0, DateTimeOffset? LastChecked = null);

// A process a ring made us look at as something to stop. Role: "主" (the one that touched the decoy), "候補" (one of several), "元のエージェント" (the AI agent above it), "登録のエージェント" (the culprit is not decided, or several candidates in a hole of the history, or a decided culprit that has ended with no origin in the record, or touches were not looked at, or the record's source was not reading when the answer began: every live registered AI agent), "子孫" (alive under a decided culprit or its AI agent when the freeze was made; a registered AI agent found under them is listed as this too).
// Frozen: true only when the freeze was confirmed (every thread seen stopped). Note: why not (not frozen / not put in the job / ...), or null.
// Resolution: how the party was settled after a person confirmed ("終了した" / "解凍した" / "もう居ない" / "止めないまま承知した"), or null while it is not settled. Frozen is false once settled.
public sealed record StoppedParty(string Name, int Pid, DateTimeOffset StartedAt, string Role, bool Frozen, string? Note = null, string? Resolution = null)
{
    public const string ResolvedTerminated = "終了した";
    public const string ResolvedUnfrozen = "解凍した";
    public const string ResolvedGone = "もう居ない";
    /// <summary>B63-2: CC Canary could not stop it and could not tell that it is gone; the person saw it in a list and answered "go on without stopping it". It may still run.</summary>
    public const string ResolvedWithoutStopping = "止めないまま承知した";
    public bool IsSettled => Resolution is not null;

    /// <summary>B72: the service started again and could not open the job this one is in: it can be ended, not unfrozen. Written only when true.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TerminateOnly { get; init; }

    /// <summary>B63-1: a part of the console window (the real conhost.exe found below the culprit, not frozen, nothing recorded under it). It is not added to the list of opponents on the screen.
    /// A value inside the service only: never written to the records or sent over the pipe.</summary>
    [JsonIgnore]
    public bool IsScreenPart { get; init; }

    /// <summary>B63-2: the history could not confirm that the PID and the start time of this row are one process (or had no record of it). Such a start time is never a reason to call the process gone, and no job is searched with it.
    /// A value inside the service only: never written to the records or sent over the pipe.</summary>
    [JsonIgnore]
    public bool IdentityUnconfirmed { get; init; }

    /// <summary>B63-2: the OS identity that was put in a job of ours for this very row (null = this row's process was never put in one). Its start time can differ from the row's within the tolerance.
    /// It is the proof that a job is this row's: a start time that happens to match is not. A value inside the service only: never written to the records or sent over the pipe.</summary>
    [JsonIgnore]
    public CcCanary.Core.Freeze.ProcessIdentity? PutInJob { get; init; }
}

// Stopped: "止めた相手" (null / empty = nobody). Attribution: how the opponent was decided: "Unique" / "Multiple" / "Unknown" (null = no ring handled yet or no record source).
public sealed record StatusResponse(
    OverallState Overall,
    ServiceCondition Condition,
    TrayIcon Tray,
    IReadOnlyList<PlaceStatus> Places,
    string ServiceVersion,
    DateTimeOffset AnsweredAt,
    IReadOnlyList<StoppedParty>? Stopped = null,
    string? Attribution = null,
    AttributionSettings? AttributionWindow = null,   // the widths of the "who touched the decoy" window now in force (null = an older service)
    bool? PasswordSet = null,   // whether a password has been set, nothing else about it (null = an older service)
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StoppedTotals? StoppedTotals = null,   // present only when rows of Stopped were left out to fit the answer (null = Stopped is the whole list)
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? OpenedOnly = null);   // 1.4.1: true = the detection in hand is a decoy opened for writing and nothing more (null = not so, not known, or an older service)

/// <summary>The whole list of opponents, counted before rows were left out of the answer: All processes, the ones not yet settled (Open), of those the ones confirmed frozen, and how many are not in Stopped.</summary>
public sealed record StoppedTotals(int All, int Open, int OpenFrozen, int Omitted);
