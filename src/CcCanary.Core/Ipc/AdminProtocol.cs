using CcCanary.Core.Settings;

namespace CcCanary.Core.Ipc;

// The agreement between the watching service and the confirmation exe (the "管理の口").
// It is a pipe of its own, apart from the status pipe: the status pipe answers reads and refuses everything else, and this one is open
// only to administrators and SYSTEM (design doc "自分の守りと限界"). Every request carries the password; only the service checks it.
public static class AdminProtocol
{
    public const string DefaultPipeName = "CcCanary.Admin.v1";
    public const string TerminateKind = "Terminate";          // end the opponents that were frozen
    public const string UnfreezeKind = "Unfreeze";            // "誤報なので解凍": let the frozen opponents run again
    public const string SetPasswordKind = "SetPassword";      // set the first password, or change it (the old one is required then)
    public const string AddPlaceKind = "AddPlace";            // "場所を足す": check the folder, place the decoys, record them, inspect (Place + Password)
    public const string GetAttributionSettingsKind = "GetAttributionSettings";       // read the two widths and the deadline of the "who touched the decoy" window (no password: reading changes nothing)
    public const string SetAttributionSettingsKind = "SetAttributionSettings";       // change them (WindowBeforeMs + WindowAfterMs + DeadlineMs + Password); out of range is refused with the reason
    public const string ResetAttributionSettingsKind = "ResetAttributionSettings";   // back to the defaults (Password)
    public const string AcknowledgeKind = "Acknowledge";      // N4 first slice, "残る危険を承知で進める": write the person's acknowledgement of one detection that needs it (DetectionId + Mark + Password). A mark that is not the detection's mark now is refused
    public const string RemovePlaceKind = "RemovePlace";      // "場所を外す": take away this place's own decoys that match the record, then drop the place from the list (Place + Password)
}

/// <param name="Password">The password (or, for SetPassword when none is set yet, ignored). Never printed or logged.</param>
/// <param name="NewPassword">SetPassword only.</param>
/// <param name="Place">AddPlace / RemovePlace only: the folder (a full path).</param>
/// <param name="WindowBeforeMs">SetAttributionSettings only: milliseconds before the ring.</param>
/// <param name="WindowAfterMs">SetAttributionSettings only: milliseconds after the ring.</param>
/// <param name="DeadlineMs">SetAttributionSettings only: milliseconds after the ring that the response waits for the record to catch up (the deadline).</param>
/// <param name="DetectionId">Acknowledge only: the number of the detection (as the last answer listed it).</param>
/// <param name="Mark">Acknowledge only: the mark (版) of the detection's class and opponents the person looked at. The service takes the acknowledgement only while it is still the detection's mark.</param>
/// <param name="GoOnMark">B63-2, Terminate / Unfreeze only: the mark of the list of opponents that cannot be stopped (AdminResponse.UnstoppableMark) the person looked at and answered "go on without stopping them". Those rows are settled only while the list of the service still has this mark.</param>
/// <param name="Lang">1.6.0: "ja" or "en" (Words.Code), the language the answer to this request is made in. Absent (an older screen) = Japanese.</param>
public sealed record AdminRequest(string Kind, string? Password = null, string? NewPassword = null, string? Place = null, int? WindowBeforeMs = null, int? WindowAfterMs = null, int? DeadlineMs = null, int? DetectionId = null, string? Mark = null, string? GoOnMark = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ShownParty>? Shown = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Lang = null);

/// <summary>1.5.1, Terminate / Unfreeze only (AdminRequest.Shown): an opponent the person was shown before asking. When it is sent, the service does nothing at all while an unsettled opponent is not among them.</summary>
public sealed record ShownParty(int Pid, DateTimeOffset StartedAt);

/// <summary>1.5.1: what this request did to (or could not confirm about) one opponent. How: one of <see cref="SettledHow"/>.</summary>
public sealed record SettledParty(string Name, int Pid, DateTimeOffset StartedAt, string How);

public static class SettledHow
{
    public const string Terminated = "Terminated", Unfrozen = "Unfrozen", Gone = "Gone", LeftRunning = "LeftRunning", Unconfirmed = "Unconfirmed";
}

/// <summary>B63-2: one line of the list of opponents that cannot be stopped and cannot be said to be gone. Name is cut to 60 characters ("pid n" when the name is not known).</summary>
public sealed record UnstoppableParty(string Name, int Pid, DateTimeOffset StartedAt);

/// <summary>N4 first slice: one detection that needs the person's acknowledgement and does not have a valid one. Mark = the version (印) of its class and opponents now; Reasons = why it needs it, in words.</summary>
public sealed record DetectionAckInfo(int Id, string Mark, string Reasons, int PartyCount, int NotStopped = 0);   // B66: NotStopped = at least this many were left running

public enum AdminResult
{
    /// <summary>It was done.</summary>
    Done,
    /// <summary>The password did not match. Nothing was changed.</summary>
    WrongPassword,
    /// <summary>Too many wrong tries: wait (WaitSeconds). Nothing was checked or changed.</summary>
    Locked,
    /// <summary>No password is set yet (set one first). Nothing was changed.</summary>
    PasswordNotSet,
    /// <summary>The request is not one this pipe takes, or a value is not acceptable (e.g. a password too short).</summary>
    BadRequest,
    /// <summary>The password was right but some opponents could not be settled (still running / not confirmed). The rest was done.</summary>
    Incomplete,
    /// <summary>The service could not do it (e.g. the password file could not be written).</summary>
    Failed,
    /// <summary>The password was right but the request is not allowed (a folder that cannot be guarded, a place that cannot be removed in this state, not listed, already listed, too many). Nothing was changed.</summary>
    Refused,
}

/// <param name="Resolved">Opponents settled by this request (those left running on the person's word are not in it: LeftRunning).</param>
/// <param name="Remaining">Opponents still not settled.</param>
/// <param name="WaitSeconds">Locked: seconds to wait.</param>
/// <param name="Attribution">Get / Set / ResetAttributionSettings when Done: the widths and the deadline now in force. Null otherwise.</param>
/// <param name="LeftRunning">B63-2: opponents this request settled without stopping them (GoOnMark matched).</param>
/// <param name="Unstoppable">B63-2: the next list to show (at most 50), or null (none, or a detection is being judged).</param>
/// <param name="UnstoppableMark">The mark of that list: send it back as GoOnMark.</param>
/// <param name="UnstoppableCount">How many opponents cannot be stopped in all (the list and those after it).</param>
/// <param name="Detections">A settlement that did not go on (also one that was stopped before it began because a ring or an answer was being judged), or an Acknowledge that was refused: the detections that still need an acknowledgement (id, mark, reasons) as of the decision (for a refusal: read in the same section as it). Null = none were reported.</param>
public sealed record AdminResponse(AdminResult Result, string Message, int Resolved = 0, int Remaining = 0, int WaitSeconds = 0, AttributionSettings? Attribution = null, IReadOnlyList<DetectionAckInfo>? Detections = null,
    int LeftRunning = 0, IReadOnlyList<UnstoppableParty>? Unstoppable = null, string? UnstoppableMark = null, int UnstoppableCount = 0,
    // 1.5.1 (all absent from an older service). Settled: who this request dealt with, at most 50 (SettledMore: the rest). Current: the request was refused because an unsettled opponent was not in AdminRequest.Shown;
    // these are the unsettled ones now, at most 50 (CurrentMore). Idle: there was nobody to settle and no place to clean.
    IReadOnlyList<SettledParty>? Settled = null, int SettledMore = 0, IReadOnlyList<UnstoppableParty>? Current = null, int CurrentMore = 0, bool Idle = false)
{
    public bool IsDone => Result == AdminResult.Done;
}
