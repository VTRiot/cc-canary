using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Places;
using CcCanary.Core.Settings;
using CcCanary.Core.State;
using CcCanary.Core.Watch;

namespace CcCanary.Service;

/// <summary>Where the service keeps its own files. In tests and hand checks the folder is a temporary one (never the real ProgramData place).</summary>
/// <param name="WriteProbe">Test seam: replaces the real "can a file be created here" probe. Returns null when writable, else the reason. Production passes null.</param>
/// <param name="Source">Where the history of processes and file requests comes from (the real one is ETW, SYSTEM only). Null = no source: a ring is not attributed and nobody is frozen.</param>
/// <param name="Agents">Tests and the real-run bench only (tests/CcCanary.RealRun): the list of AI agents to use instead of AgentRegistry.Default(). No command line or settings file reaches it; the product passes null.</param>
/// <param name="MayFreeze">Tests and the real-run bench only: asked right before anybody is frozen; it can only refuse (StopResponder). No command line or settings file reaches it; the product passes null.</param>
/// <param name="Exclusions">Who must never be frozen. Null = this machine's policy (FreezeExclusionPolicy.ForThisMachine).</param>
/// <param name="JobKillOnClose">Tests only: closing a freeze job ends its members. The product leaves them frozen if the service dies.</param>
/// <param name="AttributionWait">Tests only: how long a ring waits for the record to catch up when it knows nothing yet. Null (the product) = the deadline in the attribution settings (default 3 s). The upper bound of a broken decoy lock follows it (+ 1 s) when MaxHold is not given.</param>
/// <param name="PlaceLimit">Most places the list takes. Null = WatchEngine.MaxPlaces.</param>
/// <param name="RealBatchLimit">Tests only: the most touches one answer looks at in the answer to touches during P6. Null = WatchEngine.RealBatchMax. The rest wait for the next answer of the place.</param>
/// <param name="RealPendingLimit">Tests only: the most touches kept waiting for an answer. Null = WatchEngine.RealPendingMax. Beyond it they are counted, and the answer that comes treats them as "not seen".</param>
/// <param name="OnEpisode">Tests only: called at the start of the handling of each episode (a ring or a failure of the change notices), on the thread that handles it. A test blocks here so that touches arrive during the handling.</param>
/// <param name="OnAnswer">Tests only: called at the start of each answer in a place's queue (touched decoys, deleted ordinary files), with the relative paths of the answer. A test blocks or throws here.</param>
/// <param name="AfterNoticesOn">Tests only: called inside the start of a place's watch, after the change notices are on and before the locks are taken (the stretch in which notices used to be dropped).</param>
/// <param name="Rules">Which folders "場所を足す" accepts. Null = this machine's Windows / Program Files / ProgramData / Users folders and the settings place.</param>
/// <param name="AfterRingMade">Tests only (N28): called with the place's path on the thread that made a ring, after the ring exists in the watch (K1) and before the engine's entry (Rang). A test blocks here to hold K1 alone. Production: empty.</param>
/// <param name="AfterRealDeleteReceived">Tests only (N28): called with the place's path after the watch received a deletion of an ordinary file (K3) and before the engine's entry (OnRealDeleted). A test blocks here to hold K3 alone.</param>
/// <param name="AfterAcknowledge">Tests only (N28): called with the place's path in the end of the handling of a ring, after the ring was acknowledged (K1 over) and before the rest of the clean-up of that handling (K2 still counted). A test blocks here to hold K2 alone.</param>
/// <param name="BeforeFirstSeal">Tests only (N28): called by Resolve after its checks on the opponents and on "a ring is being judged" passed and before the first place's clean-up begins (before its seal).</param>
/// <param name="PlaceExists">Tests only (N28): answers "does the place's folder exist" in the inspection (null = ask the disk). A folder that is watched (its decoys are locked) cannot be moved away to make it "gone", so a test says so here.</param>
/// <param name="OnEvaluateStart">Tests only (N28): called with the place's path at the start of the inspection of a place (Evaluate), on the inspecting thread. A test blocks here so that a ring arrives during the inspection.</param>
/// <param name="BeforePeriodicMove">Tests only (N28): called with the place's path inside the periodic inspection's move of a place to P1, after "no ring is open" has been decided and before the state is set (under the engine's and the watch's locks: it must not wait for anything of the engine).</param>
/// <param name="AfterPeriodicMove">Tests only (N28): called at the same step right after the state was set to P1 (same locks). A test reads a flag it set itself (it must not call back into the watch: see RunIfNoOpenEpisode).</param>
/// <param name="OnAnswerAt">Tests only (N28 stage 2): as OnAnswer, with the place's path first (a test that has several places matches an answer to its place).</param>
/// <param name="OnRealRound">Tests only (N28 stage 2): called with the place's path at the start of each round of a place's answer thread (RealLoop), outside the engine's lock, inside the worker's outer try: a test throws here to make the worker's OUTER exception (nothing in an answer throws there).</param>
/// <param name="AfterRetakeReleased">Tests only (N28 stage 2): called with the place's path in the locks-again loop (RearmLoop) after the watch took its locks again and before the loop looks at the place (before it removes the retaken decoys from the place's list of rung decoys).</param>
/// <param name="AfterSettle">Tests only (N28 stage 2): called by Resolve after the opponents were settled (done and gone) and before it reads what remains.</param>
/// <param name="AfterDetachTried">Tests only (N28): called ONCE per TryDetach call (outside its locks) with the place's path, whether it was the `unstarted` form and the result's name ("Threw" when the detach itself threw: the exception then goes on), so a test sees which way a watch was let go. A mark that throws any exception except OutOfMemoryException changes neither the result nor the exception of a detach that threw (it is noted). OutOfMemoryException is not caught here (this step does not handle an exhausted process; the engine's other catches are their own, and some of them (the outer catch of the answer thread, InspectSafe) have no type filter): it goes on and replaces the result or the exception. Production: empty.</param>
/// <param name="AtRealOuterCatch">Tests only (N28 stage 2): called with the place's path at the very start of the OUTER catch of the answer thread (RealLoop), before it takes the engine's lock: a test reads RecordingForTest here to see that the reservation of the record is still held when the outer catch takes over from the end branch. It must not throw (it runs inside a catch of the worker).</param>
/// <param name="AfterRealBatchTaken">Tests only (N28 stage 2): called with the place's path in a round of the answer thread (RealLoop) right after the thread took its batch out of the queue (the batch and the count of the ones that did not fit are in its hand), outside the engine's lock, inside the worker's outer try: a test throws here to make the outer exception with something in the worker's hand, and may add touches to the queue meanwhile.</param>
/// <param name="AfterSealChecksRead">Tests only (N4 fix 2): called inside the clean-up of a place, in its _state section, after every check of that place's release (the opponents, the count, every watch's ring and deletion, the acknowledgements) passed and before the place's watch is sealed. A test makes a ring or a deletion come into another place's watch here, which the checks above did not see. Production: empty.</param>
/// <param name="AfterAbsorbed">Tests only (N4 fix 2): called in Absorb right after the answer is in the lists (the detection with its reasons is already recorded) and before the record of a freeze that could not be confirmed again is written. A test throws here, the way a record that cannot be written would. Production: empty.</param>
/// <param name="AfterAnswerTaken">Tests only (N4 fix 2): called with the place's path in the answer to touches that came after a ring (RespondToReal), right after the answer is in the lists (Absorb, or the detection with no owner) and before its record is written. A test throws here. Production: empty.</param>
/// <param name="AtAcknowledgeEntry">Tests only (N4 fix 1): called at the entry of the engine's Acknowledge, before it decides. A test makes the list of detections change here (the answer to a refused acknowledgement must carry the list as of the decision, not an earlier one).</param>
/// <param name="BeforeOperation">Tests only (U3): called by Resolve right before the operation (unfreeze or end) is made, while the opponents it took are still as they were. A test asks for the state here. Production: empty.</param>
/// <param name="AfterOperation">Tests only (N30): called by Resolve after the operation (unfreeze or end) returned and before its result is written to the list of opponents (Settle). A test makes the same opponent come in again here.</param>
/// <param name="AfterPartiesRead">Tests only (B63-2): called by Resolve, under _state, after it read from the OS who is gone and who is held, and before it asks whether a detection is being judged. A test makes a ring come in here.</param>
/// <param name="AfterListMade">Tests only (B63-2): called by Resolve, under _state, after the list of opponents that cannot be stopped and its mark were made, and before it asks whether a detection is being judged. A test makes a ring come in here.</param>
/// <param name="AfterWatchRead">Tests only (N4 fix 5): called with the place's path right after one watch was read as idle by a scan of every watch (AnyWatchNotIdle), while the scan goes on (under _state). A test makes a ring or a deletion come into a watch that was just read, or one that was read before.</param>
/// <param name="AtSecondPassWait">Tests only (B69): called by Resolve when an unfreeze was not "done" and may be repeated once, before the wait for the judging to end begins. Production: empty.</param>
/// <param name="BeforeSecondPass">Tests only (B69): called by Resolve after that wait and before the second pass reads the opponents (and decides, in the same _state section, whether anything is new). Production: empty.</param>
/// <param name="AfterWatchesScanned">Tests only (N4 fix 4): called by Resolve in the section that reads what remains, after every watch was read as idle (K1, K3) and before the detections that wait for an acknowledgement are read. A test makes a ring or a deletion come into a watch that was just read as idle here. Production: empty.</param>
public sealed record EngineOptions(string ConfigDir, TimeSpan? MaxHold = null, Func<string, string?>? WriteProbe = null,
    IAttributionSource? Source = null, FreezeExclusionPolicy? Exclusions = null, bool JobKillOnClose = false, TimeSpan? AttributionWait = null, PlaceRuleContext? Rules = null, int? PlaceLimit = null,
    int? RealBatchLimit = null, int? RealPendingLimit = null, Action<RingEpisode>? OnEpisode = null, Action<IReadOnlyList<string>>? OnAnswer = null, Action? AfterNoticesOn = null,
    Action<string, RingEpisode>? AfterRingMade = null, Action<string, DecoyChange>? AfterRealDeleteReceived = null, Action<string, RingEpisode>? AfterAcknowledge = null,
    Action? BeforeFirstSeal = null, Action<string>? OnEvaluateStart = null, Func<string, bool?>? PlaceExists = null,
    Action<string>? BeforePeriodicMove = null, Action<string>? AfterPeriodicMove = null, Action<string, bool, string>? AfterDetachTried = null,
    Action<string, IReadOnlyList<string>>? OnAnswerAt = null, Action<string>? OnRealRound = null, Action<string>? AfterRetakeReleased = null, Action? AfterSettle = null, Action<string>? AfterRealBatchTaken = null, Action<string>? AtRealOuterCatch = null, Action? AfterOperation = null, Action? AtAcknowledgeEntry = null,
    Action? AfterSealChecksRead = null, Action? AfterAbsorbed = null, Action<string>? AfterAnswerTaken = null, Action? AfterWatchesScanned = null, Action<string>? AfterWatchRead = null,
    AgentRegistry? Agents = null, Func<ProcessIdentity, bool>? MayFreeze = null, Action? AfterPartiesRead = null, Action? AfterListMade = null,
    Action? AtSecondPassWait = null, Action? BeforeSecondPass = null, Action? BeforeOperation = null,
    // 1.4, the detection records. Tests only: the writer's period (infinite = only HistoryTickForTest), the number of records kept, and two marks on the writer's thread (before a record is written; after the temporary file, before it is put in place).
    TimeSpan? HistoryPeriod = null, int? HistoryLimit = null, Action<string>? BeforeHistoryWrite = null, Action<string>? BeforeHistoryPublish = null)
{
    /// <summary>Tests only: the plan every new options object starts with (null = the full one, which the product always places).</summary>
    internal static DecoyPlan? TestPlan { get; set; }
    internal DecoyPlan? Plan { get; init; } = TestPlan;

    public static string DefaultConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CC Canary");

    public string PlacesFile => Path.Combine(ConfigDir, "places.json");
    /// <summary>B72: the processes that are frozen and not yet decided about, so that a restarted service can list them again.</summary>
    public string StoppedFile => Path.Combine(ConfigDir, "stopped.json");
    public string RingsFile => Path.Combine(ConfigDir, "rings.jsonl");
    /// <summary>The salted hash of the password (never the password). The service keeps it readable by administrators only.</summary>
    public string PasswordFile => Path.Combine(ConfigDir, "password.json");
    /// <summary>The two widths of the "who touched the decoy" window (the person may change them in the detail settings).</summary>
    public string AttributionSettingsFile => Path.Combine(ConfigDir, "attribution.json");

    public PlaceRuleContext PlaceRules => Rules ?? PlaceRuleContext.ForThisMachine(ConfigDir);

    /// <summary>One record file ("控え") per place, named by a hash of the place's path.</summary>
    public string LedgerFileFor(string place)
    {
        string key = PlaceStore.NormalizeKey(place).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        return Path.Combine(ConfigDir, "ledgers", id + ".json");
    }
}

public enum AddPlaceResult { Added, AlreadyListed, Invalid }

/// <summary>The outcome of the person-asked "場所を足す" (AddPlaceChecked).</summary>
public enum AddPlaceKind { Added, AlreadyListed, Refused, TooMany, Busy }

/// <param name="State">Added: the place's state after the inspection (P2 watching, P3 gaps, P4 could not place ...).</param>
public sealed record AddPlaceReport(AddPlaceKind Kind, PlaceRefusal Refusal = PlaceRefusal.None, PlaceState? State = null);

/// <summary>The outcome of the person-asked "場所を外す" (RemovePlace).</summary>
public enum RemovePlaceKind
{
    /// <summary>Its own decoys that matched the record were taken away and the place left the list.</summary>
    Removed,
    /// <summary>As Removed, but some decoys were kept (changed, replaced, not empty ...): they stay on disk and are named in the report.</summary>
    RemovedWithLeftovers,
    /// <summary>No usable record (missing / unreadable / another folder's) or the folder is gone: nothing was taken away; the place left the list.</summary>
    RemovedNothingTaken,
    NotListed,
    /// <summary>This place cannot be removed now (guarding after a detection, being cleaned: P5 / P6, or the alert allows only places that failed inspection).</summary>
    NotAllowed,
    /// <summary>A detection is being judged or a clean-up is running: ask again.</summary>
    Busy,
}

/// <param name="Removed">Decoy items taken away.</param>
/// <param name="AlreadyGone">Items the record listed that were not on disk.</param>
/// <param name="Kept">Items left on disk, with the reason.</param>
public sealed record RemovePlaceReport(RemovePlaceKind Kind, int Removed = 0, int AlreadyGone = 0, IReadOnlyList<KeptDecoy>? Kept = null, RemovePlaceWhy Why = RemovePlaceWhy.None);

/// <summary>Why nothing was taken away, or why the place stayed. A kind, not a sentence: the sentence is made where the request is answered, in its language.</summary>
public enum RemovePlaceWhy { None, DetectionCameIn, NoRecord, RecordUnreadable, RecordOfAnotherPlace, PlaceNotFound, RemovalFailed }

/// <summary>What a person decided for the frozen opponents (after the password was checked).</summary>
public enum ResolveAction { Terminate, Unfreeze }

/// <param name="Resolved">Opponents settled by this call (counted by the settlement itself, not the difference of the unsettled counts before and after). B63-2: those settled without being stopped are not in it (LeftRunning).</param>
/// <param name="Remaining">Opponents not settled as of the end of the call. No place's clean-up is started while any remains at its start (the early return); an opponent that came in during the clean-up of several places is counted here although the places before it may already be cleaned (PlacesReplaced).</param>
/// <param name="PlacesReplaced">Places that left P6 through the clean-up (the watch was let go, the missing decoys were tried to be put back, then the place was inspected). The putting back is a try: it is skipped when the place is gone or the record is not usable, and it can fail in part (a note says so); the place leaves P6 in each of these cases. It is a count of places that left P6, not of places whose decoys were put back successfully: that is each place's own state.</param>
/// <param name="Busy">A ring or an answer was still in hand, or a place could not be let go of now: ask again. Places may have been cleaned meanwhile (PlacesReplaced): Busy does not say "nothing was cleaned up".</param>
/// <param name="BusyAckOnly">N4 fix 1: with Busy, every place that could not be let go of was held only by a detection that has no valid acknowledgement (nothing else was in hand: no opponent, no ring or answer being judged). The answer then says the acknowledgement is what is missing, not "an opponent or a detection being judged".</param>
/// <param name="ResolvedGone">Of Resolved, how many were settled by the check made AFTER the operation, because they were found gone (B63-2: StopResponder.IsGone: no such PID, or a confirmed row's start time differs by more than the tolerance). It is not the number of opponents that were gone: one that was in a job and gone before the operation is counted by the operation's result (Done is the job's state) only when its row is Done AND its version is the one Resolve saw; a row whose version moved on (the same opponent came in again) is not counted by the operation: if the OS check then finds it gone it is counted here. So the report cannot split Resolved into "ended / unfrozen" and "gone"; the answer says only the total and that gone ones are among them.</param>
/// <param name="Why">N4 fix 2: what held the clean-up, read at the moment it was stopped (the same _state section as the decision; the numbers above and AwaitingAck are the ones the words are made from). None = a report that was not made by the engine's own stop (Busy then says the older words). BusyAckOnly is exactly "Busy and Why is AckMissing alone".</param>
/// <param name="LeftRunning">B63-2: opponents this call settled without stopping them (the mark matched).</param>
/// <param name="Unstoppable">B63-2: the list (at most 50) of those that cannot be stopped and are not settled, or null (none, or a detection was being judged).</param>
/// <param name="UnstoppableMark">The mark of that list.</param>
/// <param name="UnstoppableCount">How many cannot be stopped in all.</param>
/// <param name="RangDuring">B70: when the clean-up was over, a ring (of any place) was still being judged: it came in after the last check that would have held a place. The clean-up of the places counted went through; the answer must not say that all is over.</param>
public sealed record ResolveReport(ResolveAction Action, int Resolved, int Remaining, int PlacesReplaced, bool Busy, int ResolvedGone = 0, IReadOnlyList<DetectionAckInfo>? AwaitingAck = null, bool BusyAckOnly = false, ResolveBlock Why = ResolveBlock.None,
    int LeftRunning = 0, IReadOnlyList<UnstoppableParty>? Unstoppable = null, string? UnstoppableMark = null, int UnstoppableCount = 0, bool RangDuring = false,
    IReadOnlyList<SettledParty>? Told = null, IReadOnlyList<UnstoppableParty>? NotShown = null);   // 1.5.1: who was dealt with; NotShown = refused, the unsettled ones (nothing was done)

/// <summary>N4 fix 2: the things that can hold the clean-up of the places. They can be combined; the stop reports every one that was true at the moment it was decided.</summary>
[Flags]
public enum ResolveBlock
{
    None = 0,
    /// <summary>An opponent is not settled.</summary>
    Opponents = 1,
    /// <summary>A detection is in hand: a ring or an answer being judged (K2, K4), a ring made and not yet handled or a deletion received and not handed over (K1, K3) in ANY place's watch (the place's own included).</summary>
    InHand = 2,
    /// <summary>A detection that needs the person's acknowledgement has no valid one.</summary>
    AckMissing = 4,
}

/// <summary>One accepted change of a place's state (for tests and for the service's own notes).</summary>
public sealed record PlaceChange(string Place, PlaceState From, PlaceState To, PlaceEvent Event);

/// <summary>One line of the ring record (JSON Lines): a decoy rang.</summary>
public sealed record RingRecord(
    DateTimeOffset Time,
    string Place,
    string Decoy,
    string DecoyPath,
    string Source,
    string? ChangeKind,
    string? AccessMode,
    IReadOnlyList<string> AccessNames,
    string? ShareMode,
    string? Detail,
    string? Attribution = null,
    IReadOnlyList<StoppedParty>? Stopped = null);

internal sealed class PlaceRuntime
{
    public PlaceRuntime(string path, PlaceState state) { Path = path; State = state; }
    public string Path { get; }
    public PlaceState State { get; set; }
    public PlaceState? Prior { get; set; }
    public DecoyLedger? Ledger { get; set; }
    public DecoyWatch? Watch { get; set; }
    public DateTimeOffset? LastChecked { get; set; }
    public bool NotifyFailed { get; set; }
    /// <summary>N28 K2: how many handlings of a ring (an entry of OnRang, any path) are in progress for this place, counted from the first line of the entry to the end of its clean-up (guarded by the engine's _state). K4 is RealRunning.</summary>
    public int Work { get; set; }
    /// <summary>Decoys that already rang (with the tick of that ring) and have not been put back under a lock since (guarded by the engine's _state). A notice for one of them is the tail of the same incident, or another opponent's touch: it is answered (see FollowUp), not dropped.</summary>
    public Dictionary<string, long> Rung { get; } = new(StringComparer.OrdinalIgnoreCase);
    // The locks-again loop of the place (all guarded by the engine's _state).
    public bool Rearming { get; set; }
    public long RearmUntil { get; set; }
    public int RearmGen { get; set; }
    // The answer to deletions of ordinary files while the place is P6 (all guarded by the engine's _state).
    /// <summary>Touches waiting for an answer: relative path, Stopwatch tick, whether it is a touch of a decoy (a deleted ordinary file otherwise), and the tick of the ring of that same decoy when there was one (it is asked about too: a tail comes later than the window before it reaches). Kept up to WatchEngine.RealPendingMax; one answer takes RealBatchMax of them, the rest wait.</summary>
    public List<(string Rel, long Ts, bool Decoy, long? RingTs)> RealPending { get; } = new();
    /// <summary>Touches noted while RealPending was full (counted, not kept): who did those is not known, and the answer that comes says so.</summary>
    public int RealDropped { get; set; }
    /// <summary>One answer thread per place: true from the first deletion noted until the pending list is empty.</summary>
    public bool RealRunning { get; set; }
}

/// <summary>
/// The middle of the watching service: the list of places, the inspection of each (docs/10 1-1), the watch over each place's decoys,
/// the state of each place and of the whole product, and the ring record. Not yet connected: the freeze and the opponent's identity (ETW).
/// All state changes go through PlaceTransitions; the whole-product state is computed (OverallStatusCalculator), as in the design doc.
/// </summary>
public sealed partial class WatchEngine : IDisposable
{
    private readonly EngineOptions _opt;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _state = new();   // place states (short holds only)
    private readonly object _inspect = new(); // one inspection at a time (long holds)
    private readonly object _io = new();      // the files in the settings folder
    private readonly List<PlaceRuntime> _places = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ConcurrentQueue<string> _notes = new();
    private bool _startupRunning = true;
    private bool _disposed;
    private AttributionBook? _book;
    private StopResponder? _responder;
    private StopResponder? _keeper;   // B72: holds the processes taken over from an earlier run when this run has no responder (no history of processes: it freezes nobody)
    private StopResponder? Holder => _responder ?? _keeper;
    private bool _stoppedUnread;   // B72: the list could not be read at start: it is not removed (the next run may read it)
    private string[] _roots = Array.Empty<string>();   // normalized folders whose requests are recorded, with a trailing backslash (read by the source's thread): each place, or for a drive root its two decoy folders
    private string[] _rootPlaces = Array.Empty<string>();   // the places that are roots, in the same form (they cannot be renamed)
    private readonly List<StoppedParty> _stopped = new();
    /// <summary>N30: the version of each row of _stopped, by the process (guarded by _state). Absorb advances it every time it adds or rewrites a row; a settlement by an operation settles only the rows whose version is still the one Resolve saw. Not in the IPC types.</summary>
    private readonly Dictionary<ProcessIdentity, long> _rowVer = new();
    /// <summary>N4 first slice: the detections that need the person's acknowledgement and whether each has one (guarded by _state; memory only). Not in the IPC status types.</summary>
    private readonly AckLedger _acks = new();
    /// <summary>N4 fix 2: shared by every watch the engine makes (DecoyWatch.Generation): advanced when a ring is made or a deletion received in any of them. See ReplaceAndInspect.</summary>
    private readonly GenerationCounter _gen = new();
    private long _rowVerSeq;
    private const string NewDetectionNote = "片付けの操作の間に新しい検知が加わった";
    private string? _lastAttribution;
    // 1.4.1: the detection in hand is "a decoy was only opened for writing" while its first ring was such a lock break and nothing else has reached any watch since (guarded by _state; memory only:
    // a detection taken over from an earlier run is never called so).
    private readonly GenerationCounter _notOpenOnly = new();
    private bool _openFirst;
    private long _openBase;
    private volatile AttributionSettings _attrSettings = AttributionSettings.Default;
    private int _ringsInFlight;                // rings between "a decoy rang" and "the opponents are listed"
    /// <summary>B69: how many touches came that are more than the tail of a decoy that already rang (guarded by _state). It only answers "is anything new since this unfreeze began" (NothingNew): no judgment and no freeze reads it.</summary>
    private long _freshTouches;
    /// <summary>Tests only: see _freshTouches.</summary>
    internal long FreshTouchesForTest { get { lock (_state) return _freshTouches; } }
    /// <summary>How many records of "touches that were waiting and will not be answered" (RecordUnanswered) are being made by a worker that has already given its reservation back (guarded by _state; counted in the same _state section that gives the reservation back). It belongs to the engine, not to a place: the place may be let go of and taken off the list while the record is still being made. It is read by QuietForTest only (tests): a worker that is still recording is not "nothing in hand". It is not K2 or K4: a new deletion gets a new reservation meanwhile.</summary>
    private int _recording;
    /// <summary>Tests only: the number of records being made (see _recording), read under _state.</summary>
    internal int RecordingForTest { get { lock (_state) return _recording; } }
    private readonly object _resolve = new();  // one person-decided settlement at a time
    private long _personActs;   // U3 (guarded by _state): odd while a person-decided settlement is under way, and different after each. RecheckUnconfirmed writes no row across one.
    private int _looking;       // U3: 1 while a later look at unconfirmed freezes is being made (one at a time)
    private readonly ConcurrentQueue<PlaceChange> _changes = new();

    private static readonly JsonSerializerOptions RingJson = new() { WriteIndented = false };

    public WatchEngine(EngineOptions options, Func<DateTimeOffset>? now = null)
    {
        WorkerThreads.Ensure();   // before anything that rings
        _opt = options;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    /// <summary>Things the service wants to say about itself (failed saves, unreadable list, ...). Newest last.</summary>
    public IReadOnlyCollection<string> Notes => _notes.ToArray();

    private void Note(string s) => _notes.Enqueue(s);

    /// <summary>Every accepted state change of a place, oldest first.</summary>
    public IReadOnlyList<PlaceChange> Changes => _changes.ToArray();

    private void Moved(PlaceRuntime p, PlaceState from, PlaceEvent ev, PlaceState to) { if (from != to) _changes.Enqueue(new PlaceChange(p.Path, from, to, ev)); }

    // ---- the list of places ----

    /// <summary>
    /// Reads the saved list. Every saved place starts the new run in P1 (to be inspected: "起動の時は点検が終わっていない場所は不明"),
    /// except P5 / P6, which stay as they were: the cleanup that ends them is a later stage, and a restart must not hide an alert.
    /// </summary>
    public void Load()
    {
        SetAsideLargeRings();   // 1.4
        LoadSaved();
        StartHistory();   // 1.4: after every way out of the reading above
    }

    private void LoadSaved()
    {
        LoadAttributionSettings();
        StartAttribution();
        var onGuard = RestoreStopped();
        var r = PlaceStore.Load(_opt.PlacesFile);
        if (r.Status == PlaceListLoadStatus.Missing) return;
        if (r.Status == PlaceListLoadStatus.Corrupt)
        {
            Note("places list is corrupt (" + r.Problem + "); kept as places.json.corrupt and started with no places");
            try { File.Move(_opt.PlacesFile, _opt.PlacesFile + ".corrupt", true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not set the corrupt list aside: " + e.Message); }
            return;
        }
        lock (_state)
        {
            foreach (var e in r.List!.Places)
            {
                var start = e.State is PlaceState.P5Allowing or PlaceState.P6RangCleaning or PlaceState.P1Inspecting
                    ? e.State
                    : PlaceTransitions.Next(e.State, PlaceEvent.RecheckRequested).State;
                if (onGuard.Any(g => string.Equals(g, PlaceStore.NormalizeKey(e.Path), StringComparison.OrdinalIgnoreCase))) start = PlaceState.P6RangCleaning;   // B72: the run before ended between its two files
                _places.Add(new PlaceRuntime(PlaceStore.NormalizeKey(e.Path), start));
            }
            RefreshRoots();
        }
    }

    // ---- B72: the frozen processes outlive the service ----

    /// <summary>
    /// Lists again the processes an earlier run had frozen and nobody has decided about: only those whose PID and start time are what the OS shows now.
    /// Nothing is unfrozen or ended here: that stays a person's decision. A file that cannot be used leaves the service as if there were none.
    /// Returns the places the file says were on guard (none when nobody was listed again: the file may then be one that could not be removed after the clean-up).
    /// </summary>
    private IReadOnlyList<string> RestoreStopped()
    {
        var (status, body, problem) = StoppedStore.Load(_opt.StoppedFile);
        if (status == StoppedLoadStatus.Missing) return Array.Empty<string>();
        if (status != StoppedLoadStatus.Ok)
        {
            Note("the list of frozen processes is not usable (" + problem + "); started without it");
            _stoppedUnread = status == StoppedLoadStatus.Unreadable;
            if (status == StoppedLoadStatus.Corrupt)
            {
                try { File.Move(_opt.StoppedFile, _opt.StoppedFile + ".corrupt", true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not set the unusable list aside: " + e.Message); }
            }
            return Array.Empty<string>();
        }
        foreach (var row in body.Rows!)
        {
            try
            {
                var id = new ProcessIdentity(row.Pid, row.StartFileTime);
                if (ProcessProbe.Verify(id) != IdentityCheck.Same) { Note("pid " + row.Pid + " of the list of frozen processes is not running any more (or cannot be read): not listed"); continue; }
                if (Holder is null)
                {
                    var policy = _opt.Exclusions ?? FreezeExclusionPolicy.ForThisMachine();
                    _keeper = new StopResponder(new AttributionBook(UnderAPlace, policy.IsSelf), policy, _opt.Agents, killOnClose: _opt.JobKillOnClose);
                }
                bool canUnfreeze = Holder!.Restore(id, row.Jobs ?? Array.Empty<string>());
                bool runs = canUnfreeze && Holder.RunsAgain(id);
                if (ProcessProbe.Verify(id) != IdentityCheck.Same) { Note("pid " + row.Pid + " of the list of frozen processes ended while it was taken over: not listed"); continue; }
                var party = new StoppedParty(row.Name, row.Pid, DateTimeOffset.FromFileTime(row.RowStartFileTime), row.Role, row.Frozen && !runs, runs ? "it is running again (not frozen any more)" : row.Note)
                { PutInJob = id, IdentityUnconfirmed = row.IdentityUnconfirmed, TerminateOnly = !canUnfreeze };
                lock (_state) { _stopped.Add(party); _rowVer[IdOf(party)] = ++_rowVerSeq; if (row.Frozen) _restoredFrozen.Add(IdOf(party)); }   // 1.4
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Note("pid " + row.Pid + " of the list of frozen processes could not be taken over: " + e.GetType().Name + ": " + e.Message); }
        }
        var onGuard = new List<string>();
        if (_stopped.Count == 0) return onGuard;
        foreach (string? g in body.OnGuard ?? Array.Empty<string>())
        {
            try { if (!string.IsNullOrWhiteSpace(g)) onGuard.Add(PlaceStore.NormalizeKey(g)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { Note("a place in the list of frozen processes is not a path: skipped"); }
        }
        return onGuard;
    }

    /// <summary>Writes the frozen processes that are not settled (none = the file goes). Never called under _state. A failure is noted and changes nothing else.</summary>
    private void SaveStopped()
    {
        if (Holder is not { } holder) return;
        lock (_io)
        {
            try
            {
                List<StoppedParty> open; List<string> onGuard;
                lock (_state) { open = _stopped.Where(p => !p.IsSettled && p.PutInJob is not null).ToList(); onGuard = _places.Where(p => p.State == PlaceState.P6RangCleaning).Select(p => p.Path).ToList(); }
                if (open.Count == 0 && _stoppedUnread) return;
                var jobs = holder.ReadJobs();
                StoppedStore.Save(_opt.StoppedFile, open.Select(p => new StoppedRow(p.Name, p.Pid, p.PutInJob!.Value.StartFileTime, p.StartedAt.ToFileTime(), p.Role, p.Frozen, p.Note,
                    p.IdentityUnconfirmed, jobs.JobNamesOf(p.PutInJob.Value))).ToList(), onGuard);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { Note("could not save the list of frozen processes: " + e.GetType().Name + ": " + e.Message); }
        }
    }

    // ---- the history of who touched what (ETW) ----

    /// <summary>The widths and the deadline now in force.</summary>
    public AttributionSettings AttributionWindow => _attrSettings;

    private void LoadAttributionSettings()
    {
        var r = AttributionSettingsStore.Load(_opt.AttributionSettingsFile);
        if (r.Status == AttributionSettingsLoadStatus.Corrupt)
        {
            Note("attribution settings are not usable (" + r.Problem + "); kept as attribution.json.corrupt and started with the defaults");
            try { File.Move(_opt.AttributionSettingsFile, _opt.AttributionSettingsFile + ".corrupt", true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not set the unusable attribution settings aside: " + e.Message); }
        }
        _attrSettings = r.Settings;
    }

    public enum AttributionChange { Done, OutOfRange, SaveFailed }

    /// <summary>Changes the widths and the deadline: checked, saved, then put in force for the next ring (the old values stay if the save fails). Problem = the reason in words when not Done.</summary>
    public AttributionChange ChangeAttributionWindow(int? before, int? after, int? deadline, out string? problem)
    {
        problem = AttributionSettings.Problem(before, after, deadline);
        if (problem is not null) return AttributionChange.OutOfRange;
        var next = new AttributionSettings(before!.Value, after!.Value, deadline!.Value);
        lock (_io)
        {
            try { AttributionSettingsStore.Save(_opt.AttributionSettingsFile, next); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Note("could not save the attribution settings: " + e.Message);
                return AttributionChange.SaveFailed;
            }
            _attrSettings = next;
            if (_book is { } book) book.Settings = next;
        }
        return AttributionChange.Done;
    }

    public AttributionChange ResetAttributionWindow(out string? problem) =>
        ChangeAttributionWindow(AttributionSettings.DefaultBeforeMs, AttributionSettings.DefaultAfterMs, AttributionSettings.DefaultDeadlineMs, out problem);

    private void RefreshRoots()   // call under _state
    {
        _roots = _places.SelectMany(p => PlacePaths.RecordPrefixes(p.Path)).Select(x => AttributionBook.NormPath(x) + "\\").ToArray();
        _rootPlaces = _places.Where(p => PlacePaths.IsRootPlace(p.Path)).Select(p => AttributionBook.NormPath(p.Path) + "\\").ToArray();
    }

    internal bool UnderAPlace(string path)
    {
        string n = AttributionBook.NormPath(path) + "\\";
        foreach (var r in _roots) if (n.StartsWith(r, StringComparison.Ordinal)) return true;
        // a rename of a folder above a place also matters (design: 祖先の改名). A drive root cannot be renamed, so requests on the root itself are not recorded.
        if ((n.Length == 3 && n[1] == ':') || Array.IndexOf(_rootPlaces, n) >= 0) return false;
        foreach (var r in _roots) if (r.StartsWith(n, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Starts the source of the history, when one was given. A source that cannot run (e.g. not administrator) is reported and the service goes on without attribution: nobody is frozen then.
    /// N4 fix 1 (design D2: "ETW が動かない"): a touch of a decoy (a ring, a later touch, an ordinary file deleted in P6) is still a detection whose owner is not known, so it needs the person's acknowledgement (Observed in ObserveUnanswered), with no opponent listed.</summary>
    private void StartAttribution()
    {
        if (_opt.Source is not { } src || _book is not null) return;
        var policy = _opt.Exclusions ?? FreezeExclusionPolicy.ForThisMachine();
        var book = new AttributionBook(UnderAPlace, policy.IsSelf) { Settings = _attrSettings };
        src.Born += book.Add;
        src.Died += book.End;
        src.Opened += book.Add;
        src.Lost += book.AddLoss;   // a stretch the source may have missed requests in: a ring there is never "unique"
        src.Problem += Note;        // the source says in words why (e.g. the OS dropped events)
        try { src.Start(); }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or IOException)
        {
            Note("the history of processes cannot be read (" + e.Message + "); rings are not attributed and nobody is frozen");
            return;
        }
        _book = book;
        _responder = new StopResponder(book, policy, _opt.Agents, killOnClose: _opt.JobKillOnClose, mayFreeze: _opt.MayFreeze);
    }

    public AddPlaceResult AddPlace(string path) => AddPlace(path, out _);

    /// <summary>Adds a place without asking a person (the service's --add-place). The same folders are refused as in AddPlaceChecked; only a folder that is not there is listed (the inspection reports it as gone).</summary>
    public AddPlaceResult AddPlace(string path, out PlaceRefusal refusal)
    {
        refusal = PlaceRefusal.None;
        string key;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) { refusal = PlaceRefusal.NotFullPath; return AddPlaceResult.Invalid; }
            key = PlaceStore.NormalizeKey(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return AddPlaceResult.Invalid; }
        string[] listed;
        lock (_state) listed = _places.Select(p => p.Path).ToArray();
        if (listed.Contains(key, StringComparer.OrdinalIgnoreCase)) return AddPlaceResult.AlreadyListed;
        refusal = PlaceRules.Check(path, _opt.PlaceRules, listed);
        // a folder that is not made yet may be listed; a drive that does not answer may not
        if (refusal != PlaceRefusal.None && (refusal != PlaceRefusal.NotFound || PlacePaths.IsRootPlace(key))) return AddPlaceResult.Invalid;
        lock (_state)
        {
            if (_places.Any(p => string.Equals(p.Path, key, StringComparison.OrdinalIgnoreCase))) return AddPlaceResult.AlreadyListed;
            _places.Add(new PlaceRuntime(key, PlaceTransitions.Next(PlaceState.P0NotListed, PlaceEvent.AddPlace).State));
            RefreshRoots();
        }
        SavePlaces();
        return AddPlaceResult.Added;
    }

    /// <summary>Most places the list takes (design: "数の上限"; PROVISIONAL value).</summary>
    public const int MaxPlaces = 64;

    public int PlaceLimit => _opt.PlaceLimit ?? MaxPlaces;

    private ServiceCondition ConditionNow()
    {
        List<PlaceSnapshot> snaps;
        ServiceFacts facts;
        lock (_state)
        {
            snaps = _places.Select(p => new PlaceSnapshot(p.State, p.Prior)).ToList();
            facts = new ServiceFacts
            {
                StartupInspectionRunning = _startupRunning,
                UnfinishedSubjects = _stopped.Any(s => !s.IsSettled),
                JudgingDetection = _ringsInFlight > 0,
            };
        }
        return OverallStatusCalculator.Compute(snaps, facts).Condition;
    }

    /// <summary>
    /// "場所を足す" asked by a person (the password was checked by the caller): the folder is checked (PlaceRules), listed, and inspected now
    /// (decoys placed, the record written, the watch started), so the report says what state the place reached. A new detection being judged, or a clean-up, makes it wait.
    /// </summary>
    public AddPlaceReport AddPlaceChecked(string path)
    {
        string[] listed;
        lock (_state) listed = _places.Select(p => p.Path).ToArray();
        var refusal = PlaceRules.Check(path, _opt.PlaceRules, listed);
        if (refusal != PlaceRefusal.None) return new AddPlaceReport(AddPlaceKind.Refused, refusal);
        if (UserOperations.Check(ConditionNow(), UserOperation.AddPlace) is Availability.Waits or Availability.Refused or Availability.NotApplicable)
            return new AddPlaceReport(AddPlaceKind.Busy);
        string key = PlaceStore.NormalizeKey(path);
        lock (_state)
        {
            if (_places.Any(p => string.Equals(p.Path, key, StringComparison.OrdinalIgnoreCase))) return new AddPlaceReport(AddPlaceKind.AlreadyListed);
            if (_places.Count >= PlaceLimit) return new AddPlaceReport(AddPlaceKind.TooMany);
        }
        switch (AddPlace(key, out var why))
        {
            case AddPlaceResult.AlreadyListed: return new AddPlaceReport(AddPlaceKind.AlreadyListed);
            case AddPlaceResult.Invalid: return new AddPlaceReport(AddPlaceKind.Refused, why);   // it changed between the two looks
        }
        InspectPlace(key);
        PlaceState? state;
        lock (_state) state = _places.FirstOrDefault(p => string.Equals(p.Path, key, StringComparison.OrdinalIgnoreCase))?.State;
        return new AddPlaceReport(AddPlaceKind.Added, State: state);
    }

    /// <summary>
    /// "場所を外す" asked by a person (the password was checked by the caller). Not for a place being guarded after a detection or cleaned (P5 / P6), and in an alert only for
    /// places that failed inspection (UserOperations). The watch is let go first; then only the decoys that still match the record are taken away (DecoyRemover); then the
    /// place leaves the list. Decoys that were kept are written to the record's side file (the ledger file's name + ".left") and named in the report; they are never removed
    /// by guessing. PROVISIONAL: with no usable record nothing is taken away and the place just leaves the list (the design lists this as its own case).
    /// </summary>
    public RemovePlaceReport RemovePlace(string path)
    {
        string key;
        try { key = PlaceStore.NormalizeKey(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return new RemovePlaceReport(RemovePlaceKind.NotListed); }
        lock (_resolve)
        lock (_inspect)
        {
            PlaceRuntime? p;
            lock (_state) p = _places.FirstOrDefault(x => string.Equals(x.Path, key, StringComparison.OrdinalIgnoreCase));
            if (p is null) return new RemovePlaceReport(RemovePlaceKind.NotListed);

            // R28: the locks and the change notices go first (the decoys are ours to take away only without them), and only through TryDetach: the answers "busy" / "not allowed" (the person's operation rules, and
            // whether the place can still take the removal) are decided in the same _state section as the place's count and the seal, so a ring that was already being handled cannot move the place meanwhile.
            RemovePlaceKind? deny = null;
            var detached = TryDetach(p, () =>
            {
                var cond = ConditionNow();
                if (UserOperations.Check(cond, UserOperation.RemovePlace) is Availability.Waits or Availability.WaitsThenDecide) { deny = RemovePlaceKind.Busy; return false; }
                if (!UserOperations.CanRemovePlace(cond, p.State)) { deny = RemovePlaceKind.NotAllowed; return false; }
                if (!PlaceTransitions.Next(p.State, PlaceEvent.RemovePlace).Accepted) { deny = RemovePlaceKind.Busy; return false; }
                return true;
            });
            if (deny is { } denied) return new RemovePlaceReport(denied);
            if (!IsOff(detached)) return new RemovePlaceReport(RemovePlaceKind.Busy);   // a ring or an answer is still on this place: its decoys and the list are left as they are

            RemovePlaceReport rep = TakeAwayDecoys(p);

            lock (_state)
            {
                var t = PlaceTransitions.Next(p.State, PlaceEvent.RemovePlace);
                if (!t.Accepted)
                {
                    Note(p.Path + ": a detection came in during the removal; the place stays in the list");
                    return rep with { Kind = RemovePlaceKind.Busy, Why = RemovePlaceWhy.DetectionCameIn };
                }
                Moved(p, p.State, PlaceEvent.RemovePlace, t.State);
                p.State = t.State;
                p.Ledger = null;
                _places.Remove(p);
                RefreshRoots();
            }
            SavePlaces();
            return rep;
        }
    }

    // call under _inspect, with the watch of p already dropped
    private RemovePlaceReport TakeAwayDecoys(PlaceRuntime p)
    {
        string lf = _opt.LedgerFileFor(p.Path);
        var load = LedgerStore.Load(lf);
        if (load.Status == LedgerLoadStatus.Missing) return new RemovePlaceReport(RemovePlaceKind.RemovedNothingTaken, Why: RemovePlaceWhy.NoRecord);
        if (load.Status == LedgerLoadStatus.Corrupt)
        {
            Note(p.Path + ": the decoy record is unusable: " + load.Problem);
            return new RemovePlaceReport(RemovePlaceKind.RemovedNothingTaken, Why: RemovePlaceWhy.RecordUnreadable);
        }
        if (!string.Equals(PlaceStore.NormalizeKey(load.Ledger!.Root), p.Path, StringComparison.OrdinalIgnoreCase))
        {
            Note(p.Path + ": the decoy record belongs to " + load.Ledger.Root);
            return new RemovePlaceReport(RemovePlaceKind.RemovedNothingTaken, Why: RemovePlaceWhy.RecordOfAnotherPlace);
        }
        if (!Directory.Exists(p.Path))
        {
            Note(p.Path + ": the place is gone; no decoys taken away (the record is kept)");
            return new RemovePlaceReport(RemovePlaceKind.RemovedNothingTaken, Why: RemovePlaceWhy.PlaceNotFound);
        }
        RemoveOutcome o;
        try { o = DecoyRemover.RemoveMatching(p.Path, load.Ledger); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Note(p.Path + ": taking the decoys away failed: " + e.GetType().Name + ": " + e.Message);
            return new RemovePlaceReport(RemovePlaceKind.RemovedNothingTaken, Why: RemovePlaceWhy.RemovalFailed);
        }
        try
        {
            if (o.Kept.Count > 0) LedgerStore.Save(lf + ".left", o.Remaining);
            File.Delete(lf);   // the record of what was taken away goes with it; what was kept is in the side file
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Note(p.Path + ": could not update the decoy record after the removal: " + e.Message);
        }
        if (o.Kept.Count > 0) Note(p.Path + ": " + o.Kept.Count + " decoy item(s) kept (" + string.Join("; ", o.Kept.Take(3).Select(k => k.Rel + " " + k.Reason)) + ")");
        return new RemovePlaceReport(o.Kept.Count > 0 ? RemovePlaceKind.RemovedWithLeftovers : RemovePlaceKind.Removed, o.Removed.Count, o.AlreadyGone.Count, o.Kept);
    }

    private void SavePlaces()
    {
        lock (_io)
        {
            List<PlaceEntry> entries;
            lock (_state) entries = _places.Select(p => new PlaceEntry(p.Path, p.State)).ToList();
            try { PlaceStore.Save(_opt.PlacesFile, new PlaceList(PlaceList.CurrentFormat, entries)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not save the places list: " + e.Message); }
        }
    }

    // ---- inspection ----

    /// <summary>The inspection at start: every place that is in P1. Until it ends the whole product is "点検" (S2) and unlisted-state places count as unknown.</summary>
    public void RunStartupInspection()
    {
        try
        {
            ArmCleaningGuards();   // first: the places that are guarding an alert must not wait for the (slow) inspections of the others
            List<PlaceRuntime> list;
            lock (_state) list = _places.Where(p => p.State == PlaceState.P1Inspecting).ToList();
            foreach (var p in list) InspectSafe(p);
        }
        finally
        {
            lock (_state) _startupRunning = false;
        }
        SavePlaces();
    }

    /// <summary>Inspects one place that was just added (P1).</summary>
    public void InspectPlace(string path)
    {
        string key = PlaceStore.NormalizeKey(path);
        PlaceRuntime? p;
        lock (_state) p = _places.FirstOrDefault(x => string.Equals(x.Path, key, StringComparison.OrdinalIgnoreCase));
        if (p is null) return;
        lock (_state) { if (p.State != PlaceState.P1Inspecting) return; }
        InspectSafe(p);
        SavePlaces();
    }

    /// <summary>The periodic / redo inspection: P2, P3, P4 and P7 places go back to P1 and are inspected while the watch goes on. P5 and P6 are not inspected; a P6 place without a watch (after a restart) gets its guard back (ArmCleaningGuards).</summary>
    public void InspectPeriodic()
    {
        ArmCleaningGuards();   // a P6 place that could not be guarded at start (or has lost its watch) is tried again
        List<PlaceRuntime> list = new();
        lock (_state)
        {
            foreach (var p in _places)
            {
                // R28: a place that is at work (a ring handled, an answer running) or whose watch has a ring open is not inspected now; the next periodic inspection tries it again.
                if (PlaceWorking(p)) continue;
                var t = PlaceTransitions.Next(p.State, PlaceEvent.RecheckRequested);
                if (!t.Accepted) continue;
                void Move()
                {
                    _opt.BeforePeriodicMove?.Invoke(p.Path);
                    p.Prior = p.State is PlaceState.P2Watching or PlaceState.P3PartialGap ? p.State : null;
                    p.State = t.State;
                    _opt.AfterPeriodicMove?.Invoke(p.Path);
                }
                // "no ring is open (K1)" and the move to P1 are one step against the watch's making of a ring (RunIfNoOpenEpisode, under its _gate; the order is _state then _gate): a ring is made
                // either before it (the place is left for the next inspection) or after it (the place is P1 and the ring is handled as for any place that is being inspected: its handling counts K2, and
                // every let-go of the inspection asks the count and the seal).
                if (p.Watch is { } pw) { if (!pw.RunIfNoOpenEpisode(Move)) continue; }
                else Move();
                list.Add(p);
            }
        }
        foreach (var p in list) InspectSafe(p);
        SavePlaces();
    }

    private void InspectSafe(PlaceRuntime p)
    {
        PlaceEvent ev;
        lock (_inspect)
        {
            try { ev = Evaluate(p); }
            catch (Exception e)
            {
                // The service must not die over one place: report it as a place that cannot be inspected.
                Note("inspection of " + p.Path + " failed: " + e.GetType().Name + ": " + e.Message);
                ev = PlaceEvent.InspectionCannotPlace;
            }
            lock (_state)
            {
                var t = NextGuarded(p, ev); // a ring that came in meanwhile (P6) is not overwritten: the pair is rejected (and P6 is left only with the count at 0)
                if (t.Accepted) { Moved(p, p.State, ev, t.State); p.State = t.State; }
                p.Prior = null;
                p.LastChecked = _now();
            }
        }
    }

    /// <summary>docs/10 1-1 for the items this stage has: the place exists / is writable / decoys can be placed / the record matches / locks are held / change notices arrive.</summary>
    private PlaceEvent Evaluate(PlaceRuntime p)
    {
        _opt.OnEvaluateStart?.Invoke(p.Path);
        if (!(_opt.PlaceExists?.Invoke(p.Path) ?? Directory.Exists(p.Path)))
        {
            // R28: the watch is let go (and the place called gone) only while the place is still the one being inspected (P1: not rung to P6 meanwhile) and has nothing in hand.
            var vanish = TryDetach(p, () => p.State == PlaceState.P1Inspecting);
            if (!IsOff(vanish))
            {
                // The watch stays; the gap is reported (P1 -> P3; a place that rang to P6 meanwhile refuses it and stays P6 with its alert: the clean-up sees the folder is gone).
                Note(p.Path + ": the place is gone, but it has a ring in hand (" + vanish + "): the watch is kept and the place is reported with gaps");
                return PlaceEvent.InspectionHasGaps;
            }
            Note(p.Path + ": the place is gone");
            return PlaceEvent.PlaceVanished;
        }
        // a drive root is tried in the decoy folder, and only once it is known to be ours (before the first placing a folder of that name is the person's)
        bool notOursYet = PlacePaths.IsRootPlace(p.Path) && !File.Exists(_opt.LedgerFileFor(p.Path));
        string? why = _opt.WriteProbe is { } seam ? seam(p.Path) : notOursYet ? null : TryProbeWrite(p.Path);
        if (why is not null)
        {
            Note(p.Path + ": not writable: " + why);
            return PlaceEvent.InspectionCannotPlace; // a watch that already runs keeps running: its decoys still protect
        }

        bool rebuild, rebuildDeferred = false;
        lock (_state) rebuild = p.NotifyFailed && p.Watch is not null;
        if (rebuild)
        {
            // R28: the watch is built anew only through TryDetach, with its precondition (still P1 and still flagged) in the same section as the count and the seal. Not possible now = not rebuilt this time, the flag stays.
            var r = TryDetach(p, () => p.State == PlaceState.P1Inspecting && p.NotifyFailed && p.Watch is not null);
            if (IsOff(r)) lock (_state) p.NotifyFailed = false;
            else { rebuildDeferred = true; Note(p.Path + ": the watch could not be built anew now (" + r + "); a later inspection tries again"); }
        }

        var gaps = new List<string>();
        VerifyReport? report = null;
        DecoyLedger ledger;
        if (p.Watch is null)
        {
            var l = LoadOrPlace(p, out PlaceEvent? fail);
            if (l is null) return fail!.Value;
            ledger = l;
            report = DecoyPlacer.Verify(p.Path, ledger); // reads the data (done before our locks are taken; a read does not break them)
            gaps.AddRange(report.Missing.Select(x => "missing " + x));
            gaps.AddRange(report.Modified.Select(x => "modified " + x));
            if (report.Extra.Count > 0) Note(p.Path + ": " + report.Extra.Count + " other item(s) with a decoy-shaped name (not protected)");
        }
        else
        {
            ledger = p.Ledger!;
            gaps.AddRange(QuickGaps(p.Path, ledger));
            p.Watch.RetakeMissing();
        }

        DecoyWatch? w = p.Watch;
        if (w is null)
        {
            w = StartNewWatch(p, ledger, false, out string? startFailure);
            if (startFailure is not null) gaps.Add(startFailure);
        }
        if (w is not null && w.MissingLockCount is var missing and > 0) gaps.Add(missing + " decoy file(s) without a lock");   // R28-h: counted from the files and the locks as they are now (a lock let go a moment ago is a gap, not retaken by this inspection)
        if (rebuildDeferred) gaps.Add("the change notices stopped and the watch is not built anew yet");   // not "passed": the place waits for its next inspection
        if (gaps.Count > 0) Note(p.Path + ": gaps: " + string.Join("; ", gaps.Take(5)) + (gaps.Count > 5 ? " (+" + (gaps.Count - 5) + ")" : ""));
        return gaps.Count == 0 ? PlaceEvent.InspectionPassed : PlaceEvent.InspectionHasGaps;
    }

    /// <summary>
    /// Builds the place's watch over the given record and starts it (call under _inspect). Null with failure = the reason when the change notices could not be started (the place keeps no watch).
    /// guardAll = the deletion of an ordinary file is a signal too (a place that is P6).
    /// </summary>
    private DecoyWatch? StartNewWatch(PlaceRuntime p, DecoyLedger ledger, bool guardAll, out string? failure)
    {
        failure = null;
        var nw = new DecoyWatch(p.Path, ledger, _opt.MaxHold)
        {
            AfterNoticesOn = _opt.AfterNoticesOn, HoldLimitAtBreak = _opt.MaxHold is null ? HoldLimitNow : null, GuardAll = guardAll,
            Generation = _gen,
            NotOpenOnly = _notOpenOnly,
            PermissionCheck = _book is not null ? _opt.Source?.PermissionCheck : null,   // B95: only with a source that is running
            AfterEpisodeMade = _opt.AfterRingMade is { } made ? ep => made(p.Path, ep) : null,
            AfterRealDeleteReceived = _opt.AfterRealDeleteReceived is { } got ? c => got(p.Path, c) : null,
        };
        nw.Rang += ep => OnRang(p, nw, ep);
        nw.RealDeleted += c => OnRealDeleted(p, nw, c);
        // Registered BEFORE it starts: notices come as soon as they are on, and a ring they make (and the touches after it) is matched to this watch, so it must be the place's watch by then.
        // (Registered after, the touches of that stretch were dropped by the check "is this the place's watch", and the locks were not put back.) Only an inspection sets or clears it, one at a time (_inspect).
        DecoyLedger? priorLedger;
        bool stopping;
        lock (_state)
        {
            stopping = _disposed;   // N29: Dispose already took every watch; one registered after it would be left running
            priorLedger = p.Ledger;
            if (!stopping) { p.Ledger = ledger; p.Watch = nw; p.NotifyFailed = false; }   // a failure flagged before belongs to the watch that is gone; one of this watch comes after this
        }
        if (stopping)
        {
            nw.Dispose();
            failure = "the service is stopping: the watch was not started";
            return null;
        }
        try
        {
            nw.Start();
            // R28: Start throws only for a failure BEFORE the change notices are on (nothing can have rung yet). A failure after that is kept in StartProblem and the watch lives: a ring may already be in hand.
            if (nw.StartProblem is not null) Note(p.Path + ": the watch started with a problem after its change notices were on: " + nw.StartProblem);
            return nw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // R28: this too is let go only through TryDetach (a failure BEFORE the notices were on: no ring, no deletion of this watch can be in hand, so the place's count is not asked, `unstarted`).
            // Still the registered one (identity) and the ledger of before is put back, in the same section.
            if (TryDetach(p, () => ReferenceEquals(p.Watch, nw), unstarted: true, underLock: () => p.Ledger = priorLedger) == DetachResult.PreconditionFailed) nw.Dispose();   // (not the place's watch any more: only the object is thrown away)
            failure = "change notices cannot be received: " + e.Message;
            return null;
        }
    }

    /// <summary>
    /// A place that is P6 and has no watch (the service restarted: Load keeps P6, a restart must not hide an alert) gets its guard back: the locks and change notices over the decoys that are still there,
    /// and the deletion of an ordinary file as a signal (design 02 section 3 item 5). The place stays P6. Nothing is put back and nothing is inspected here: putting decoys back is the clean-up's job (Resolve, I5).
    /// A place that cannot be guarded stays P6 with a note (the alert is not hidden), except one found gone: that is P7, as for any inspection (PlaceVanished). Tried again by every periodic inspection.
    /// </summary>
    private void ArmCleaningGuards()
    {
        List<PlaceRuntime> list;
        lock (_state) list = _places.Where(p => p.State == PlaceState.P6RangCleaning && p.Watch is null).ToList();
        foreach (var p in list) ArmCleaningGuardSafe(p);
    }

    private void ArmCleaningGuardSafe(PlaceRuntime p)
    {
        lock (_inspect)
        {
            lock (_state) { if (_disposed || p.State != PlaceState.P6RangCleaning || p.Watch is not null) return; }   // the clean-up or another arming got here first
            PlaceEvent? ev = null;
            try { ev = ArmCleaningGuard(p); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Note("guarding " + p.Path + " after a restart failed: " + e.GetType().Name + ": " + e.Message);
            }
            if (ev is not { } v) return;
            lock (_state)
            {
                var t = NextGuarded(p, v);   // a P6 place leaves P6 (gone -> P7) only with nothing in its hand
                if (t.Accepted) { Moved(p, p.State, v, t.State); p.State = t.State; }
            }
        }
    }

    private PlaceEvent? ArmCleaningGuard(PlaceRuntime p)
    {
        if (!Directory.Exists(p.Path))
        {
            Note(p.Path + ": the place is gone");
            return PlaceEvent.PlaceVanished;
        }
        var load = LedgerStore.Load(_opt.LedgerFileFor(p.Path));
        if (load.Status != LedgerLoadStatus.Ok)
        {
            Note(p.Path + ": not guarded after the restart: the decoy record is " + (load.Status == LedgerLoadStatus.Missing ? "missing" : "unusable: " + load.Problem));
            return null;
        }
        if (!string.Equals(PlaceStore.NormalizeKey(load.Ledger!.Root), p.Path, StringComparison.OrdinalIgnoreCase))
        {
            Note(p.Path + ": not guarded after the restart: the decoy record belongs to " + load.Ledger.Root);
            return null;
        }
        var w = StartNewWatch(p, load.Ledger, true, out string? failure);
        if (w is null) Note(p.Path + ": not guarded after the restart: " + failure);
        else if (w.LockFailureCount > 0) Note(p.Path + ": guarded after the restart; " + w.LockFailureCount + " decoy file(s) without a lock (missing or held by the other side)");
        return null;
    }

    /// <summary>The record on disk, or a fresh placement when there is none. Never re-places over an existing record (missing decoys are for a person to put back).</summary>
    private DecoyLedger? LoadOrPlace(PlaceRuntime p, out PlaceEvent? fail)
    {
        fail = null;
        string lf = _opt.LedgerFileFor(p.Path);
        var load = LedgerStore.Load(lf);
        if (load.Status == LedgerLoadStatus.Corrupt)
        {
            Note(p.Path + ": the decoy record is unusable: " + load.Problem);
            fail = PlaceEvent.InspectionCannotPlace;
            return null;
        }
        if (load.Status == LedgerLoadStatus.Ok)
        {
            if (!string.Equals(PlaceStore.NormalizeKey(load.Ledger!.Root), p.Path, StringComparison.OrdinalIgnoreCase))
            {
                Note(p.Path + ": the decoy record belongs to " + load.Ledger.Root);
                fail = PlaceEvent.InspectionCannotPlace;
                return null;
            }
            return load.Ledger;
        }
        try
        {
            var placed = DecoyPlacer.Place(p.Path, _opt.Plan);
            LedgerStore.Save(lf, placed.Ledger);
            if (placed.NamesBeforeFirstDecoy.Count > 0)
                Note(p.Path + ": " + placed.NamesBeforeFirstDecoy.Count + " name(s) sort before the first decoy (the head decoys do not protect them)");
            return placed.Ledger;
        }
        catch (DecoyPlacementException e)
        {
            // Half a set is never a place's record: an inspection would find every item of it in order and call the place watched. What was made is taken away again;
            // what could not be is written beside (.left) for the uninstaller, and the next inspection places anew (or says why it cannot).
            try
            {
                if (e.Partial.Entries.Count > 0)
                {
                    var o = DecoyRemover.RemoveMatching(p.Path, e.Partial);
                    if (o.Kept.Count > 0) LedgerStore.Save(lf + "." + Guid.NewGuid().ToString("N")[..8] + ".left", o.Remaining);
                }
            }
            catch (Exception s) when (s is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { Note("could not take the half-made decoys away: " + s.Message); }
            Note(p.Path + ": " + e.Message);
            fail = PlaceEvent.InspectionCannotPlace;
        }
        catch (DirectoryNotFoundException)
        {
            fail = PlaceEvent.PlaceVanished;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Note(p.Path + ": decoys cannot be placed: " + e.Message);
            fail = PlaceEvent.InspectionCannotPlace;
        }
        return null;
    }

    /// <summary>Creates and removes a file in the folder. Null when it worked, else the reason.</summary>
    private static string? TryProbeWrite(string place)
    {
        // nothing bare is put in a drive root: the write is tried where the decoys are (not there = the inspection reports them as missing)
        string dir = PlacePaths.IsRootPlace(place) ? PlacePaths.Under(place, DecoyPlan.HeadName(0)) : place;
        if (dir != place && (!Directory.Exists(dir) || PlacePaths.PassesALink(place, DecoyPlan.HeadName(0)))) return null;
        string probe = Path.Combine(dir, "cccanary_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            fs.WriteByte(0);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return e.Message;
        }
    }

    /// <summary>Existence and size of every record entry, read from the directory (no data is opened).</summary>
    private static IEnumerable<string> QuickGaps(string root, DecoyLedger ledger)
    {
        foreach (var e in ledger.Entries)
        {
            string p = Path.Combine(root, e.Rel);
            if (PlacePaths.PassesALink(root, e.Rel)) { yield return "modified " + e.Rel; continue; }   // what is behind a link is not what was placed
            if (e.IsDirectory) { if (!Directory.Exists(p)) yield return "missing " + e.Rel; continue; }
            var fi = new FileInfo(p);
            if (!fi.Exists) yield return "missing " + e.Rel;
            else if (fi.Length != e.Size) yield return "modified " + e.Rel;
        }
    }

    // ---- R28: a watch is not taken off a place while the place is at work ----

    /// <summary>The result of TryDetach. Detached / NoWatch = the place has no watch now (the caller may go on); the others = nothing was changed.</summary>
    private enum DetachResult { Detached, NoWatch, PreconditionFailed, Busy, SealFailed }

    private static bool IsOff(DetachResult r) => r is DetachResult.Detached or DetachResult.NoWatch;

    /// <summary>The place has something in hand (call under _state): K2 (a ring is being handled: Work) or K4 (the answer thread's reservation: RealRunning).</summary>
    private static bool PlaceWorking(PlaceRuntime p) => p.Work > 0 || p.RealRunning;

    /// <summary>K2 begins (the first line of OnRang, on every path). The whole count is the sum of the places' counts (R28-c): _ringsInFlight moves together.</summary>
    private void BeginWork(PlaceRuntime p) { lock (_state) { p.Work++; _ringsInFlight++; } }

    private void EndWork(PlaceRuntime p) { lock (_state) { p.Work--; _ringsInFlight--; } }

    /// <summary>
    /// The one way a watch is let go of a place (R28: "見張りは、その場所が仕事中の間は外さない"). In ONE _state section: the operation's own precondition (null = none), then the place's count (K2, K4), then the seal attempt of the watch
    /// (K1, K3: inside its own lock, order _state then _gate, never the reverse); only when all pass is p.Watch emptied. The watch is disposed after _state is let go. A failure changes nothing.
    /// A place with no watch passes the first two checks and needs no seal (NoWatch). The one exception to "the place's count is asked" is `unstarted` (a start that failed before the change notices were on, see below).
    /// </summary>
    /// <param name="unstarted">Only for a watch whose change notices never came on (StartNewWatch's failure before them): the place's count is not asked (nothing of this watch can be in hand; the count is of other things) and the place's list of rung decoys is left as it is.</param>
    /// <param name="underLock">Done in the same _state section, after the watch was taken off (the owner's own fields that go with it).</param>
    private DetachResult TryDetach(PlaceRuntime p, Func<bool>? precondition = null, bool unstarted = false, Action? underLock = null) => TryDetachWith(p, precondition, unstarted, underLock, null);

    /// <summary>
    /// TryDetach with N4 fix 2's seal check: <paramref name="sealCheck"/> is asked by the watch's TrySeal under its _gate, after its own ring and deletion checks and before the seal is set (null = none, as before).
    /// A false answer is a refused seal (SealFailed): nothing was changed.
    /// </summary>
    private DetachResult TryDetachWith(PlaceRuntime p, Func<bool>? precondition, bool unstarted, Action? underLock, Func<bool>? sealCheck)
    {
        DetachResult r;
        try { r = TryDetachCore(p, precondition, unstarted, underLock, sealCheck); }
        catch { TellDetach(p, unstarted, "Threw"); throw; }   // the mark is called once per call also when the detach throws (the exception goes on; a mark that throws, OutOfMemoryException aside, does not replace it)
        TellDetach(p, unstarted, r.ToString());
        return r;
    }

    /// <summary>Tests only (AfterDetachTried): one call per TryDetach. A mark that throws does not change the result or the exception of the detach (it is noted, the detach's own result is returned). This step catches every exception except OutOfMemoryException, which goes on; the engine's other catches are their own (the outer catch of the answer thread and InspectSafe have no type filter).</summary>
    private void TellDetach(PlaceRuntime p, bool unstarted, string result)
    {
        try { _opt.AfterDetachTried?.Invoke(p.Path, unstarted, result); }
        catch (Exception e) when (e is not OutOfMemoryException) { Note(p.Path + ": the mark AfterDetachTried threw: " + e.GetType().Name + ": " + e.Message); }
    }

    private DetachResult TryDetachCore(PlaceRuntime p, Func<bool>? precondition, bool unstarted, Action? underLock, Func<bool>? sealCheck)
    {
        DecoyWatch? w;
        lock (_state)
        {
            if (precondition is not null && !precondition()) return DetachResult.PreconditionFailed;
            if (!unstarted && PlaceWorking(p)) return DetachResult.Busy;
            w = p.Watch;
            if (w is null) return DetachResult.NoWatch;
            if (!w.TrySeal(sealCheck)) return DetachResult.SealFailed;
            p.Watch = null;
            if (!unstarted) p.Rung.Clear();
            underLock?.Invoke();
        }
        w.Dispose();
        return DetachResult.Detached;
    }

    /// <summary>The place's next state for an event (call under _state). A transition that leaves P6 is refused while the place is at work (R28: the exit from P6 only with the count at 0).</summary>
    private Transition<PlaceState> NextGuarded(PlaceRuntime p, PlaceEvent ev)
    {
        var t = PlaceTransitions.Next(p.State, ev);
        if (t.Accepted && p.State == PlaceState.P6RangCleaning && t.State != PlaceState.P6RangCleaning && PlaceWorking(p)) return Transition<PlaceState>.Rejected(p.State);
        return t;
    }

    // ---- a ring ----

    /// <summary>
    /// The upper bound of a broken decoy lock, asked at the moment it breaks: the deadline of the attribution (the settings in force; the test override when given) + LockHoldAfterDeadlineMs,
    /// so the answer has its whole deadline and the freeze call before the lock is let go by its timer. Without attribution nobody is frozen: the lock's own default.
    /// </summary>
    private TimeSpan HoldLimitNow() =>
        _book is { } b ? (_opt.AttributionWait ?? TimeSpan.FromMilliseconds(b.Settings.DeadlineMs)) + TimeSpan.FromMilliseconds(AttributionSettings.LockHoldAfterDeadlineMs)
                       : DecoyLock.DefaultMaxHold;

    /// <summary>What an answer may do to the broken locks of the given decoys: set their bound (only where the engine owns the bound; a fixed MaxHold of the options wins) and let them go after the freeze calls.</summary>
    private RingHold HoldOf(DecoyWatch w, IReadOnlyList<string> rels) =>
        new(d => { if (_opt.MaxHold is null) foreach (var r in rels) w.SetHoldLimit(r, d); },
            () => { foreach (var r in rels) w.ReleaseBrokenLock(r); });

    private void OnRang(PlaceRuntime p, DecoyWatch w, RingEpisode ep)
    {
        BeginWork(p);   // R28-a: K2 begins at the first line, on every path (the tail and the failure of the notices too); EndWork is the last thing the handling does
        bool rearm = false;
        bool answered = false;   // N4 fix 1: the touch was put in the list of detections by an answer (Absorb), or by ObserveUnanswered when nothing answered it
        HistoryEpisode? record = null;   // 1.4
        try
        {
            _opt.OnEpisode?.Invoke(ep);
            if (ep.Source == RingSource.ChangeFailure)
            {
                // The change notices were lost: not a detection by itself. Inspect again soon and build the watch anew.
                lock (_state) { p.NotifyFailed = true; _freshTouches++; }
                try { _wake.Release(); } catch (ObjectDisposedException) { }   // before the record: a record that cannot be written must not lose the request
                WriteRing(p, ep);
                return;   // (the episode is ended below, in finally: the decoys touched meanwhile are rings, and are raised again there)
            }
            // A decoy that already rang and was not put back under a lock: usually the tail of that same incident (the delete's own notices after the hold, a write after a write), not a new ring.
            // But it can as well be another opponent's touch of the same decoy, and the decoy does not say which: it is not dropped but answered (who did it is looked up in the record; the same
            // opponent is already listed and frozen, so it adds nothing; a new one is frozen). It goes in the place's queue of answers, together with the tick of the first ring of that decoy.
            bool tail; long ringTs = 0;
            lock (_state)
            {
                tail = ep.Rel is not null && !p.Rung.TryAdd(ep.Rel, ep.FirstTimestamp);
                if (tail) ringTs = p.Rung[ep.Rel!];
                else _freshTouches++;
            }
            if (tail) { EnqueueTouches(p, w, new[] { (ep.Rel!, ep.FirstTimestamp, (long?)ringTs) }, 0); return; }
            rearm = true;
            lock (_state)
            {
                SplitHistoryIfOver();   // 1.4
                // 1.4.1: only the first ring of a new detection can make it "only opened" (before the place goes to P6 below). A ring of another place that is open now counts from its own beginning.
                if (DetectionOver())
                {
                    _openFirst = ep.Source == RingSource.Lock && ep.Lock is { IsWriteOpenOnly: true };
                    _openBase = _places.Aggregate(ep.NotOpenOnlyBefore, (low, x) => x.Watch?.Current is { } open ? Math.Min(low, open.NotOpenOnlyBefore) : low);
                }
                Recording(h => { h.Place(p.Path); h.Rang(); h.Judging++; record = h; });   // 1.4: a detection begins (or goes on)
                var t = PlaceTransitions.Next(p.State, PlaceEvent.DecoyTriggered);
                if (t.Accepted) { Moved(p, p.State, PlaceEvent.DecoyTriggered, t.State); p.State = t.State; }
                else Note(p.Path + ": a ring came in state " + p.State + " (no transition)");
                // From now until the clean-up the deletion of an ordinary file here is a signal too (design 02 section 3 item 5). Set before the answer below: that can take seconds.
                if (p.State == PlaceState.P6RangCleaning) w.GuardAll = true;
            }
            StopOutcome? outcome = null;
            if (_responder is { } resp && ep.Rel is not null)
            {
                try
                {
                    uint? access = ep.Lock is { ModesProvided: true, AccessMode: uint a } ? a : null;
                    // N4 fix 5: the time of the ring is made ONCE: the matching and the later reading of the history (AnswerWithSourceState) are asked about the same time (the clock moves between two calls of RingTime).
                    var asked = new[] { (Path.Combine(p.Path, ep.Rel), RingTime(ep)) };
                    outcome = AnswerWithSourceState(asked, down => resp.Respond(asked, access, _opt.AttributionWait, hold: HoldOf(w, new[] { ep.Rel }), sourceNotReading: down));
                    Absorb(outcome, () => answered = true);
                    answered = true;
                    if (outcome.Error is not null) Note("attributing / stopping stopped midway: " + outcome.Error);
                    if (outcome.DescendantsNotReached > 0) Note("descendants not frozen or branches not walked (a live child could not be read, or a limit was reached: " + StopResponder.DefaultMaxDescendants + " descendants, the same number of ended relays, or the depth): " + outcome.DescendantsNotReached + " (a live descendant left out, or a relay with children below it that was not walked: such a branch may have no live process)");   // B44
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Note("attributing / stopping failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
            // N4 fix 1 (design D2: the owner is not known when ETW is not running, and when the answer could not be given): no answer, no matter why (no source of the history, the source did not start, the answer threw), is
            // still a detection that needs the person's acknowledgement. Done inside this ring's K2 (EndWork is below), so a clean-up that looks at the places sees the ring being judged until this is put in the list.
            if (!answered && ep.Rel is not null) { ObserveUnanswered(0, p.Path); answered = true; }
            SavePlaces();
            SaveStopped();   // B72: after the place's state: a list of frozen processes on the disk always comes with a place that is on guard
            WriteRing(p, ep, outcome);
        }
        catch (Exception e)
        {
            // This runs on a worker thread of the watch: it must never throw.
            if (!answered && ep.Rel is not null && ep.Source != RingSource.ChangeFailure) ObserveUnanswered(0, p.Path);   // N4 fix 1: a ring that no answer was made for is a detection that needs an acknowledgement
            Note("handling a ring failed: " + e.GetType().Name + ": " + e.Message);
        }
        finally
        {
            // R28-a: every step of the clean-up is taken on its own (one that throws does not skip the next), and the count is given back last, whatever happened.
            try
            {
                // The ring has been answered: let the next ring in, and put the locks back on the decoys that are still there (a thread of its own, see ScheduleRearm).
                // The place stays P6 (nothing inspects it); the answer to a later ring is its own record line and, for a new opponent, its own freeze.
                CleanupStep("putting the locks back", () => { if (rearm) ScheduleRearm(p, w); });
                // The decoys touched while this ring was being answered (the same one again, or others) are answered next, in the place's queue: before this ring stops counting as being judged.
                FollowUps follows = FollowUps.None;
                CleanupStep("acknowledging the ring", () => { follows = w.Acknowledge(); });
                CleanupStep("the mark after the acknowledge", () => _opt.AfterAcknowledge?.Invoke(p.Path, ep));
                // The notices failed while this episode was handled: recorded, the place flagged, a new watch built by the inspection that follows (as for a failure that comes alone).
                CleanupStep("recording the failure of the notices", () => { if (follows.Failure is not null) NoteChangeFailure(p, follows); });
                CleanupStep("answering the touches that came meanwhile", () =>
                {
                    if (ep.Source == RingSource.ChangeFailure)
                    {
                        // This episode was a failure, not a ring: the decoys touched meanwhile have not been answered by anyone, so each is a ring of its own (the first starts a new episode).
                        if (follows.Items.Count > 0 || follows.Dropped > 0) lock (_state) _freshTouches++;
                        if (follows.Items.Count > 0) w.Reraise(follows);
                    }
                    else if (follows.Items.Count > 0 || follows.Dropped > 0)
                        EnqueueTouches(p, w, follows.Items.Select(f => (f.Rel, f.Ts, string.Equals(f.Rel, ep.Rel, StringComparison.OrdinalIgnoreCase) ? (long?)ep.FirstTimestamp : null)).ToList(), follows.Dropped);
                });
                CleanupStep("the detection record", () => { if (record is not null) lock (_state) record.Judging--; });   // 1.4: after the touches above were put in the queue (the place is then on guard)
            }
            finally { EndWork(p); }
        }
    }

    /// <summary>One step of the end of a ring's handling: an error is noted and does not stop the steps after it.</summary>
    private void CleanupStep(string what, Action step)
    {
        try { step(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Note("handling a ring: " + what + " failed: " + e.GetType().Name + ": " + e.Message); }
    }

    /// <summary>The change notices failed while a ring was being answered: the same as a failure that comes alone (OnRang), recorded from what the watch kept.</summary>
    private void NoteChangeFailure(PlaceRuntime p, FollowUps f)
    {
        lock (_state) { p.NotifyFailed = true; _freshTouches++; }
        try { _wake.Release(); } catch (ObjectDisposedException) { }
        AppendRing(new RingRecord(_now() - Stopwatch_Elapsed(f.FailureTs), p.Path, "", "", RingSource.ChangeFailure.ToString(), null, null, Array.Empty<string>(), null, f.Failure));
    }

    /// <summary>Puts the answer to a ring in the list of opponents (and the last attribution word).</summary>
    /// <param name="taken">N4 fix 2: called once the answer is in the lists, before anything that can throw after it (the caller records "answered" there).</param>
    /// <returns>True when the answer put someone new in the list (or a better answer for one that was listed as not frozen).</returns>
    internal bool Absorb(StopOutcome outcome, Action? taken = null)
    {
        bool added = false;
        var demoted = new List<StoppedParty>();
        var facts = HistoryFactsOf(outcome);   // 1.4: read before the lock
        lock (_state)
        {
            _lastAttribution = outcome.Kind.ToString();
            if (outcome.Kind == AttributionKind.Multiple) _openFirst = false;   // 1.4.1: what the other ones asked for is not known
            // N4 fix 5: the reading of the history that comes after the answer (the source stopped / a stretch registered since the answer began) is made HERE, in the same _state section that puts the detection in the list: nothing can be registered between the
            // last reading and the list. (Its order of locks: _state, then the book's gate and the source's own reads; neither takes _state.)
            var reasons = EffectiveAckReasons(outcome);
            if (reasons != AckReason.None) _acks.Observe(reasons, outcome.Parties.Select(IdOf), outcome.DescendantsNotReached, outcome.NotReached);   // N4: a detection that needs the person's acknowledgement (also with no opponent listed)
            // A new detection after everything before it was settled starts a fresh list.
            if (_stopped.Count > 0 && _stopped.All(s => s.IsSettled)) { _stopped.Clear(); _rowVer.Clear(); }
            Recording(h => RecordAnswer(h, facts, (reasons & ~AckReason.LeftUnstopped) != AckReason.None));   // 1.4
            foreach (var party in outcome.Parties)
            {
                // The same process (PID and start time) that is already listed and not settled is not listed again. Its row shows the result of the LATEST check of the freeze (Frozen and Note);
                // who and why it was listed (name, role) stay as they were first. A row that was confirmed frozen and now is not confirmed is the one thing that is taken back: it is recorded below.
                int at = _stopped.FindIndex(s => !s.IsSettled && IdOf(s).Equals(IdOf(party)));
                if (at < 0)
                {
                    // B63-1: a part of the console window is not added to the screen's list (it would be counted as "not stopped" and would hold the clean-up). The answer still counts as having brought someone new.
                    if (!party.IsScreenPart) { _stopped.Add(party); _rowVer[IdOf(party)] = ++_rowVerSeq; Recording(h => h.Party(IdOf(party), party, party.Frozen)); }   // 1.4
                    added = true; continue;
                }
                var was = _stopped[at];
                if (party.Frozen && !was.Frozen) added = true;   // a better answer for one that was listed as not frozen
                if (was.Frozen && !party.Frozen) demoted.Add(party);
                _stopped[at] = was with { Frozen = party.Frozen, Note = party.Note, IdentityUnconfirmed = party.IdentityUnconfirmed, PutInJob = party.PutInJob ?? was.PutInJob };
                _rowVer[IdOf(party)] = ++_rowVerSeq;
                var row = _stopped[at];
                Recording(h => h.Party(IdOf(row), row, row.Frozen));   // 1.4
            }
        }
        // N4 fix 2: from here the answer IS in the lists (the detection with its reasons, the opponents). A failure below (the record of a freeze that could not be confirmed again) must not be read by the caller as
        // "no answer was made" (that would add a second reason, or hand the touches back as not looked at): the caller's mark is set first.
        taken?.Invoke();
        _opt.AfterAbsorbed?.Invoke();
        foreach (var d in demoted)
            AppendRing(new RingRecord(_now(), "", "", "", "FreezeRecheck", null, null, Array.Empty<string>(), null,
                "pid " + d.Pid + " (" + d.Name + "): an earlier answer confirmed the freeze; the latest check could not (" + (d.Note ?? "no reason given") + ")", null, new[] { d }));
        return added;
    }

    /// <summary>
    /// N4 fix 1 (design D2): a touch of a decoy (or an ordinary file in P6) that no answer was made for (no source of the history / it did not start / the answer threw / the worker failed with the touches in hand) is a detection whose owner
    /// is not known: it is put in the list of detections that need the person's acknowledgement with no opponent. dropped &gt; 0 = some of the touches were not looked at either (the same reason as an answer that was given with some not seen).
    /// Nobody is frozen by it (there is no record of processes to find the registered agents in). The detection is the open one: an earlier acknowledgement of the same class and list stays valid (the same as for an answer).
    /// </summary>
    private void ObserveUnanswered(int dropped, string place)
    {
        lock (_state)
        {
            _acks.Observe(AckReason.MainUnknown | (dropped > 0 ? AckReason.UnseenTouches : AckReason.None), Array.Empty<ProcessIdentity>());
            Recording(h => { h.Place(place); h.Verdict(HistoryFacts.NotKnown); });   // 1.4
        }
    }

    /// <summary>
    /// N4 fix 2 (design D2: "ETW が動かない", also when it stopped after the start): the answer to a touch is made over the record the source wrote; while the reader of the source is not reading the record may lack the very
    /// events of this touch, whatever it still says (a decided, even a unique, owner is then not trusted: the person's acknowledgement is needed). Asked before the answer and after it (the reader can stop while the answer waits
    /// for the record); either one is enough. Who is frozen is what the answer decided, plus (B49a) the live registered agents when the reader was not reading before it began (the first ask is passed to the answer), and the reason is added. A source that cannot tell says nothing (the default). A source that throws when asked is taken as "not reading".
    /// </summary>
    private StopOutcome AnswerWithSourceState(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, Func<bool, StopOutcome> respond)
    {
        // N4 fix 3 / 5: the reader can also stop AND come back while the answer waits (both asks then say "reading"); the supervisor registers the stretch the session was down in before it restarts, so the registrations are counted
        // before (here) and again where the answer is put in the lists (EffectiveAckReasons, with the window the answer's matching used): a stretch registered meanwhile that touches the times of this answer is a hole the answer did not see.
        // Every place that decides from something read earlier does it this way: the tally is read before, and read again in the section that decides (see AnyWatchNotIdle, Resolve).
        var lossMark = _book?.CurrentLossMark ?? default;   // B45-2: the registrations and the taking-outs, read together
        bool before = SourceNotReading();
        var o = respond(before);   // B49a: the one ask made before the answer decides both who is frozen (the registered agents are added when the reader is not reading) and the reason below
        if (before) return o with { AckReasons = o.AckReasons | AckReason.MainUnknown };   // already "not known": nothing more to ask
        return o with { LateMiss = win => SourceNotReading() || (_book is { } b && b.LossMissedSince(lossMark, touched, win ?? b.Settings)) };
    }

    /// <summary>
    /// N4 fix 5: the reasons of an answer as they stand at the place where it is put in the lists: the reasons it came with, and the reading of the history made now (LateMiss, with the window the answer used). A reading that throws is "not known".
    /// Called under _state; the source's EndedWhy must only read a flag (the real one does).
    /// </summary>
    internal AckReason EffectiveAckReasons(StopOutcome o)
    {
        var r = o.AckReasons;
        if (o.LateMiss is { } late)
        {
            bool miss;
            try { miss = late(o.Window); }
            catch (Exception e) when (e is not OutOfMemoryException) { miss = true; }
            if (miss) r |= AckReason.MainUnknown;
        }
        return r;
    }

    private bool SourceNotReading()
    {
        try { return _opt.Source?.EndedWhy is not null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }

    // ---- an ordinary file deleted while the place is P6 ----

    /// <summary>
    /// PROVISIONAL (仮置き): the most deleted files one answer looks at; more in the same stretch are only counted. Basis: the answer needs the paths only to find the processes that deleted them
    /// (the record is searched once for the whole batch), and a storm of hundreds of deletions by one process names that process in its first ones. Not measured against a real storm yet.
    /// </summary>
    internal const int RealBatchMax = 256;

    /// <summary>
    /// PROVISIONAL (仮置き): the most touches kept waiting for the place's next answers. Basis: one answer looks at RealBatchMax of them and the rest wait for the next round (nothing is thrown away at that step);
    /// this only keeps memory bounded when a storm is deleting faster than answers run (a frozen opponent stops making them). Touches beyond it are counted and the answer that comes treats them as not seen
    /// (the live registered agents are frozen as well: "who did it" is not known). Not measured against a real storm yet.
    /// </summary>
    internal const int RealPendingMax = 65_536;

    /// <summary>How many answers to ordinary-file deletions have run, and the most that ran at the same moment (one per place at most; a diagnostic for tests).</summary>
    public (int Responses, int MaxConcurrent) RealResponseStats => (Volatile.Read(ref _realResponses), Volatile.Read(ref _realMaxActive));
    private int _realResponses, _realActive, _realMaxActive, _followResponses;
    /// <summary>How many answers to touches of decoys (after a ring, or while one was answered) have run (a diagnostic for tests).</summary>
    public int FollowResponses => Volatile.Read(ref _followResponses);

    /// <summary>True while a ring or a queued answer (ordinary files, touched decoys) is being judged: a settlement asked for now is "busy" (a diagnostic for tests).</summary>
    public bool AnswersRunning { get { lock (_state) return _ringsInFlight > 0; } }

    /// <summary>Tests only: nothing of the engine's is in hand, read in ONE _state section (so a read cannot fall between two moments): no answer or handling running (the whole count, each place's K2 and K4), no record of unanswered touches being made (_recording, the engine's own count), no ring open and no received deletion not handed over (K1, K3 of ALL watches at once: DecoyWatch.AllIdleForTest, order _state then the gates); `rearm` adds the locks-again loops.</summary>
    internal bool QuietForTest(bool rearm = false)
    {
        lock (_state)
        {
            if (_ringsInFlight != 0 || _recording != 0) return false;   // _recording is the engine's: a place that was taken off the list while its worker still records is not missed
            foreach (var p in _places)
            {
                if (p.Work != 0 || p.RealRunning || (rearm && p.Rearming)) return false;
            }
            // K1 and K3 of every watch, read with all their gates held at once (R28 stage 2: not one reading per watch)
            return DecoyWatch.AllIdleForTest(_places.Where(p => p.Watch is not null).Select(p => p.Watch!).ToList());
        }
    }

    /// <summary>
    /// A deletion of an ordinary file reached the watch (on the change watcher's thread: nothing slow here). Only a place in P6 takes it. It is noted down and one answer thread per place
    /// is started; deletions that come while an answer runs are collected for the next one (a storm of deletions is answered in a few rounds, not once per file).
    /// The answer counts as "a ring being judged" from the first deletion until nothing is pending, so a settlement waits for it.
    /// </summary>
    private void OnRealDeleted(PlaceRuntime p, DecoyWatch w, DecoyChange c)
    {
        bool start = false;
        lock (_state)
        {
            if (_disposed || p.State != PlaceState.P6RangCleaning || !ReferenceEquals(p.Watch, w)) return;
            Recording(h => { h.Place(p.Path); h.Rang(); });   // 1.4
            AddPending(p, c.Rel, c.Timestamp, false, null);
            if (!p.RealRunning) { p.RealRunning = true; _ringsInFlight++; start = true; }
        }
        if (start) Task.Run(() => RealLoop(p));
    }

    /// <summary>Notes one touch down for the place's next answer (the caller holds _state). Beyond RealPendingMax it is only counted, and the answer that comes treats the counted ones as not seen.</summary>
    private void AddPending(PlaceRuntime p, string rel, long ts, bool decoy, long? ringTs)
    {
        bool kept = p.RealPending.Count < (_opt.RealPendingLimit ?? RealPendingMax);
        if (!kept || !decoy || !p.Rung.ContainsKey(rel)) _freshTouches++;   // B69: an ordinary file, a decoy that has not rung, or one that is only counted
        if (kept) p.RealPending.Add((rel, ts, decoy, ringTs)); else p.RealDropped++;
    }

    /// <summary>
    /// Touches of decoys that came while a ring was being answered, or after it before the lock was put back: answered like the deletions of ordinary files (the place's queue, one answer at a time,
    /// those that come meanwhile gathered into the next one). Only a place in P6 with this watch takes them. dropped = touches that were not kept (counted by the watch).
    /// </summary>
    private void EnqueueTouches(PlaceRuntime p, DecoyWatch w, IReadOnlyList<(string Rel, long Ts, long? RingTs)> touches, int dropped)
    {
        bool start = false;
        lock (_state)
        {
            if (_disposed || p.State != PlaceState.P6RangCleaning || !ReferenceEquals(p.Watch, w)) return;
            if (touches.Count > 0 || dropped > 0) Recording(h => { h.Place(p.Path); h.Rang(); });   // 1.4
            foreach (var t in touches) AddPending(p, t.Rel, t.Ts, true, t.RingTs);
            p.RealDropped += dropped;
            if (dropped > 0) _freshTouches++;
            if (!p.RealRunning && (p.RealPending.Count > 0 || p.RealDropped > 0)) { p.RealRunning = true; _ringsInFlight++; start = true; }
        }
        if (start) Task.Run(() => RealLoop(p));
    }

    private void RealLoop(PlaceRuntime p)
    {
        // What is in this worker's hand (outside the queue): the outer catch below counts it too (R28-d). The list is not allocated before the try (an allocation that fails there would end the worker with the
        // reservation still held), and the hand is emptied with Clear, never with a new list (an allocation that fails there would count what was answered again, or lose what was handed on).
        List<(string Rel, long Ts, bool Decoy, long? RingTs)>? batch = null; int dropped = 0;
        // What the "service ends" branch took out of the queue and has not recorded yet (it is visible to the outer catch: a record that throws must not lose it).
        int endWaiting = 0, endCounted = 0; string? endFirst = null;
        bool endHeld = false;   // the end branch holds a reservation of _recording that its record has not given back yet (an exception hands it to the outer catch, which does not count it again)
        try
        {
            batch = new();
            while (true)
            {
                batch.Clear(); dropped = 0;
                _opt.OnRealRound?.Invoke(p.Path);   // tests only
                bool ended = false; int left = 0, leftCounted = 0; string? firstLeft = null;
                lock (_state)
                {
                    if (_disposed)
                    {
                        // The service ends: what waits will never be answered. It is counted in the ring record below (not thrown away silently).
                        ended = true; left = p.RealPending.Count; leftCounted = p.RealDropped; firstLeft = left > 0 ? p.RealPending[0].Rel : null;
                        p.RealPending.Clear(); p.RealDropped = 0; p.RealRunning = false; _ringsInFlight--;
                        if (left + leftCounted > 0) { RecordingIfOpen(h => h.Verdict(HistoryFacts.NotKnown)); _recording++; endWaiting = left; endCounted = leftCounted; endFirst = firstLeft; endHeld = true; }   // counted in the section that gives the reservation back (QuietForTest); given back after the record below; kept in the outer variables until the record is made
                    }
                    else if (p.RealPending.Count == 0 && p.RealDropped == 0)
                    {
                        p.RealRunning = false; _ringsInFlight--;
                        return;
                    }
                    else
                    {
                        // One answer looks at the first RealBatchMax; the rest stay for the next round (they are looked at, not thrown away). The touches that did not fit the queue at all are counted
                        // and go with the round that comes next: that answer says "some were not seen". (Counted with nothing kept can be: an answer that failed adds its own touches to the count.)
                        int take = Math.Min(p.RealPending.Count, _opt.RealBatchLimit ?? RealBatchMax);
                        batch = p.RealPending.GetRange(0, take); p.RealPending.RemoveRange(0, take);
                        dropped = p.RealDropped; p.RealDropped = 0;
                    }
                }
                if (ended)
                {
                    if (left + leftCounted > 0)
                    {
                        // No finally: when the record throws, the reservation is NOT given back here (the count would be 0 until the outer catch takes its own): it goes on to the outer catch (endHeld), which gives it back after ITS record.
                        RecordUnanswered(p, left, leftCounted, firstLeft); endWaiting = 0; endCounted = 0; endFirst = null;
                        lock (_state) { _recording--; endHeld = false; }
                    }
                    return;
                }
                _opt.AfterRealBatchTaken?.Invoke(p.Path);   // tests only
                bool taken = false;   // N4 fix 2: this answer is in the lists (Absorb, or the detection with no owner) before the exception below, whatever it was
                try { RespondToReal(p, batch, dropped, () => taken = true); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // One answer failed. The touches waiting behind it stay in the queue and are answered; the ones of this answer were not looked at, so they are counted as not seen
                    // (the next answer then freezes the registered agents too). A failing answer that had nothing but a count cannot be retried (it would never end): that count is recorded.
                    // N4 fix 2: an answer that was already taken (the failure came after it: a record that could not be written) is not handed back as "not looked at" (that would add a reason the answer did not have): nothing to hand on.
                    if (taken) { batch.Clear(); dropped = 0; Note("answering deletions in " + p.Path + " failed after the answer was taken: " + e.GetType().Name + ": " + e.Message); }
                    else
                    {
                        Note("answering deletions in " + p.Path + " failed: " + e.GetType().Name + ": " + e.Message);
                        if (batch.Count > 0) lock (_state) { p.RealDropped += batch.Count + dropped; _freshTouches++; }
                        else if (dropped > 0)
                        {
                            // N4 fix 2: touches that were only counted (nothing in hand) are touches nobody looked at: the detection that needs the acknowledgement is made BEFORE the record (a record that throws goes to the outer catch, which counts them too).
                            ObserveUnanswered(dropped, p.Path);
                            RecordUnanswered(p, 0, dropped, null);
                        }
                        batch.Clear(); dropped = 0;   // handed on (back to the queue or recorded): not in hand any more (Clear: no allocation that could fail here)
                    }
                }
            }
        }
        catch (Exception e)
        {
            _opt.AtRealOuterCatch?.Invoke(p.Path);   // tests only
            // Outside an answer (nothing here is expected to throw): the worker ends. R28-d: what waits (the queue, the count of the ones that did not fit, and what this worker still has in hand) is taken out and
            // emptied in the same _state section that gives the reservation back (a queue left behind a reservation that is gone would wait for a worker that does not exist); the record is made OUTSIDE _state.
            int left = 0, leftCounted = 0; string? firstLeft = null;
            lock (_state)
            {
                left = p.RealPending.Count; leftCounted = p.RealDropped; firstLeft = left > 0 ? p.RealPending[0].Rel : null;
                p.RealPending.Clear(); p.RealDropped = 0;
                // N4 fix 1: touches that will never be answered were not looked at: the owner is not known. Put in the list of detections in the section that gives the reservation back (a clean-up never sees "nothing in hand" without it).
                if (left + leftCounted + (batch?.Count ?? 0) + dropped + endWaiting + endCounted > 0)
                {
                    _acks.Observe(AckReason.MainUnknown | AckReason.UnseenTouches, Array.Empty<ProcessIdentity>());
                    Recording(h => { h.Place(p.Path); h.Verdict(HistoryFacts.NotKnown); });   // 1.4
                }
                if (p.RealRunning) { p.RealRunning = false; _ringsInFlight--; }
                if (endHeld) endHeld = false;   // the end branch's reservation is taken over (still counted: the count was never 0 in between)
                else _recording++;   // counted in the same section that gives the reservation back: a reader (QuietForTest) never sees "nothing in hand" while the record below is still to be made
            }
            try
            {
                Note("answering deletions in " + p.Path + " failed: " + e.GetType().Name + ": " + e.Message);
                int inHandBatch = batch?.Count ?? 0;
                int inHand = inHandBatch + dropped;
                firstLeft = endFirst ?? firstLeft;   // what the end branch took out waited longer than what is in the queue now
                if (inHand > 0 && firstLeft is null && inHandBatch > 0) firstLeft = batch![0].Rel;
                if (left + leftCounted + inHand + endWaiting + endCounted > 0) RecordUnanswered(p, left + inHandBatch + endWaiting, leftCounted + dropped + endCounted, firstLeft);
            }
            finally { lock (_state) _recording--; }
        }
    }

    /// <summary>Touches that were waiting for an answer (or only counted) and will not get one: recorded in the ring record (and the notes), never dropped without a word.</summary>
    private void RecordUnanswered(PlaceRuntime p, int waiting, int counted, string? first)
    {
        string detail = (waiting + counted) + " touch(es) were waiting for an answer and were not answered" + (first is null ? "" : " (first: " + first + ")");
        var at = _now();   // before the note: a clock that throws leaves no note, so the retry of the end branch (the outer catch) does not note the same count twice
        Note(p.Path + ": " + detail);
        AppendRing(new RingRecord(at, p.Path, first ?? "", first is null ? "" : Path.Combine(p.Path, first), "TouchesUnansweredAtEnd", null, null, Array.Empty<string>(), null, detail));
    }

    private DecoyWatch? PlaceWatch(PlaceRuntime p) { lock (_state) return p.Watch; }

    private void RespondToReal(PlaceRuntime p, List<(string Rel, long Ts, bool Decoy, long? RingTs)> batch, int dropped, Action? taken = null)
    {
        bool anyReal = batch.Any(b => !b.Decoy);
        if (anyReal) Interlocked.Increment(ref _realResponses); else Interlocked.Increment(ref _followResponses);
        int active = Interlocked.Increment(ref _realActive);
        int seen;
        while (active > (seen = Volatile.Read(ref _realMaxActive)) && Interlocked.CompareExchange(ref _realMaxActive, active, seen) != seen) { }
        try
        {
            _opt.OnAnswer?.Invoke(batch.Select(b => b.Rel).ToList());
            _opt.OnAnswerAt?.Invoke(p.Path, batch.Select(b => b.Rel).ToList());
            // A decoy touched again after its ring is also asked about at the time of that ring: the opponent of the ring is then found even when the touch came later than the window before it reaches.
            var touched = new List<(string, DateTimeOffset)>();   // B51: on the history's clock (what the source stamps its events with)
            var shown = new List<DateTimeOffset>();   // the wall time of each touch, for the record the person reads
            foreach (var h in batch)
            {
                string full = Path.Combine(p.Path, h.Rel);
                touched.Add((full, AttributionTime(h.Ts)));
                if (h.RingTs is long rt) touched.Add((full, AttributionTime(rt)));
                shown.Add(_now() - Stopwatch_Elapsed(h.Ts));
                if (h.RingTs is long rt2) shown.Add(_now() - Stopwatch_Elapsed(rt2));   // the record's time is the earliest of the touches AND the ring they follow (as before B51)
            }
            StopOutcome? outcome = null; bool added = false, answered = false;
            if (_responder is { } resp)
            {
                try
                {
                    outcome = AnswerWithSourceState(touched, down => resp.Respond(touched, null, _opt.AttributionWait, unseen: dropped > 0, hold: PlaceWatch(p) is { } pw ? HoldOf(pw, batch.Where(b => b.Decoy).Select(b => b.Rel).Distinct().ToList()) : null, sourceNotReading: down));
                    added = Absorb(outcome, () => { answered = true; taken?.Invoke(); });
                    answered = true;
                    if (outcome.Error is not null) Note("attributing / stopping stopped midway: " + outcome.Error);
                    if (outcome.DescendantsNotReached > 0) Note("descendants not frozen or branches not walked (a live child could not be read, or a limit was reached: " + StopResponder.DefaultMaxDescendants + " descendants, the same number of ended relays, or the depth): " + outcome.DescendantsNotReached + " (a live descendant left out, or a relay with children below it that was not walked: such a branch may have no live process)");   // B44
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Note("attributing / stopping failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
            if (!answered) { ObserveUnanswered(dropped, p.Path); answered = true; taken?.Invoke(); }   // N4 fix 1: no answer (no source / it did not start / the answer threw): the owner is not known, the same as for a ring; inside this answer's K4 reservation
            else taken?.Invoke();
            SaveStopped();   // B72 (the place has been on guard since the ring this follows)
            _opt.AfterAnswerTaken?.Invoke(p.Path);   // tests only
            var first = batch.Count > 0 ? batch[0] : (Rel: "", Ts: 0L, Decoy: true, RingTs: (long?)null);   // (no touch at all: only a count of the ones not seen)
            int realCount = batch.Count(b => !b.Decoy), decoyCount = batch.Count - realCount;
            // A line for an answer to ordinary files always; an answer to decoy touches only when it brought someone new (the same opponent again is not a new line for the same incident).
            if (!anyReal && !added) return;
            string detail = anyReal
                ? (realCount + dropped) + " ordinary file(s) deleted while the place was guarded after a ring (first: " + first.Rel + ")" + (decoyCount > 0 ? "; " + decoyCount + " decoy touch(es) too" : "")
                : decoyCount + " decoy touch(es) after a ring" + (dropped > 0 ? " (+" + dropped + " not seen)" : "") + " (first: " + first.Rel + ")";
            AppendRing(new RingRecord(
                shown.Count > 0 ? shown.Min() : _now(), p.Path, first.Rel, first.Rel.Length == 0 ? "" : Path.Combine(p.Path, first.Rel),
                anyReal ? "RealFileDelete" : "DecoyTouchAfterRing", ChangeKind.Deleted.ToString(), null, Array.Empty<string>(), null, detail,
                outcome?.Kind.ToString(), outcome is { Parties.Count: > 0 } ? outcome.Parties : null));
        }
        finally
        {
            // The locks of the decoys this answer was about are let go by it (or by their bound), later than those of the first ring: put them back after it too (the window counts from the latest answer).
            try { if (batch.Any(b => b.Decoy) && PlaceWatch(p) is { } pw2) { ScheduleRearm(p, pw2); Interlocked.Increment(ref _rearmsAfterFollowAnswer); } }
            catch (Exception e) when (e is not OutOfMemoryException) { Note("putting the locks back after an answer failed to start: " + e.GetType().Name + ": " + e.Message); }
            Interlocked.Decrement(ref _realActive);
        }
    }

    /// <summary>PROVISIONAL (仮置き): how often, and for how long after the latest ring, the locks of the decoys that are still there are taken again. Basis: the other side's open lasts a moment after the hold ends (the hold is the deadline + 1 s at most: 4 s by default, 11 s at the longest deadline); no measurement of longer holders yet. Review when the real holders (an index service, a scanner) have been measured.</summary>
    internal const int RearmStepMs = 200;

    /// <summary>
    /// How long after the latest answer the locks are put back at the longest: it follows the longest a broken lock can be held (DecoyLock.QueuedCap of the bound it was given: the deadline + 1 s) + the time a let-go lock waits
    /// before it can be taken again (RetakeSettleMs) + one step. The lock of a decoy that broke during another answer is let go as late as its cap after its break, which is after the end of that answer at the latest; a fixed 10 s
    /// was shorter than that for a deadline above about 8.5 s (the settings accept up to 10 s). PROVISIONAL (仮置き) as the numbers it is made of are.
    /// </summary>
    internal static int RearmWindowFor(int holdMs) =>
        checked((int)DecoyLock.QueuedCap(TimeSpan.FromMilliseconds(holdMs)).TotalMilliseconds + DecoyWatch.RetakeSettleMs + RearmStepMs);

    /// <summary>The window from the bound a lock is given now (the deadline in force + 1 s; the test's fixed bound when given; an unbounded lock is let go only by its owner, so the default bound's window).</summary>
    internal int RearmWindowNowMs()
    {
        var hold = _opt.MaxHold ?? HoldLimitNow();
        if (hold == Timeout.InfiniteTimeSpan || hold < TimeSpan.Zero) hold = DecoyLock.DefaultMaxHold;
        return RearmWindowFor((int)Math.Min(hold.TotalMilliseconds, int.MaxValue / 4));
    }

    /// <summary>
    /// After a ring was answered, the decoys that are still there and lost their lock (broken by this ring or by its follow-ups) are locked again, so a touch of them rings again.
    /// It runs on its own thread because the other side may still hold the file for a moment: tried every RearmStepMs until none is left without a lock, the place's watch is gone, the service ends,
    /// or RearmWindowNowMs have passed since the latest answer (the one to a ring, or to the touches that came after it). One loop per place; a later ring only extends it.
    /// </summary>
    private int _rearmsAfterFollowAnswer;

    /// <summary>Tests only: how many times the locks were scheduled to be put back after the answer to touches that came after a ring (not the answer to a ring).</summary>
    internal int RearmsAfterFollowAnswer => Volatile.Read(ref _rearmsAfterFollowAnswer);

    /// <summary>Tests only: the window the latest ScheduleRearm used.</summary>
    internal int LastRearmWindowMs => Volatile.Read(ref _lastRearmWindowMs);
    private int _lastRearmWindowMs;

    private void ScheduleRearm(PlaceRuntime p, DecoyWatch w)
    {
        bool start;
        lock (_state)
        {
            int window = RearmWindowNowMs();
            Volatile.Write(ref _lastRearmWindowMs, window);
            p.RearmUntil = Environment.TickCount64 + window;
            p.RearmGen++;
            start = !p.Rearming;
            p.Rearming = true;
        }
        if (start) Task.Run(() => RearmLoop(p));
    }

    private void RearmLoop(PlaceRuntime p)
    {
        while (true)
        {
            DecoyWatch? w; int gen;
            lock (_state) { w = p.Watch; gen = p.RearmGen; if (_disposed || w is null) { p.Rearming = false; return; } }
            int pending = 0;
            try
            {
                pending = w.RetakeReleased();
                _opt.AfterRetakeReleased?.Invoke(p.Path);   // tests only
                // R28-g: only when the watch this loop took is still the place's: a watch that was let go (or built anew) meanwhile still holds locks on its decoys until it is disposed, and that is not the place's watch's lock
                lock (_state) if (ReferenceEquals(p.Watch, w)) foreach (var k in p.Rung.Keys.Where(w.HasLock).ToList()) p.Rung.Remove(k);   // a decoy that holds a lock again is new: a touch of it rings
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
            {
                Note(p.Path + ": putting the locks back after a ring failed: " + e.GetType().Name + ": " + e.Message);
            }
            lock (_state)
            {
                if (gen == p.RearmGen && (pending == 0 || Environment.TickCount64 >= p.RearmUntil))
                {
                    p.Rearming = false;
                    if (pending > 0) Note(p.Path + ": " + pending + " decoy(s) could not be locked again after a ring (still opened by the other side?)");
                    return;
                }
            }
            Thread.Sleep(RearmStepMs);
        }
    }

    /// <summary>
    /// B51: the time of the ring on the clock the history's requests are stamped on, to ask the book about (the window is measured on it). A source with a clock of its own says it (the same QPC as the ring's tick, so a jump of the wall clock cannot
    /// separate the ring from its requests); else the wall clock minus the time since the tick (the old way).
    /// </summary>
    private DateTimeOffset RingTime(RingEpisode ep) => AttributionTime(ep.FirstTimestamp);

    private DateTimeOffset AttributionTime(long stopwatchTicks) => _opt.Source?.AttributionTimeOf(stopwatchTicks) ?? _now() - Stopwatch_Elapsed(stopwatchTicks);

    /// <summary>The time of the ring as the person reads it in the record (the wall clock), not the one the book is asked about.</summary>
    private DateTimeOffset RingTimeForRecord(RingEpisode ep) => _now() - Stopwatch_Elapsed(ep.FirstTimestamp);

    private void WriteRing(PlaceRuntime p, RingEpisode ep, StopOutcome? outcome = null)
    {
        string? access = null, share = null, detail = null, kind = null;
        IReadOnlyList<string> names = Array.Empty<string>();
        if (ep.Lock is { } lk)
        {
            if (lk.ModesProvided && lk.AccessMode is uint a) { access = "0x" + a.ToString("X8"); names = AccessNames(a); }
            else detail = "the OS gave no access rights for the other side (win32 " + lk.Win32 + ", level " + lk.OriginalLevel + "->" + lk.NewLevel + ", flags 0x" + lk.Flags.ToString("X") + ")";
            if (lk.ShareMode is ushort s) share = "0x" + s.ToString("X4");
        }
        if (ep.Change is { } ch) kind = ch.Kind.ToString();
        if (ep.FailureMessage is not null) detail = ep.FailureMessage;
        string rel = ep.Rel ?? "";
        var rec = new RingRecord(
            RingTimeForRecord(ep),
            p.Path, rel, rel.Length == 0 ? "" : Path.Combine(p.Path, rel),
            ep.Source.ToString(), kind, access, names, share, detail,
            outcome?.Kind.ToString(), outcome is { Parties.Count: > 0 } ? outcome.Parties : null);
        AppendRing(rec);
    }

    private void AppendRing(RingRecord rec)
    {
        string line = JsonSerializer.Serialize(rec, RingJson) + "\n";
        lock (_io)
        {
            try
            {
                Directory.CreateDirectory(_opt.ConfigDir);
                File.AppendAllText(_opt.RingsFile, line, new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("could not write the ring record: " + e.Message); }
        }
    }

    private static TimeSpan Stopwatch_Elapsed(long startTicks) => System.Diagnostics.Stopwatch.GetElapsedTime(startTicks);

    private static readonly (uint Bit, string Name)[] AccessBits =
    {
        (0x1, "READ_DATA"), (0x2, "WRITE_DATA"), (0x4, "APPEND_DATA"), (0x8, "READ_EA"), (0x10, "WRITE_EA"), (0x20, "EXECUTE"),
        (0x40, "DELETE_CHILD"), (0x80, "READ_ATTRIBUTES"), (0x100, "WRITE_ATTRIBUTES"), (0x10000, "DELETE"),
        (0x20000, "READ_CONTROL"), (0x40000, "WRITE_DAC"), (0x80000, "WRITE_OWNER"), (0x100000, "SYNCHRONIZE"),
    };

    public static IReadOnlyList<string> AccessNames(uint mask) => AccessBits.Where(b => (mask & b.Bit) != 0).Select(b => b.Name).ToList();

    // ---- what a person decided: end or unfreeze the opponents, then clean up ----

    private static ProcessIdentity IdOf(StoppedParty p) => new(p.Pid, p.StartedAt.ToFileTime());

    /// <summary>Settles the listed opponents. Returns how many entries it settled itself now (R28-i: "settled by this call", not a difference of two counts that an opponent who comes in meanwhile would shift).</summary>
    /// <param name="seen">N30: the versions of the rows as Resolve saw them (null = no check: the settlement by the OS's "gone" check, which is made on the rows as they are now). A row whose version moved on is not settled: it keeps its value and gets a note.</param>
    private int Settle(IReadOnlyCollection<ProcessIdentity> ids, string how, IReadOnlyDictionary<ProcessIdentity, long>? seen = null, IReadOnlyCollection<ProcessIdentity>? operated = null, ICollection<ProcessIdentity>? settled = null)
    {
        int n = 0;
        var touch = operated ?? ids;   // N30: the rows the operation was made on; a row whose version moved on gets its note whether or not the operation's result for it was Done
        if (touch.Count == 0) return 0;
        lock (_state)
        {
            for (int i = 0; i < _stopped.Count; i++)
                if (!_stopped[i].IsSettled && touch.Contains(IdOf(_stopped[i])))
                {
                    var id = IdOf(_stopped[i]);
                    if (seen is not null && (seen.TryGetValue(id, out long was) ? (long?)was : null) != (_rowVer.TryGetValue(id, out long now) ? (long?)now : null))
                    {
                        if (_stopped[i].Note?.Contains(NewDetectionNote) != true)
                            _stopped[i] = _stopped[i] with { Note = string.IsNullOrEmpty(_stopped[i].Note) ? NewDetectionNote : _stopped[i].Note + " / " + NewDetectionNote };
                        continue;
                    }
                    if (!ids.Contains(id)) continue;   // operated on, not Done, version the same: not settled by the operation (the OS check below may settle it)
                    _stopped[i] = _stopped[i] with { Frozen = false, Note = null, Resolution = how };
                    var done = _stopped[i];
                    RecordingIfOpen(h => h.Party(id, done, false));   // 1.4
                    settled?.Add(id);
                    n++;
                }
        }
        return n;
    }

    // ---- B63-2: the list of opponents that cannot be stopped ----

    internal const int UnstoppableListLimit = 50;                       // provisional
    private const int NameLimit = 60, NameHead = 40, NameTail = 19;     // provisional: 40 + "…" + 19
    internal const string LeftRunningRecord = "LeftRunning";            // the kind of the record line written when rows are settled without stopping them

    /// <summary>The first 50 by (PID, start time) and the mark of exactly those rows (PID, start time, version of the row): a row that came in again, or another row among the 50, makes another mark. No rows = no mark.</summary>
    internal static (List<StoppedParty> Listed, string? Mark) UnstoppableList(IEnumerable<StoppedParty> targets, Func<StoppedParty, long> version)
    {
        var listed = targets.OrderBy(p => p.Pid).ThenBy(p => p.StartedAt.ToFileTime()).Take(UnstoppableListLimit).ToList();
        if (listed.Count == 0) return (listed, null);
        var sb = new StringBuilder("unstoppable\n");
        foreach (var p in listed) sb.Append(p.Pid).Append(':').Append(p.StartedAt.ToFileTime()).Append(':').Append(version(p)).Append('\n');
        return (listed, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant());
    }

    /// <summary>A name of more than 60 characters is shown as its head and its end (a surrogate pair is not cut in two).</summary>
    internal static string ShortName(string name)
    {
        if (name.Length <= NameLimit) return name;
        int head = NameHead, tail = name.Length - NameTail;
        if (char.IsHighSurrogate(name[head - 1])) head--;
        if (char.IsLowSurrogate(name[tail])) tail++;
        return name[..head] + "…" + name[tail..];
    }

    private long RowVersion(StoppedParty p) => _rowVer.TryGetValue(IdOf(p), out long v) ? v : 0;   // under _state

    /// <summary>Tests only: the mark a list of exactly these listed rows would have now.</summary>
    internal string? UnstoppableMarkForTest(params ProcessIdentity[] ids)
    {
        lock (_state) return UnstoppableList(_stopped.Where(p => !p.IsSettled && ids.Contains(IdOf(p))), RowVersion).Mark;
    }

    /// <summary>
    /// The settlement the confirmation exe asks for (the caller has already checked the password). Terminate: the frozen opponents are ended (their whole job).
    /// Unfreeze: they run again ("誤報"). An opponent is settled only when the OS confirmed it; one that was never put in a job is settled only when it is verified gone (B63-2: IsGone)
    /// (never assumed gone). When every opponent is settled, and no ring is still being handled, each place in P6 is cleaned up: the decoys that are missing are put back,
    /// the place goes P6 -> P1 through the transition table (DecoysReplaced) and is inspected (-> P2 when it is clean). A detection that names no opponent at all has nothing
    /// to settle, but when it needs the person's acknowledgement (N4: the owner is not known, also with no opponent at all; and when ETW is not running) the clean-up waits for it as for an opponent ("残る危険を承知で進める"). The password check alone
    /// lets the clean-up go on only for a detection that needs no acknowledgement and names no opponent.
    /// B63-2: an opponent that is not gone and that we do not hold cannot be stopped: it is settled (without being stopped) only by the mark of the list the person looked at (<paramref name="goOnMark"/>).
    /// </summary>
    /// <param name="goOnMark">B63-2: the mark of the list of opponents that cannot be stopped the person answered "go on" to, or null. See the section after the operation.</param>
    /// <remarks>
    /// B69: unfreezing lets the deletion that was held finish, and its notice can be in judgment while the unfreeze is still being answered: the answer is then "not yet" and the same opponent is frozen again,
    /// and the person has to ask a second time. That second time is asked here, once, and only when nothing is new (NothingNew); otherwise the first answer is returned as it is.
    /// </remarks>
    public ResolveReport Resolve(ResolveAction action, string? goOnMark = null, IReadOnlyList<ShownParty>? shown = null)
    {
        lock (_resolve)
        {
            using var acting = new PersonActing(this);   // U3
            long fresh0; AttributionBook.LossMark loss0;
            lock (_state) { fresh0 = _freshTouches; loss0 = _book?.CurrentLossMark ?? default; }
            var one = new PassTally();
            var first = ResolveOnce(action, goOnMark, one, null, shown)!;
            if (first.NotShown is not null) return first;
            if (action != ResolveAction.Unfreeze || goOnMark is not null) return first;   // (a) only "false alarm", without the mark
            if (AdminCommands.SettleResponse(first, action).Result == AdminResult.Done) return first;   // (b)
            if (one.Confirmed.Count == 0) return first;   // (c) nobody was confirmed unfrozen
            if (!WaitUntilNothingIsJudged()) return first;
            _opt.BeforeSecondPass?.Invoke();   // tests only
            var two = new PassTally();
            var second = ResolveOnce(action, null, two, busy => NothingNew(busy, one.Confirmed, fresh0, loss0));
            if (second is null) return first;
            // The opponents of both passes, each counted once (with the reason of the later pass); the places cleaned are added up; everything else is as the second pass saw it.
            var gone = new HashSet<ProcessIdentity>(one.Gone);
            gone.ExceptWith(two.Settled);
            gone.UnionWith(two.Gone);
            var all = new HashSet<ProcessIdentity>(one.Settled);
            all.UnionWith(one.Gone); all.UnionWith(two.Settled); all.UnionWith(two.Gone);
            var told = new Dictionary<ProcessIdentity, SettledParty>(one.Told);
            foreach (var t in two.Told) told[t.Key] = t.Value;   // 1.5.1: each opponent said once, as the later pass saw it
            return second with { Resolved = all.Count, ResolvedGone = gone.Count, PlacesReplaced = first.PlacesReplaced + second.PlacesReplaced, Told = told.Values.ToList() };
        }
    }

    internal const string UnfrozenAgainRecord = "UnfrozenAgain";   // B69: the kind of the record line written when the unfreeze is asked a second time by the service

    /// <summary>B69: who one pass of Resolve dealt with. Confirmed = the OS showed the operation done; Settled = settled by it; Gone = settled because found gone.</summary>
    private sealed class PassTally
    {
        public readonly HashSet<ProcessIdentity> Confirmed = new(), Settled = new(), Gone = new();
        public readonly Dictionary<ProcessIdentity, SettledParty> Told = new();
    }

    /// <summary>B69: waits until no detection is being judged anywhere, looking every 10 ms, at most the deadline of the attribution + 1 s (HoldLimitNow). False: the limit passed or the service ends (the limit wins when both are seen at once).</summary>
    private bool WaitUntilNothingIsJudged()
    {
        _opt.AtSecondPassWait?.Invoke();   // tests only
        var limit = HoldLimitNow();
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            bool ended, quiet;
            lock (_state) { ended = _disposed; quiet = !ended && _ringsInFlight == 0 && !AnyWatchNotIdle(); }
            if (ended || Stopwatch_Elapsed(start) >= limit) return false;
            if (quiet) return true;
            Thread.Sleep(10);
        }
    }

    /// <summary>
    /// B69 (call under _state, in the section that takes the opponents of the second pass): true only when the second pass would act on nothing but what the person already judged a false alarm. Any doubt is false.
    /// </summary>
    private bool NothingNew(bool busy, HashSet<ProcessIdentity> confirmed, long fresh0, AttributionBook.LossMark loss0)
    {
        if (busy) return false;   // (d) a detection is being judged
        // (e) everyone not settled is one that was confirmed unfrozen just now, and is frozen again (or has ended since)
        if (!_stopped.Where(p => !p.IsSettled).All(p => confirmed.Contains(IdOf(p)) && (p.Frozen || StopResponder.IsGone(p)))) return false;
        if (_acks.AnyAwaitingFor(unfreeze: true)) return false;   // (f) (the second pass is of an unfreeze only)
        if (_freshTouches != fresh0) return false;   // (g)
        if ((_book?.CurrentLossMark ?? default) != loss0 || SourceNotReading() || _disposed) return false;   // (h)
        return true;
    }

    /// <summary>One pass of the settlement (see Resolve; the caller holds _resolve).</summary>
    /// <param name="only">B69, the second pass: asked in the _state section that takes the opponents (given whether a detection is being judged); false = nothing is done and null is returned.</param>
    private ResolveReport? ResolveOnce(ResolveAction action, string? goOnMark, PassTally tally, Func<bool, bool>? only, IReadOnlyList<ShownParty>? shown = null)
    {
        // 1.5.1: who is said to have been dealt with is read from the rows as they are now (call under _state; a later word about the same process wins)
        void Tell(IEnumerable<StoppedParty> rows, string how)
        {
            foreach (var p in rows) tally.Told[IdOf(p)] = new SettledParty(ShortName(p.Name), p.Pid, p.StartedAt, how);
        }
        IEnumerable<StoppedParty> RowsOf(IReadOnlyCollection<ProcessIdentity> who) => _stopped.Where(p => p.IsSettled && who.Contains(IdOf(p)));
        bool unfreeze = action == ResolveAction.Unfreeze;   // B66: which detections are asked for depends on the operation
        List<StoppedParty> pending;
        bool busy;
        List<DetectionAckInfo> awaitingAtStart;   // N4 fix 1: read in the same section as the check, so the early Busy answer lists the detections that wait for an acknowledgement too (design 730)
        Dictionary<ProcessIdentity, long> seenVer = new();   // N30: the rows' versions, read in the same _state section as the check that starts the judgment
        long genAtEntry;
        lock (_state)
        {
            genAtEntry = _gen.Value;   // B63-2: read before the watches are
            pending = _stopped.Where(p => !p.IsSettled).ToList(); busy = _ringsInFlight > 0 || AnyWatchNotIdle(); awaitingAtStart = _acks.Awaiting(unfreeze);   // N4 fix 3: a ring open or a deletion being handed over in ANY place's watch (K1, K3) is a detection in hand too, before anything is done to an opponent
            // 1.5.1: in the same section that takes the opponents: one the person was not shown is never ended or unfrozen; then nothing at all is done
            if (shown is not null)
            {
                var seen = shown.Select(s => new ProcessIdentity(s.Pid, s.StartedAt.ToFileTime())).ToHashSet();
                if (pending.Any(p => !seen.Contains(IdOf(p))))
                    return new ResolveReport(action, 0, pending.Count, 0, Busy: false,
                        NotShown: pending.DistinctBy(IdOf).Select(p => new UnstoppableParty(ShortName(p.Name), p.Pid, p.StartedAt)).ToList());
            }
            foreach (var p in pending) if (_rowVer.TryGetValue(IdOf(p), out long v)) seenVer[IdOf(p)] = v;
            if (only is not null && !only(busy)) return null;
        }
        if (only is not null)   // B69: written outside _state, once the second pass has taken its opponents
            AppendRing(new RingRecord(_now(), "", "", "", UnfrozenAgainRecord, null, null, Array.Empty<string>(), null, null, null, pending.Count > 0 ? pending : null));
        if (busy) Tell(pending, SettledHow.Unconfirmed);
        if (busy) return new ResolveReport(action, 0, pending.Count, 0, Busy: true, Told: tally.Told.Values.ToList(), AwaitingAck: awaitingAtStart.Count > 0 ? awaitingAtStart : null, Why: WhyOf(pending.Count > 0, true, awaitingAtStart.Count > 0));

        int resolved = 0;   // R28-i: the opponents THIS call settled (counted by Settle), not the difference of the counts before and after
        List<ProcessIdentity> ids = new(), done = new();
        if (pending.Count > 0 && Holder is { } resp)
        {
            ids = pending.Select(IdOf).Distinct().ToList();
            _opt.BeforeOperation?.Invoke();   // tests only (U3)
            var results = action == ResolveAction.Terminate ? resp.Terminate(pending) : resp.Unfreeze(pending);   // B63-2: by the rows: each says whether its identity is confirmed and who was put in a job for it
            _opt.AfterOperation?.Invoke();   // tests only
            done = results.Where(r => r.Done).Select(r => r.Id).ToList();
            tally.Confirmed.UnionWith(done);
            foreach (var r in results.Where(r => !r.Done && r.Note is not null && r.Note != "not in a job")) Note("settling pid " + r.Id.Pid + ": " + r.Note);
        }
        // B63-2: every row is judged in ONE _state section, in this order (the first that holds wins): the operation confirmed it (and it did not come in again) / it is gone / we hold it (it waits for another try) /
        // none of these = it cannot be stopped. The last ones are settled only by the mark of the list the person looked at, and only when nothing was being judged, read AFTER the OS reads of this section.
        int goneN, leftRunning = 0;
        Dictionary<ProcessIdentity, long> cannotStop = new();   // who this section found cannot be stopped, by the row's version (the ones not settled here)
        int StillCannotStop() => _stopped.Count(p => !p.IsSettled && cannotStop.TryGetValue(IdOf(p), out long v) && v == RowVersion(p));   // under _state: counted together with what remains, so the two numbers are of one moment
        bool judging = false;
        List<UnstoppableParty>? unstoppable = null; string? unstoppableMark = null;
        var leftRows = new List<StoppedParty>();
        lock (_state)
        {
            resolved += Settle(done, action == ResolveAction.Terminate ? StoppedParty.ResolvedTerminated : StoppedParty.ResolvedUnfrozen, seenVer, ids, tally.Settled);
            if (resolved > 0) RecordingIfOpen(h => h.Acted());   // 1.4: by the operation, not by "gone" alone
            goneN = Settle(_stopped.Where(p => !p.IsSettled && StopResponder.IsGone(p)).Select(IdOf).Distinct().ToList(), StoppedParty.ResolvedGone, settled: tally.Gone);
            resolved += goneN;
            Tell(RowsOf(tally.Settled), action == ResolveAction.Terminate ? SettledHow.Terminated : SettledHow.Unfrozen);
            Tell(RowsOf(tally.Gone), SettledHow.Gone);
            var view = _stopped.Any(p => !p.IsSettled) ? Holder?.ReadJobs() : null;
            var targets = _stopped.Where(p => !p.IsSettled && view?.Held(p) != true).ToList();
            _opt.AfterPartiesRead?.Invoke();   // tests only
            if (targets.Count > 0)
            {
                var (listed, mark) = UnstoppableList(targets, RowVersion);
                _opt.AfterListMade?.Invoke();   // tests only
                judging = _ringsInFlight > 0 || AnyWatchNotIdle() || _gen.Value != genAtEntry;   // last of all: a ring that came while the rows were read or the list was made counts
                if (!judging)
                {
                    if (goOnMark == mark)
                    {
                        foreach (var p in listed)
                        {
                            int at = _stopped.IndexOf(p);
                            _stopped[at] = p with { Frozen = false, Note = null, Resolution = StoppedParty.ResolvedWithoutStopping };
                            leftRows.Add(_stopped[at]);
                            var row = _stopped[at];
                            RecordingIfOpen(h => { h.Party(IdOf(row), row, false); h.Acted(); });   // 1.4
                            targets.Remove(p);
                        }
                        leftRunning = leftRows.Count;
                        (listed, mark) = UnstoppableList(targets, RowVersion);
                        Tell(leftRows, SettledHow.LeftRunning);
                    }
                    if (listed.Count > 0)
                    {
                        unstoppable = listed.Select(p => new UnstoppableParty(ShortName(p.Name), p.Pid, p.StartedAt)).ToList();
                        unstoppableMark = mark;
                    }
                }
                foreach (var p in targets) cannotStop[IdOf(p)] = RowVersion(p);
            }
        }
        if (leftRows.Count > 0)
            AppendRing(new RingRecord(_now(), "", "", "", LeftRunningRecord, null, null, Array.Empty<string>(), null, null, null, leftRows));
        SaveStopped();   // B72: who is settled leaves the file
        _opt.AfterSettle?.Invoke();   // tests only

        int remaining, unstoppableCount; List<DetectionAckInfo> awaiting;
        // N4 fix 2: "in hand" is read the way the clean-up of a place reads it (a ring or an answer: the count; a ring made or a deletion received in ANY place's watch: the watch's own gate), in the same section as the other two reads,
        // so a report that says "acknowledgement only" below never skipped a detection that is in hand.
        long genAtScan;
        lock (_state)
        {
            remaining = _stopped.Count(p => !p.IsSettled); unstoppableCount = StillCannotStop();
            Tell(_stopped.Where(p => !p.IsSettled), SettledHow.Unconfirmed);
            genAtScan = _gen.Value;   // N4 fix 4: before the watches are read (the tally; AnyWatchNotIdle reads it again itself); the decision below reads it once more
            busy = judging || _ringsInFlight > 0 || AnyWatchNotIdle();   // B63-2: "a detection was being judged" also when it is over by now: no list was made
            _opt.AfterWatchesScanned?.Invoke();   // tests only
            awaiting = _acks.Awaiting(unfreeze);
        }
        // B63-2: no list goes with an answer made while a detection is being judged, nor when one of the rows it was made from came in again since (the number said is of the rows as they are now, and the list would name another set).
        if (busy || unstoppableCount != cannotStop.Count) { unstoppable = null; unstoppableMark = null; }
        if (remaining > 0 || busy) return new ResolveReport(action, resolved, remaining, 0, busy, goneN, awaiting.Count > 0 ? awaiting : null, Why: WhyOf(remaining > 0, busy, awaiting.Count > 0),
            LeftRunning: leftRunning, Unstoppable: unstoppable, UnstoppableMark: unstoppableMark, UnstoppableCount: unstoppableCount, Told: tally.Told.Values.ToList());
        // N4 (design I5, D2): an opponent that is settled is not the end of a detection that needs the person's acknowledgement. Without a valid one the clean-up does not go on (the opponents were settled above as before).
        if (awaiting.Count > 0)
        {
            // N4 fix 4 / 5: "the acknowledgement alone" is said only when nothing came into any watch since the scan above (the tally did not move, and no watch is open now). The words, the numbers and the list the person gets are read
            // in the SAME _state section as this decision (an acknowledgement given meanwhile is not told as missing; a detection that was answered meanwhile is in the list). Nothing in hand, nothing left and nothing awaiting any more: the clean-up goes on.
            bool inHandNow; int remainingNow0; List<DetectionAckInfo> awaitingNow0;
            lock (_state)
            {
                inHandNow = _gen.Value != genAtScan || _ringsInFlight > 0 || AnyWatchNotIdle();
                remainingNow0 = _stopped.Count(p => !p.IsSettled);
                awaitingNow0 = _acks.Awaiting(unfreeze);
            }
            if (inHandNow || remainingNow0 > 0 || awaitingNow0.Count > 0)
                return new ResolveReport(action, resolved, remainingNow0, 0, inHandNow, goneN, awaitingNow0.Count > 0 ? awaitingNow0 : null, Why: WhyOf(remainingNow0 > 0, inHandNow, awaitingNow0.Count > 0), LeftRunning: leftRunning, Told: tally.Told.Values.ToList());
        }

        _opt.BeforeFirstSeal?.Invoke();   // tests only: the checks above passed; what comes in from here on is met by the checks inside each place's clean-up (R28)
        List<PlaceRuntime> cleaning;
        lock (_state) cleaning = _places.Where(p => p.State == PlaceState.P6RangCleaning).ToList();
        int replaced = 0; bool blocked = false;
        var stopWhy = ResolveBlock.None; List<DetectionAckInfo>? stopList = null;   // N4 fix 2: what held the places, and the list of detections, both as of the decisions that held them (one copy: the words and Detections are made from it)
        foreach (var p in cleaning)
        {
            var r = ReplaceAndInspect(p, unfreeze, out var why, out var listAtStop);
            if (r == ReplaceResult.Replaced) replaced++;
            else if (r is ReplaceResult.Blocked or ReplaceResult.BlockedByAck)
            {
                blocked = true;   // R28-i (the Busy part): a place that could not be let go of makes the report busy
                stopWhy |= why;   // N4 fix 1 / 2: BusyAckOnly only when no place was held by anything but the acknowledgement
                if (listAtStop is not null) stopList = listAtStop;
            }
        }
        if (cleaning.Count > 0) SavePlaces();
        int remainingNow; List<DetectionAckInfo> awaitingNow; bool rangDuring;
        lock (_state)
        {
            rangDuring = _ringsInFlight > 0;
            remainingNow = _stopped.Count(p => !p.IsSettled);   // reported as of now: an opponent that came in during the clean-up is not hidden
            // N4: the detections are forgotten when the clean-up has gone through (no place is left in P6, every opponent is settled) and every one still has a valid acknowledgement
            if (remainingNow == 0 && !blocked && _places.All(p => p.State != PlaceState.P6RangCleaning)) _acks.ClearIfAllAcked(unfreeze);
            awaitingNow = _acks.Awaiting(unfreeze);
            Tell(_stopped.Where(p => !p.IsSettled), SettledHow.Unconfirmed);
        }
        // N4 fix 2: the report's reasons are the stop's reasons plus what the numbers it carries say (an opponent that came in after the stop is in Remaining, so the stop was not "the acknowledgement alone").
        // The list that goes with an acknowledgement-missing stop is the one the stop saw (an acknowledgement written since does not turn the answer into one that gives a reason that is not there).
        var finalWhy = stopWhy | (remainingNow > 0 ? ResolveBlock.Opponents : ResolveBlock.None) | (!blocked && awaitingNow.Count > 0 ? ResolveBlock.AckMissing : ResolveBlock.None);
        var finalList = (stopWhy & ResolveBlock.AckMissing) != 0 && stopList is not null ? stopList : awaitingNow.Count > 0 ? awaitingNow : null;
        return new ResolveReport(action, resolved, remainingNow, replaced, blocked, goneN, finalList, BusyAckOnly: blocked && finalWhy == ResolveBlock.AckMissing, Why: finalWhy, LeftRunning: leftRunning, RangDuring: rangDuring, Told: tally.Told.Values.ToList());
    }

    /// <summary>
    /// N4 first slice (design D2, I5): writes the person's acknowledgement ("残る危険を承知で進める") of one detection that needs it (the caller has already checked the password).
    /// It is taken only while the mark is the detection's mark now (its class and opponents are the ones the person looked at); a number that is not there, a mark that differs and a detection that already has a valid acknowledgement are refused.
    /// </summary>
    public AcknowledgeKind Acknowledge(int detectionId, string? mark) => Acknowledge(detectionId, mark, out _);

    /// <summary>
    /// As above, with the detections that wait for an acknowledgement read in the SAME _state section as the decision (N4 fix 1: what a refusal tells the person is the list the refusal was decided against, not an earlier one;
    /// after an acknowledgement it is the list as of that acknowledgement).
    /// </summary>
    public AcknowledgeKind Acknowledge(int detectionId, string? mark, out IReadOnlyList<DetectionAckInfo> awaiting)
    {
        _opt.AtAcknowledgeEntry?.Invoke();   // tests only
        lock (_state)
        {
            var kind = _acks.Acknowledge(detectionId, mark);
            if (kind == AcknowledgeKind.Acked) RecordingIfOpen(h => h.Ack());   // 1.4
            awaiting = _acks.Awaiting();
            return kind;
        }
    }

    /// <summary>The detections that need an acknowledgement and do not have a valid one now (id, mark, reasons).</summary>
    public IReadOnlyList<DetectionAckInfo> DetectionsAwaitingAck() { lock (_state) return _acks.Awaiting(); }

    private enum ReplaceResult { Replaced, NotTarget, Blocked, BlockedByAck }

    private static ResolveBlock WhyOf(bool opponents, bool inHand, bool ack) =>
        (opponents ? ResolveBlock.Opponents : ResolveBlock.None) | (inHand ? ResolveBlock.InHand : ResolveBlock.None) | (ack ? ResolveBlock.AckMissing : ResolveBlock.None);

    /// <summary>N4 fix 2 (call under _state): a ring is open (K1) or a deletion is being handed over (K3) in some place's watch, each read under that watch's own gate (order _state then _gate).</summary>
    private bool AnyWatchNotIdle()
    {
        // N4 fix 5: the same form as every reading of this kind: the tally (rings made and deletions received, in any watch) is read before the watches are read one by one, and read again after; each watch is read under its own gate and let go,
        // so one read as idle can have a ring or a deletion come in at once after. A tally that moved is a detection in hand, whichever watch it came into.
        long g0 = _gen.Value;
        foreach (var q in _places)
        {
            if (q.Watch is not { } qw) continue;
            if (!qw.IsIdle) return true;
            _opt.AfterWatchRead?.Invoke(q.Path);   // tests only
        }
        return _gen.Value != g0;
    }

    /// <summary>
    /// Put the missing decoys back, P6 -> P1 (DecoysReplaced), then the ordinary inspection (P1 -> P2 / P3 / P4).
    /// R28: the watch is let go (TryDetach) only when, in one _state section, the place is still P6 and every opponent is settled (I5), the place has nothing in hand and the watch accepts its seal.
    /// NotTarget = the place is no longer P6. Blocked = it could not be let go now (an opponent not settled, a ring or an answer in hand): nothing was changed, the place stays P6 with its watch.
    /// </summary>
    /// <param name="why">N4 fix 2: when the place was not let go, every thing that held it, read in the one _state section of the decision (None when it was let go or is not a target).</param>
    /// <param name="awaitingAtStop">When the place was held and a detection had no valid acknowledgement at that decision: the list as of it (the words and the list the person gets are made from the same copy).</param>
    private ReplaceResult ReplaceAndInspect(PlaceRuntime p, bool unfreeze, out ResolveBlock why, out List<DetectionAckInfo>? awaitingAtStop)
    {
        why = ResolveBlock.None; awaitingAtStop = null;
        lock (_inspect)
        {
            bool notP6 = false;
            var seen = ResolveBlock.None; List<DetectionAckInfo>? seenList = null;
            long gen0 = 0;
            var d = TryDetachWith(p, () =>
            {
                if (p.State != PlaceState.P6RangCleaning) { notP6 = true; return false; }
                // N4 fix 2: the count of rings made and deletions received is read FIRST, before any watch is asked whether it is idle. The seal of this place's watch asks it again (sealCheck below): a ring or a deletion that came
                // into another watch after that watch was read as idle (it holds its own gate only, so it can) moves the count, and the place is not let go (the person asks again; nothing was changed).
                gen0 = _gen.Value;
                var w = ResolveBlock.None;
                if (!_stopped.All(s => s.IsSettled)) w |= ResolveBlock.Opponents;   // I5
                // N4 fix 1 (I5 "全部の検知が済み"): no detection is being judged in ANY place, read in this same _state section as the seal of this place's watch. A ring or an answer in hand anywhere (K2, K4: _ringsInFlight) and a ring open or
                // a deletion being handed over in any place's watch (K1, K3: its own _gate, asked under _state as TrySeal does; this place's own watch is one of them, so that the reasons below are all of them, not the first that is found).
                if (_ringsInFlight > 0 || PlaceWorking(p) || AnyWatchNotIdle()) w |= ResolveBlock.InHand;
                if (_acks.AnyAwaitingFor(unfreeze)) { w |= ResolveBlock.AckMissing; seenList = _acks.Awaiting(unfreeze); }   // D2: a detection that needs an acknowledgement has a valid one
                seen = w;
                if (w != ResolveBlock.None) return false;
                _opt.AfterSealChecksRead?.Invoke();   // tests only
                return true;
            }, false, null, () => _gen.Value == gen0);
            if (!IsOff(d))
            {
                if (notP6) return ReplaceResult.NotTarget;
                // The seal was refused (this place's own ring or deletion, or the count moved since the checks): a detection is in hand, which the checks above did not see.
                if (d is DetachResult.SealFailed or DetachResult.Busy) seen |= ResolveBlock.InHand;
                why = seen; awaitingAtStop = seenList;
                Note(p.Path + ": not cleaned up now (" + d + "): an opponent is not settled, a detection has no acknowledgement or a ring is still in hand");
                return seen == ResolveBlock.AckMissing ? ReplaceResult.BlockedByAck : ReplaceResult.Blocked;
            }
            // (the locks and the change notices are let go before anything is put back; the watch is taken again by the inspection)
            if (!Directory.Exists(p.Path))
            {
                // Nothing to put back into: the inspection reports the place as gone.
                Note(p.Path + ": the place is gone; no decoys put back");
            }
            else
            {
                try
                {
                    string lf = _opt.LedgerFileFor(p.Path);
                    var load = LedgerStore.Load(lf);
                    if (load.Status == LedgerLoadStatus.Ok)
                    {
                        var r = DecoyPlacer.RestoreMissing(p.Path, load.Ledger!);
                        if (r.Restored.Count > 0) LedgerStore.Save(lf, r.Ledger);
                        if (r.Failed.Count > 0) Note(p.Path + ": " + r.Failed.Count + " decoy(s) could not be put back");
                    }
                    else if (load.Status == LedgerLoadStatus.Corrupt) Note(p.Path + ": the decoy record is unusable: " + load.Problem);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    Note(p.Path + ": putting the decoys back failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
            lock (_state)
            {
                var t = NextGuarded(p, PlaceEvent.DecoysReplaced);   // R28: P6 is left only with the count at 0 (the watch is gone, so nothing new can have come)
                if (!t.Accepted) return ReplaceResult.Blocked;
                Moved(p, p.State, PlaceEvent.DecoysReplaced, t.State);
                RecordingIfOpen(h => h.Acted());   // 1.4: the clean-up is the person's operation
                p.State = t.State;
                p.Prior = null;
                p.Ledger = null;
                p.NotifyFailed = false;
            }
        }
        InspectSafe(p);
        return ReplaceResult.Replaced;
    }

    // ---- the answer to "read the status" ----

    /// <summary>U3: marks the time of a person-decided settlement (see _personActs).</summary>
    private readonly struct PersonActing : IDisposable
    {
        private readonly WatchEngine _engine;
        public PersonActing(WatchEngine engine) { _engine = engine; lock (engine._state) engine._personActs++; }
        public void Dispose() { lock (_engine._state) _engine._personActs++; }
    }

    /// <summary>
    /// U3: a freeze the answer could not confirm within its limit (a loaded machine; a thread that stopped later) is looked at again when the state is asked (StartRecheck), and a row whose process is now seen stopped says so.
    /// Nothing is frozen, let go or ended. The OS is read outside _state. A row is rewritten only if it is still the very row that was looked at (no other answer touched it) and no operation of a person
    /// (Resolve) is under way or has begun meanwhile. _rowVer is not advanced: it is the same opponent of the same answer, and what a person judged about it stays valid. Never throws.
    /// </summary>
    private void RecheckUnconfirmed()
    {
        if (Monitor.IsEntered(_state)) return;   // asked from under _state: the OS is not read and the list is not saved there
        if (Interlocked.CompareExchange(ref _looking, 1, 0) != 0) return;   // another question is looking: this one is answered with what is known
        try
        {
            if (Holder is not { } holder) return;
            long acts; List<StoppedParty> open;
            lock (_state)
            {
                acts = _personActs;
                open = _stopped.Where(NeedsLook).ToList();
            }
            if (open.Count == 0 || (acts & 1) != 0) return;
            var seen = holder.LookAgain(open);
            if (seen.Count == 0) return;
            bool changed = false;
            lock (_state)
            {
                if (_disposed || _personActs != acts) return;
                foreach (var row in seen)
                {
                    int at = _stopped.FindIndex(p => ReferenceEquals(p, row));
                    if (at < 0) continue;
                    var held = _stopped[at] = row with { Frozen = true, Note = WithoutNotConfirmed(row.Note) };
                    RecordingIfOpen(h => h.Party(IdOf(held), held, true));   // 1.4
                    changed = true;
                }
            }
            if (changed) SaveStopped();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { Note("looking again at a freeze that was not confirmed failed: " + e.GetType().Name + ": " + e.Message); }
        finally { Volatile.Write(ref _looking, 0); }
    }

    // The words of StopResponder that say "not confirmed": they go when the freeze is confirmed later. What else the note says stays.
    private static string? WithoutNotConfirmed(string? note)
    {
        var left = note?.Split(" / ").Where(s => s is not ("frozen call accepted but a thread was still running" or "its threads could not be read, so the freeze is not confirmed")).ToList();
        return left is null or { Count: 0 } ? null : string.Join(" / ", left);
    }

    /// <summary>Tests only (U3): where the later look runs (null, the product: on a thread of the pool).</summary>
    internal Action<Action>? RecheckRunner { get; set; }

    // The answer never waits for the look (it reads the whole system, on a machine that may be loaded: a late answer is what emptied the detection window). What it finds is in the next answer.
    private void StartRecheck()
    {
        bool any;
        lock (_state) any = _stopped.Any(NeedsLook);
        if (!any) return;
        if (RecheckRunner is { } run) run(RecheckUnconfirmed); else Task.Run(RecheckUnconfirmed);
    }

    private static bool NeedsLook(StoppedParty p) => !p.IsSettled && !p.Frozen && !p.TerminateOnly && p.PutInJob is not null;

    public StatusResponse BuildStatus(string version, DateTimeOffset now)
    {
        StartRecheck();
        List<PlaceSnapshot> snaps;
        List<(string Path, PlaceState State, DecoyWatch? Watch, DateTimeOffset? Last)> rows;
        ServiceFacts facts;
        List<StoppedParty> stopped;
        string? attribution;
        bool openedOnly;
        lock (_state)
        {
            stopped = _stopped.ToList();
            attribution = _lastAttribution;
            openedOnly = _openFirst && _notOpenOnly.Value == _openBase;
            snaps = _places.Select(p => HasDeadWatch(p) ? new PlaceSnapshot(PlaceState.P3PartialGap) : new PlaceSnapshot(p.State, p.Prior)).ToList();
            rows = _places.Select(p => (p.Path, p.State == PlaceState.P2Watching && HasDeadWatch(p) ? PlaceState.P3PartialGap : p.State, p.Watch, p.LastChecked)).ToList();
            facts = new ServiceFacts
            {
                StartupInspectionRunning = _startupRunning,
                UnfinishedSubjects = _stopped.Any(s => !s.IsSettled),   // an opponent not yet settled keeps the alert
                JudgingDetection = _ringsInFlight > 0,
            };
        }
        var st = OverallStatusCalculator.Compute(snaps, facts);
        var places = rows.Select(r =>
        {
            var u = r.Watch?.CountUsable();
            return new PlaceStatus(r.Path, r.State, u?.Usable ?? 0, u?.Total ?? DecoyPlan.HeadCount, r.Last);
        }).ToList();
        return new StatusResponse(st.Id, st.Condition, st.Tray, places, version, now, stopped, attribution, _attrSettings,
            OpenedOnly: openedOnly ? true : null);
    }

    /// <summary>The place would be called "watching" (P2, or being inspected again from P2), but its change notices are lost or it has no watch that has finished its start at this moment (being built anew, being removed): the screen says "partly" instead. Call under _state.</summary>
    private static bool HasDeadWatch(PlaceRuntime p) =>
        Blind(p) && (p.State == PlaceState.P2Watching || (p.State == PlaceState.P1Inspecting && p.Prior == PlaceState.P2Watching));

    /// <summary>Change notices lost, or no watch that has finished its start at this moment. Call under _state.</summary>
    private static bool Blind(PlaceRuntime p) => p.NotifyFailed || p.Watch is not { Listening: true };

    // ---- the running loop ----

    // PROVISIONAL (仮置き): how soon a place whose change notices failed is tried again. The inspection the failure asks for can come while the failure is still being handled; it passes the place over, and nothing would ask again.
    private static readonly TimeSpan RepairInterval = TimeSpan.FromSeconds(2);

    private TimeSpan NextInspectionIn(TimeSpan interval)
    {
        lock (_state) return interval > RepairInterval && _places.Any(p => p.NotifyFailed && p.State is PlaceState.P1Inspecting or PlaceState.P2Watching or PlaceState.P3PartialGap) ? RepairInterval : interval;
    }

    /// <summary>Startup inspection, then an inspection every <paramref name="interval"/> (or sooner when a watch asks for one) until cancelled.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken ct)
    {
        await Task.Run(RunStartupInspection, CancellationToken.None).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            try { await _wake.WaitAsync(NextInspectionIn(interval), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            if (ct.IsCancellationRequested) break;
            await Task.Run(InspectPeriodic, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        List<DecoyWatch> all;
        lock (_state)
        {
            if (_disposed) return;
            _disposed = true;
            all = _places.Where(p => p.Watch is not null).Select(p => p.Watch!).ToList();
            foreach (var p in _places) p.Watch = null;
        }
        foreach (var w in all) w.Dispose();
        try { _opt.Source?.Stop(); } catch (Exception e) when (e is InvalidOperationException or IOException) { }
        _responder?.Dispose();
        _keeper?.Dispose();   // B72: the file stays: the next run lists them again
        StopHistory();   // 1.4: last, so that nothing above waits for it
    }
}
