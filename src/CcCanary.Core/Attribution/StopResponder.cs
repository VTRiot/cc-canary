using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Attribution;

/// <summary>
/// What the answer to a ring may do to the broken decoy lock(s) that hold the other side. SetLimit: the upper bound of the lock counted from its break (the deadline read at the start of the answer + the margin).
/// Release: let the lock go (called once the freeze calls are made, before the freeze is looked at).
/// </summary>
public sealed record RingHold(Action<TimeSpan> SetLimit, Action Release);

/// <summary>What the response to one ring did. Parties = everyone looked at as a freezing target, with whether the freeze was confirmed.</summary>
/// <param name="Error">Null when the answer ran to its end. Else the error that stopped it midway: Parties then holds everyone looked at up to there (the ones not reached are listed as not frozen).</param>
/// <param name="DescendantsNotReached">How many places the walk below a culprit or an origin stopped at a limit (at most <see cref="StopResponder.MaxDescendants"/> descendants, the same number of ended relays with nothing alive below them, <see cref="StopResponder.MaxLiveRelays"/> of the others, and a depth): a live descendant left out, or a relay that was not walked and has a record with no end seen somewhere below it (B66: a relay with nothing alive below it in the record is not counted); also each child alive in the record that the OS could not be asked about (unless the exclusion policy would not freeze it anyway). One place may hide many processes, so this is not a count of live processes). What lies below the ones left out by a limit is not counted. 0 = nothing counted here (B49-7: a child the record says has ended that was not asked of the OS past StopResponder.MaxEndedChecks is not counted for that: the walk passes through it as a relay, and it is counted only when a limit of the relays or the depth cuts its branch, as for any relay).</param>
/// <param name="Window">N4 fix 5: the three settings values this answer's matching was made with (read once at its start; null = the answer made no matching: nothing was touched). The reading of the history that comes after the answer (a stretch registered meanwhile) uses this same window, never the settings of that later moment.</param>
/// <param name="LateMiss">N4 fix 5: set by the owner (WatchEngine.AnswerWithSourceState): asked once, at the place where the answer is put in the lists, with Window: "did the history miss something this answer did not see" (the source stopped, or a stretch touching the same times was registered since the answer began). The owner adds the reason there; the answer itself does not know.</param>
/// <param name="AckReasons">N4 first slice: why this answer is a detection that needs the person's acknowledgement ("承知が要る検知", design D2): the owner is not known (MainUnknown), some touches were not looked at (UnseenTouches), or the owner has ended and no origin agent is known (MainEndedNoOrigin). None = the owner is decided (a detection that is settled by its opponents alone), or the answer had nothing to answer (no touch at all).</param>
public sealed record StopOutcome(AttributionKind Kind, string Reason, IReadOnlyList<StoppedParty> Parties, string? Error = null, int DescendantsNotReached = 0, AckReason AckReasons = AckReason.None,
    AttributionSettings? Window = null, Func<AttributionSettings?, bool>? LateMiss = null, IReadOnlyList<Lineage>? Lineages = null)   // 1.4: the candidates as they were read (for the detection record only)
{
    /// <summary>B66: who the places counted in DescendantsNotReached are (the one left out, or the head of the branch that was not walked), so that an acknowledgement is not taken to cover others. Null = none.</summary>
    public IReadOnlyCollection<ProcessIdentity>? NotReached { get; init; }
}

/// <summary>N4 first slice: the reasons that make a detection one that needs the person's acknowledgement (design D2). They can be combined.</summary>
[Flags]
public enum AckReason
{
    None = 0,
    /// <summary>The owner was not decided: the attribution is unknown (the match is unknown, the record is missing, ETW is not running, a stretch of lost events).</summary>
    MainUnknown = 1,
    /// <summary>Some touches could not be looked at (more than one answer keeps), so who made them is not known.</summary>
    UnseenTouches = 2,
    /// <summary>A decided owner has already ended and the record names no origin agent for it (none above it, and it is not a registered agent itself): the live registered agents were frozen instead. An origin that is known but has ended is not this reason.</summary>
    MainEndedNoOrigin = 4,
    /// <summary>B66: the owner is decided, but something below it (or below its origin) was not dealt with: a limit left it out, or the record shows it running and the OS could not be read (StopOutcome.DescendantsNotReached).
    /// It says nothing about who deleted: the verdict is not changed by it, and unfreezing ("false alarm") does not ask for it alone.</summary>
    LeftUnstopped = 8,
}

/// <summary>
/// Ring -> who did it -> freeze them (design 「鳴ってから止まるまで」2, 3 and 「凍結の相手」).
/// Targets: the culprit, then its origin AI agent (B49-6, design D3: the culprit itself when it is a registered agent, else the nearest registered agent above it; nothing above or beside that agent). When several processes are candidates, all of them (and their origin agents); when the candidates lie in a stretch the history lost events in (design D5), every live registered AI agent as well.
/// B65: when a culprit (or candidate) is WSL's file relay (DllHost.exe), also the nearest registered agent above each running wsl.exe (WslOriginRole).
/// When the culprit is not decided (Unknown: late or lost records, an inconsistent record, or nobody found), every live registered AI agent is frozen instead (design 「凍結の相手」: 記録が欠けた・ETW が死んでいる・不明 -> 登録の AI エージェントを全部),
/// and nothing outside the registry (never a guess wider than that). The same goes for a decided culprit that has already ended (the OS has no such process) when the record names no origin agent for it (an origin that is known but has ended is not that: its live descendants are frozen, not the registry). "Live" = the OS still has that PID with the same start time (B49-7: also when the record says it ended; the record's end is then wrong). The exclusion policy applies as for any target.
/// A target that the exclusion policy forbids is listed (Frozen=false, with the reason) and never touched. A process is only put in the job when its PID and start time match the OS now.
/// </summary>
public sealed class StopResponder : IDisposable
{
    /// <summary>The start time from the record (an ETW time) and the OS's own start time are the same process within this. PROVISIONAL: not measured against the real ETW yet.</summary>
    public static readonly long StartToleranceTicks = 50 * TimeSpan.TicksPerMillisecond;
    private readonly AttributionBook _book;
    private readonly FreezeExclusionPolicy _policy;
    private readonly AgentRegistry _agents;
    private readonly bool _killOnClose;
    private readonly Func<int, string?> _imagePathOf;
    private readonly Func<long> _elapsedMs;
    private readonly Action<int> _sleepMs;
    private readonly Func<ProcessIdentity, bool>? _mayFreeze;
    private readonly object _gate = new();
    private readonly List<FreezeJob> _jobs = new();
    private readonly List<(ProcessIdentity Id, FreezeJob Job)> _members = new();   // who was put in which job (for ending / unfreezing them later)
    private bool _disposed;
    /// <summary>B72: taken over from an earlier run of the service with a job that could not be opened again (its names are kept: a later run asks again): they can be ended, not unfrozen. The key is the OS identity that was put in the job.</summary>
    private readonly Dictionary<ProcessIdentity, IReadOnlyList<string>> _orphans = new();

    /// <summary>B71: at most this many of the answer's jobs (the first one and the newest ones) are tried for one more process before it gets a job of its own (each try is an OS call made while the decoy's lock is held).</summary>
    internal const int MaxJobsTried = 8;

    /// <summary>Tests only: runs on every job this responder makes (to put a fake OS view and clock in it).</summary>
    internal Action<FreezeJob>? JobSetup { get; set; }

    /// <param name="killOnClose">Tests only: closing a job ends its members. The product leaves them frozen if the service dies.</param>
    /// <param name="imagePathOf">Reads a live process's image path (null when it cannot be read). Default: the OS.</param>
    /// <param name="elapsedMs">Tests only: a clock in milliseconds for the waiting loop (default: the real one).</param>
    /// <param name="sleepMs">Tests only: what "wait 10 ms" does between two looks at the record (default: sleeps). A test lets its fake clock advance here, so waiting is tested without waiting.</param>
    /// <param name="mayFreeze">Tests and the real-run bench only: asked right before a process is put in a job, with the identity the OS gives now; false = it is listed as not frozen. It can only refuse. Null (the product) = nothing more is asked.</param>
    public StopResponder(AttributionBook book, FreezeExclusionPolicy policy, AgentRegistry? agents = null, bool killOnClose = false, Func<int, string?>? imagePathOf = null,
        Func<long>? elapsedMs = null, Action<int>? sleepMs = null, Func<ProcessIdentity, bool>? mayFreeze = null)
    {
        _mayFreeze = mayFreeze;
        _book = book; _policy = policy; _agents = agents ?? AgentRegistry.Default(); _killOnClose = killOnClose;
        _imagePathOf = imagePathOf ?? ImagePath.Of;
        _elapsedMs = elapsedMs ?? (() => Environment.TickCount64);
        _sleepMs = sleepMs ?? (ms => Thread.Sleep(ms));
    }

    /// <summary>The role of a registered agent frozen only because the culprit is not decided.</summary>
    public const string RegisteredAgentRole = "登録のエージェント";

    /// <summary>The role of a process that was alive under the culprit (or its origin agent) when the freeze was made (design 「凍結の相手」: 主 → 元のエージェント → 子孫).</summary>
    public const string DescendantRole = "子孫";

    /// <summary>
    /// The most live descendants one answer puts in the job. PROVISIONAL (仮置き): the freeze of the descendants must stay inside the same wait as the rest (the check of the job looks at every process of it,
    /// and ConfirmLimitMs is 1000 ms); a few hundred is more than one agent's tools normally have running at once. Not measured on a real agent tree. Past it the rest are not frozen and their number is in StopOutcome.DescendantsNotReached.
    /// The same number bounds the ended relays walked through that have nothing alive below them in the record (B66: the others have <see cref="DefaultMaxLiveRelays"/>).
    /// </summary>
    public const int DefaultMaxDescendants = 256;

    /// <summary>
    /// B66: the most ended relays with something alive below them that one answer walks through. PROVISIONAL (仮置き): their number is that of the running processes times the ended shells above each, so a few hundred at most
    /// (measured 0 to 4 per agent, 2026-12-26); far above that, so that this is only a stop for a broken record. Walking through one costs a look in the map, not a call of the OS.
    /// </summary>
    public const int DefaultMaxLiveRelays = 4096;

    /// <summary>Tests only: the limit above, lowered so that a test does not have to start hundreds of processes.</summary>
    internal int MaxDescendants { get; set; } = DefaultMaxDescendants;

    /// <summary>Tests only: the limit above it, lowered for the same reason.</summary>
    internal int MaxLiveRelays { get; set; } = DefaultMaxLiveRelays;

    /// <summary>Tests only: what the walk below the culprit reads from the OS for a child (alive in the record, or, B49-7, ended in the record within MaxEndedChecks) (default: ProcessProbe.Read). Gone / Unknown / Same with its start time.</summary>
    internal Func<int, (IdentityCheck, ProcessIdentity)> OsRead { get; set; } = ProcessProbe.Read;

    /// <summary>B65: tests only: how a command line is read from the OS when the record has none (default: the OS).</summary>
    internal Func<int, string?> CommandLineOf { get; set; } = WslRelay.CommandLineOf;

    /// <param name="ShownName">B65: what the list calls it instead of the image name (null = the image name).</param>
    private sealed record Target(ProcessIdentity Id, ProcessRecord? Record, string Role, string? ShownName = null);

    /// <param name="wait">Tests only: overrides the deadline. Null (the product) = the deadline in the settings now in force, read when this ring starts (a change applies from the next ring).</param>
    public StopOutcome Respond(string decoyPath, DateTimeOffset ringTime, uint? lockAccess, TimeSpan? wait = null, RingHold? hold = null)
        => Respond(new[] { (decoyPath, ringTime) }, lockAccess, wait, hold: hold);

    /// <summary>
    /// One answer for several touched paths (ordinary files deleted in a place in P6, gathered while the last answer was running): who did any of them, then the same freezing as for a decoy.
    /// </summary>
    /// <param name="sourceNotReading">B49a: True when the reader of the history (ETW) was not reading when this answer began (asked once by the owner, WatchEngine.AnswerWithSourceState): the match may lack the events of these touches, so the live registered agents are frozen as well as whoever the match decided, and the reason MainUnknown is set. No touch at all (and none unseen) is still no ring to answer: nobody is frozen.</param>
    /// <param name="unseen">True when some of the touches could not be looked at (more of them than one answer keeps): who did them is not known, so the live registered AI agents are frozen as well as whoever the looked-at ones name (the "not decided" path of the design, never a wider guess than the registry).</param>
    public StopOutcome Respond(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, uint? lockAccess, TimeSpan? wait = null, bool unseen = false, RingHold? hold = null, bool sourceNotReading = false)
    {
        // Only touches that could not be looked at (nothing to look at): who did them is not known, so the live registered agents are frozen (the "not decided" path).
        if (touched.Count == 0 && unseen) return Freeze(new AttributionResult(AttributionKind.Unknown, Array.Empty<ProcessIdentity>(), "touches that could not be looked at: who did them is not known"), LiveRegisteredAgents(), hold, AckReason.UnseenTouches | (sourceNotReading ? AckReason.MainUnknown : AckReason.None));
        long start = _elapsedMs();
        var settings = _book.Settings;   // the three values (before, after, deadline) are read ONCE: a change of the detail settings applies from the next answer, never in the middle of this one
        return RespondWith(touched, lockAccess, wait, unseen, sourceNotReading, hold, start, settings) with { Window = settings };
    }

    private StopOutcome RespondWith(IReadOnlyList<(string Path, DateTimeOffset Time)> touched, uint? lockAccess, TimeSpan? wait, bool unseen, bool sourceNotReading, RingHold? hold, long start, AttributionSettings settings)
    {
        TimeSpan limit = wait ?? TimeSpan.FromMilliseconds(settings.DeadlineMs);
        // The lock that holds the other side may be kept until this deadline + the margin, counted from its break: the same value this answer waits with, so a lock is never let go by its timer
        // before the answer has had its whole deadline (and the freeze call after it). A failing hook is not allowed to stop the answer.
        TrySetHoldLimit(hold, limit + TimeSpan.FromMilliseconds(AttributionSettings.LockHoldAfterDeadlineMs));
        AttributionResult r;
        while (true)
        {
            r = _book.Attribute(touched, lockAccess, settings);
            // Nothing known yet is worth waiting for (the record arrives late); anything decided, inconsistent, or with a hole in the history (events lost: waiting does not bring them back), is not.
            if (r.Kind != AttributionKind.Unknown || r.Why is UnknownWhy.Inconsistent or UnknownWhy.EventsLost || _elapsedMs() - start >= limit.TotalMilliseconds) break;
            _sleepMs(10);
        }
        if (r.Kind == AttributionKind.Unknown)
        {
            // Nothing was touched = no ring to answer: nobody is frozen for it.
            if (touched.Count == 0) return new StopOutcome(r.Kind, r.Reason, Array.Empty<StoppedParty>());
            return Freeze(r, LiveRegisteredAgents(), hold, (unseen ? AckReason.UnseenTouches : AckReason.None) | (sourceNotReading ? AckReason.MainUnknown : AckReason.None));
        }

        var targets = new List<Target>();
        void AddTarget(ProcessIdentity id, ProcessRecord? rec, string role) { if (targets.All(t => t.Id != id)) targets.Add(new Target(id, rec, role)); }
        string culpritRole = r.Kind == AttributionKind.Unique ? "主" : "候補";
        foreach (var id in r.Candidates) AddTarget(id, _book.Processes.Find(id), culpritRole);
        // B49-6 (design D3, line 85): the origin of each candidate is the candidate itself when it is a registered agent (then it is already in the list as the owner or a candidate: nothing is added, and the agent above it is not),
        // otherwise the nearest registered agent above it.
        // B49-6: the origin of each candidate is chosen ONCE here and used for the targets and for "the origin is known" below (reading the record twice could give two answers if it changes in between).
        var origins = r.Candidates.Select(OriginOf).ToList();
        foreach (var (_, _, origin) in origins)
            if (origin is not null) AddTarget(origin.Identity, origin, OriginRole);
        // B65: WSL's file relay is not below whoever ran the command, so the agent is looked for above the wsl.exe running now. The relay itself stays a target as any other.
        // These are not "the origin of the record" for the widening below (a wsl.exe running now is not proof it gave this command).
        var wslRelays = r.Candidates.Where(IsWslRelay).ToHashSet();
        for (int i = 0; i < targets.Count; i++) if (wslRelays.Contains(targets[i].Id)) targets[i] = targets[i] with { ShownName = WslRelay.ShownName };
        if (wslRelays.Count > 0)
            foreach (var (wsl, agent) in LiveWslWithAgents())
            {
                AddTarget(agent.Identity, agent, WslOriginRole);
                // Below several candidates nothing is walked, so the wsl.exe itself is put in the list there: ending it is what stops a delete that runs inside WSL (docs/03 section 20). With one culprit the walk finds it.
                if (r.Kind != AttributionKind.Unique) AddTarget(wsl.Identity, wsl, DescendantRole);
            }

        // Decided culprit that has already ended, and the record names no origin agent for it: nobody decided is left to freeze, so the live registered agents are
        // (design 「凍結の相手」168: 一意・既に終了 ... 元も不明なら登録の AI 全部). A culprit still running, or an origin found in the record (running or ended), never widens it:
        // B44: an origin that is known but has ended is frozen through its live descendants only (the record's live children of it), never by the whole registry.
        var ack = AckReason.None;
        // B49a fix 2: the live registered agents added on top of whoever the match decided are NOT put in the list of the targets here. The decided ones (the owner, the candidates, the origins) and what the walk finds below them are dealt with
        // exactly as when no registered agent is added; the registry is added after all of that is done (Freeze, lateAgents), so the state of the source can never change the result for the decided ones.
        bool addRegistry = false;
        // N4 fix 1 (design D5): several candidates in a stretch the history lost events in are "the owner is not known" too (the loss goes into the class of the detection and so into its mark; B44: the live registered agents are frozen with the candidates, below).
        // B44 (design D5, 87: the first judgement of several candidates in a stretch of lost events is "all the candidates and the registered AI agents"): the candidates may not include the real owner that the lost events hid, so the live registered agents are added too.
        if (r.Kind == AttributionKind.Multiple && r.LossInWindow)
        {
            ack |= AckReason.MainUnknown;
            addRegistry = true;
        }
        // N4 fix 1 / B44 (design 168, 1003): "the origin is not known" is only when the record names no origin at all. An origin that is in the record (running or ended), or an ended culprit that is itself a registered agent
        // (it is its own origin), is a known origin: nothing is widened to the registry and the detection needs no acknowledgement for it (the live descendants of the origin and of the culprit are the ones frozen with them).
        // The condition that widens and the condition that asks for the acknowledgement are the same one.
        if (r.Kind == AttributionKind.Unique && r.Candidates.All(HasEnded) && !origins.Any(o => o.Origin is not null))
        {
            ack |= AckReason.MainEndedNoOrigin;
            addRegistry = true;
        }

        // B49a (design 171: the record is lacking / ETW is dead / not known -> every live registered AI agent): the reader of the history was not reading when this answer began, so the match may lack the very events of this touch
        // whatever it says (a unique owner, several candidates): the live registered agents are added to whoever the match decided, found the same way as for the other rows. The reason is MainUnknown, as the owner asked for the person's acknowledgement before.
        if (sourceNotReading) ack |= AckReason.MainUnknown;
        if (unseen) ack |= AckReason.UnseenTouches;
        if (unseen || sourceNotReading) addRegistry = true;

        var lineages = origins.Select(o => o.Read with { ViaWsl = wslRelays.Contains(o.Read.Id) }).ToList();   // 1.4: memory only
        return Freeze(r, targets, hold, ack, addRegistry ? LiveRegisteredAgents() : null) with { Lineages = lineages };
    }


    /// <summary>B49-6 (design D3, line 85): the origin agent of a candidate: itself when it is a registered agent, otherwise the nearest registered agent among its ancestors in the record. Null when there is none.</summary>
    // B49-6: the record of the candidate is read ONCE; whether it is itself a registered agent and the chain above it are judged from that same version (a record completed in between could otherwise pick an agent neither version names).
    // 1.4: what was read goes back with the origin, so the detection record is judged from the same version.
    private (Lineage Read, ProcessIdentity Id, ProcessRecord? Origin) OriginOf(ProcessIdentity id)
    {
        if (_book.Processes.Find(id) is not { } self) return (new Lineage(id, null, Array.Empty<ProcessRecord>()), id, null);
        var above = _book.Processes.Ancestors(self);
        return (new Lineage(id, self, above), id, _agents.Origin(self, above));
    }

    private static void TrySetHoldLimit(RingHold? hold, TimeSpan total)
    {
        if (hold is null) return;
        try { hold.SetLimit(total); }
        catch (Exception e) when (e is not OutOfMemoryException) { }   // the lock keeps the bound it was given at its break
    }

    private const string OriginRole = "元のエージェント";

    /// <summary>B65: the origin agent found above a running wsl.exe when WSL's file relay touched the decoy. Treated as <see cref="OriginRole"/> everywhere.</summary>
    public const string WslOriginRole = "元のエージェント（WSL を使用中）";

    private static bool IsOrigin(string role) => role is OriginRole or WslOriginRole;

    private bool IsWslRelay(ProcessIdentity id)
    {
        if (_book.Processes.Find(id) is not { } rec) return false;
        if (!string.Equals(rec.DisplayName, "dllhost.exe", StringComparison.OrdinalIgnoreCase)) return false;   // before anything is read from the OS
        // What is read from the OS below is by PID: only of the very process the record means.
        var (check, os) = ProcessProbe.Read(id.Pid);
        if (check != IdentityCheck.Same || !SameStart(os.StartFileTime, id.StartFileTime)) return false;
        // The real source records no image path, so it is normally read from the OS.
        return WslRelay.Is(rec.DisplayName, rec.ImagePath ?? _imagePathOf(id.Pid),
            () => string.IsNullOrWhiteSpace(rec.CommandLine) ? CommandLineOf(id.Pid) : rec.CommandLine);
    }

    /// <summary>B65: each wsl.exe that is running with the nearest registered agent above it (none above it = a WSL the person opened: nothing is added). The same agent can come back more than once.</summary>
    private IEnumerable<(ProcessRecord Wsl, ProcessRecord Agent)> LiveWslWithAgents()
    {
        foreach (var rec in _book.Processes.Alive())
        {
            if (!string.Equals(rec.DisplayName, WslRelay.ClientImageName, StringComparison.OrdinalIgnoreCase)) continue;
            var (check, os) = ProcessProbe.Read(rec.Pid);
            if (check == IdentityCheck.Gone || (check == IdentityCheck.Same && !SameStart(os.StartFileTime, rec.Start))) continue;
            if (_agents.Origin(_book.Processes.Ancestors(rec)) is { } agent) yield return (rec, agent);
        }
    }

    /// <summary>B49-7: at most this many children that the record says have ended are asked of the OS in one answer (PROVISIONAL: the same size as the bound of the live descendants; the reads are inside the hold of the lock).</summary>
    internal const int MaxEndedChecks = 256;

    /// <summary>The note of a party that was in the job but ended before the freeze took hold: it was not frozen, and the job being confirmed does not make it so.</summary>
    public const string EndedBeforeFreezeNote = "ended before the freeze (it was not frozen)";

    /// <summary>The OS no longer has this process: no such PID, or the PID now has another start time. Unreadable is NOT ended (it may still run; the freeze lists it as not frozen).</summary>
    private static bool HasEnded(ProcessIdentity id)
    {
        var (check, os) = ProcessProbe.Read(id.Pid);
        return check is IdentityCheck.Gone or IdentityCheck.Different
            || (check == IdentityCheck.Same && Math.Abs(os.StartFileTime - id.StartFileTime) > StartToleranceTicks);
    }

    /// <summary>
    /// The registered agents running now. The list is the process record (births and the start-up rundown) without an end, filtered by the registry; each is checked against the OS by PID AND start time:
    /// gone = left out (not a party), another start time = the PID was reused, left out; unreadable = kept (it is listed as not frozen, so the screen does not claim it was stopped).
    /// </summary>
    private List<Target> LiveRegisteredAgents()
    {
        var list = new List<Target>();
        foreach (var rec in _book.Processes.Alive())
        {
            if (_agents.Match(rec) is null) continue;
            var (check, os) = ProcessProbe.Read(rec.Pid);
            if (check == IdentityCheck.Gone) continue;
            if (check == IdentityCheck.Same && Math.Abs(os.StartFileTime - rec.Start) > StartToleranceTicks) continue;
            list.Add(new Target(rec.Identity, rec, RegisteredAgentRole));
        }
        return list;
    }

    /// <param name="lateAgents">B49a fix 2: the live registered agents to add after everything decided (and what lies below it) is dealt with. Any of them that is already in the list (found below the owner or the origin by the walk) is not added twice.</param>
    private StopOutcome Freeze(AttributionResult r, List<Target> targets, RingHold? hold, AckReason ack = AckReason.None, List<Target>? lateAgents = null)
    {
        var parties = new List<(Target T, StoppedParty P, FreezeJob? Job)>();
        var jobs = new List<FreezeJob>();   // B71: the jobs this answer made: one, unless the OS refuses to put someone in it
        var requests = new Dictionary<FreezeJob, FreezeRequest>();   // the freeze call of each job (made at once after each process joined)
        string? error = null;                                        // the error that stopped the answer midway (the ones frozen before it are still listed)
        int descendants = 0;                                         // descendants put in the list
        var skipped = new HashSet<ProcessIdentity>();                // B49a fix 2: the live descendants left out by the limit (a registered agent among them is taken out again when it is added later, below)
        var relaysNotWalked = new HashSet<ProcessIdentity>();                                     // the relays left out by a limit (with something recorded below them)
        var unreadable = new HashSet<ProcessIdentity>();             // B66: alive in the record, the OS could not be asked: not listed and not frozen
        var lateIds = new HashSet<ProcessIdentity>();                // the registered agents added after the walk: nothing is walked below them
        IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessRecord>>? allChildMap = null;   // the children (ended ones too) from the record, read once, when the first root needs it
        IReadOnlySet<ProcessIdentity>? liveBelow = null;   // B66: the ones with a record with no end seen somewhere below them (from the same reading as allChildMap)
        void ReadChildren() { if (allChildMap is null) (allChildMap, liveBelow) = _book.Processes.ChildrenAndLiveBelow(); }
        var walked = new HashSet<ProcessIdentity>();   // the records already looked at below some root (a loop is cut, nobody is looked at twice)
        int relays = 0;                                // relays walked through with nothing alive below them (bounded like the live descendants)
        int liveRelays = 0;                            // B66: relays walked through with something alive below them (a count of its own, of the same size)
        int endedChecks = 0;                           // B49-7: children the record says have ended that were asked of the OS (bounded by MaxEndedChecks)
        var revived = new Dictionary<ProcessIdentity, ProcessRecord>();   // B49-7: children ended in the record that the OS showed running (descendants; listed or left out by the limit)
        var seenOsStart = new Dictionary<ProcessIdentity, long>();       // B49-7: the start time the OS gave when the walk took a descendant (the freeze must meet that same process)

        // The live descendants of a decided culprit and of the AI agent above it (design 「凍結の相手」: 主 → 元のエージェント → 子孫), one generation at a time as each is dealt with:
        // so a process the policy forbids (and everything below it) is never looked below, and the explorer as the culprit has none. Only for a decided culprit (Unique): several candidates or an undecided one keep the old way.
        // A child is taken only if the OS has that PID with that start time now (a reused PID, or one that is gone, is not a descendant and is not even listed). B49-7: this holds for a child the record says has ended too
        // (asked of the OS within MaxEndedChecks): the record's end was wrong and it is a descendant. What is walked below it is what the record links to it (Children, read once):
        // a child born under it after the wrong end (by more than ProcessTable's slack) is not linked in the record and is not found (B49-7: rebuilding those links from times did not converge; the design declares this out of its promise).
        // Each child is classed (alive / ended in the record) by the record as it was when the children were read.
        // B44 fix 1: a child that is not a descendant itself (ended in the record and not running in the OS / not asked, or alive in the record but the OS has no such process / another one under that PID) is NOT listed and NOT frozen,
        // but the walk goes THROUGH it to what the record says lies below it (design 176: all the live ones under the origin, relay shells included). The same exclusion policy judges it from its record
        // (as something found on the way), so a forbidden one (the explorer, the user's windows, ...) is not walked through. Each record is looked at once (a loop is cut), the depth is ProcessTable.MaxChainDepth,
        // and the number of relays walked through (only those with something recorded below them) is bounded by MaxDescendants like the live ones.
        // B66: the relays with a record with no end seen somewhere below them have their own bound (MaxLiveRelays), so the ended shells of a busy agent (the oldest come first in each list) cannot use up the place of a newer one that
        // something still runs under. Only those are counted in notReached when a bound (their number, or the depth) cuts them: below the others the record has nothing alive.
        // B93: whose children are still to be looked for, in the order they were dealt with. Looked for only when everybody listed so far has been dealt with (frozen at once, one after the other):
        // reading the record takes time (it grows with the record), and the culprit and its agent must not run on meanwhile. Who is listed, and in what order, is the same as if each were looked below at once.
        var toWalk = new Queue<Target>();
        void AddChildrenOf(Target t) => toWalk.Enqueue(t);
        void WalkWaiting() { while (toWalk.TryDequeue(out var t)) WalkChildrenOf(t); }
        void WalkChildrenOf(Target t)
        {
            if (r.Kind != AttributionKind.Unique || (t.Role != "主" && !IsOrigin(t.Role) && t.Role != DescendantRole) || lateIds.Contains(t.Id)) return;
            ReadChildren();
            WalkBelow(t.Id, 0);
        }
        void WalkBelow(ProcessIdentity parent, int depth)
        {
            if (!allChildMap!.TryGetValue(parent, out var kids)) return;
            foreach (var k in kids)
            {
                if (targets.Any(x => x.Id == k.Identity)) continue;
                if (!walked.Add(k.Identity)) continue;
                // B49-7 (design 「凍結の相手」, the reading of ⑦): a child the record says has ended is asked of the OS too. When the OS has that PID with that start time, the record's end is wrong
                // and it is a live descendant like any other (an origin the record names is judged the same way: frozen when the OS has it). At most MaxEndedChecks such reads per answer:
                // the record keeps ended processes for ProcessTable.Retention, a busy agent can have thousands of them below it, and the reads are made while the lock is held. Past that bound an ended child
                // is walked through without asking, as before B49-7.
                bool endedInRecord = k.EndFileTime is not null;
                if (!endedInRecord || endedChecks < MaxEndedChecks)
                {
                    if (endedInRecord) endedChecks++;
                    // The OS's answer is one of three (not TryGetIdentity's null, which mixes "gone" with "cannot be read"):
                    // same PID and start time = a descendant; gone, or another process under that PID = not one, walk through. Cannot be read = it is not taken either (it cannot be frozen, and it is not in the list),
                    // but what the record has below it is looked for all the same (B66: before, the branch of one alive in the record was passed over without a word).
                    var (check, osId) = OsRead(k.Pid);
                    if (check == IdentityCheck.Same && Math.Abs(osId.StartFileTime - k.Start) <= StartToleranceTicks)
                    {
                        if (endedInRecord) revived[k.Identity] = k;
                        seenOsStart[k.Identity] = osId.StartFileTime;
                        if (descendants >= MaxDescendants)
                        {
                            // B66: one the policy would not freeze anyway (nor walk below) is not left out by the limit: it is not counted, here or when it is added later
                            if (_policy.Evaluate(new FreezeCandidate(k.Pid, k.DisplayName, k.ImagePath ?? _imagePathOf(k.Pid)), FreezeRole.Ancestor) == FreezeVerdict.Freeze) skipped.Add(k.Identity);
                            continue;
                        }
                        descendants++;
                        targets.Add(new Target(k.Identity, k, DescendantRole));
                        continue;
                    }
                    // B66: the record says it runs and the OS gives no answer: it is left as it is, so it is counted (before the walk goes on below it; one with nothing below it counts too)
                    if (!endedInRecord && check == IdentityCheck.Unknown && _policy.Evaluate(new FreezeCandidate(k.Pid, k.DisplayName, k.ImagePath ?? _imagePathOf(k.Pid)), FreezeRole.Ancestor) == FreezeVerdict.Freeze)
                        unreadable.Add(k.Identity);
                }
                // Not a descendant: walk through it, if the policy lets something found on the way be walked below, and the bounds allow.
                // B44 fix 2: a process with nothing recorded below it has nothing to walk to: it is not a relay, uses none of the relay limit and is never counted as left out.
                if (!allChildMap!.TryGetValue(k.Identity, out var below) || below.Count == 0) continue;
                if (_policy.Evaluate(new FreezeCandidate(k.Pid, k.DisplayName, k.ImagePath), FreezeRole.Ancestor) != FreezeVerdict.Freeze) continue;
                bool live = liveBelow!.Contains(k.Identity);
                if (depth + 1 >= ProcessTable.MaxChainDepth || (live ? liveRelays >= MaxLiveRelays : relays >= MaxDescendants)) { if (live) relaysNotWalked.Add(k.Identity); continue; }
                if (live) liveRelays++; else relays++;
                WalkBelow(k.Identity, depth + 1);
            }
        }
        // The same question for a root that has already ended or whose PID is reused: judged from the record alone (nothing is read from the OS for it).
        void AddChildrenOfEnded(Target t, ProcessRecord? rec)
        {
            string name = rec?.DisplayName ?? "pid " + t.Id.Pid;
            if (_policy.Evaluate(new FreezeCandidate(t.Id.Pid, name, rec?.ImagePath), IsOrigin(t.Role) || t.Role == DescendantRole ? FreezeRole.Ancestor : FreezeRole.Culprit) == FreezeVerdict.Freeze) AddChildrenOf(t);   // B49a fix 2: the origin as something found on the way, anything else as a culprit. B49-7: a descendant too (as when it runs: a forbidden one that ended meanwhile must not open its branch)
        }

        StoppedParty Party(Target t, ProcessRecord? rec, bool frozen, string? note, string? imagePath)
        {
            string name = t.ShownName ?? rec?.DisplayName ?? (imagePath is not null ? Path.GetFileName(imagePath) : "pid " + t.Id.Pid);
            return new StoppedParty(name, t.Id.Pid, DateTimeOffset.FromFileTime(t.Id.StartFileTime), t.Role, frozen, note) { IdentityUnconfirmed = rec?.IdentityUnconfirmed ?? true };   // B63-2: no record = not confirmed
        }

        // B49a fix 2: the live registered agents (lateAgents) are put in the list after everything decided, and what the walk finds below it, has been dealt with: nothing of the decided side depends on whether they are added.
        // One that is not in the list by then is either below the owner or an origin in the record (the walk could not list it: a limit, or the OS could not be read: it is a descendant, judged as one, not walked below, and no longer "not reached")
        // or not below them (the registered-agent addition: judged as a culprit as before, nothing below it is looked at).
        bool lateDone = false;
        void AddLate()
        {
            lateDone = true;
            if (lateAgents is null) return;
            var roots = r.Kind == AttributionKind.Unique ? targets.Where(x => x.Role == "主" || IsOrigin(x.Role)).Select(x => x.Id).ToHashSet() : new HashSet<ProcessIdentity>();
            // B49-7: a registered agent the record says has ended but the OS showed running, left out by the limit, is not in lateAgents (that list is made from the record's live ones): it is added the same way.
            var revivedAgents = revived.Values.Where(x => skipped.Contains(x.Identity) && _agents.Match(x) is not null && lateAgents.All(a => a.Id != x.Identity)).Select(x => new Target(x.Identity, x, RegisteredAgentRole)).ToList();
            foreach (var a in lateAgents.Concat(revivedAgents))
            {
                if (targets.Any(x => x.Id == a.Id)) continue;
                // B49-7: one the walk reached is below the owner or an origin even when the record's chain of parents is cut (a parent the record wrongly ended)
                bool below = roots.Count > 0 && (walked.Contains(a.Id) || _book.Processes.Ancestors(a.Id).Any(x => roots.Contains(x.Identity)));
                if (below && skipped.Remove(a.Id))
                {
                    // B49a: it is listed now, but what the record has below it is not walked (the limit was hit): that cut stays counted as a branch not walked (B66: when something there is alive)
                    ReadChildren();
                    if (liveBelow!.Contains(a.Id)) relaysNotWalked.Add(a.Id);
                }
                lateIds.Add(a.Id);
                unreadable.Remove(a.Id);   // B66: it is in the list now (as not frozen): the person sees it, it is not left out unsaid
                targets.Add(below ? a with { Role = DescendantRole } : a);
            }
        }
        int next = 0;
        try
        {
        for (; ; next++)
        {
            if (next >= targets.Count) WalkWaiting();
            if (next >= targets.Count)
            {
                if (lateDone) break;
                AddLate();
                if (next >= targets.Count) break;
            }
            var t = targets[next];
            var rec = t.Record ?? _book.Processes.Find(t.Id);
            // B51 fix 4: a process whose identity the source could not confirm (its birth was told after the wall clock may have jumped, or the OS gave another start time) is never frozen: the pair is made up,
            // and whoever holds the PID now may pass the tolerance below. Listed as not frozen; what the record has below it is still walked (as for an ended one).
            if (rec?.IdentityUnconfirmed == true)
            { parties.Add((t, Party(t, rec, false, "not frozen: the identity could not be confirmed (the clock may have jumped between its birth and when it was told)", null), null)); AddChildrenOfEnded(t, rec); continue; }
            var os = ProcessProbe.TryGetIdentity(t.Id.Pid);
            if (os is null) { parties.Add((t, Party(t, rec, false, "already ended or cannot be opened", null), null)); AddChildrenOfEnded(t, rec); continue; }
            if (Math.Abs(os.Value.StartFileTime - t.Id.StartFileTime) > StartToleranceTicks)
            { parties.Add((t, Party(t, rec, false, "the PID now belongs to another process (start time differs)", null), null)); AddChildrenOfEnded(t, rec); continue; }
            // B49-7: a descendant the walk took is frozen only if the OS gives exactly the start time it gave then (the tolerance against the record could let a successor under the same PID through)
            if (seenOsStart.TryGetValue(t.Id, out var firstStart) && os.Value.StartFileTime != firstStart)
            { parties.Add((t, Party(t, rec, false, "the PID now belongs to another process (start time differs from when it was found)", null), null)); AddChildrenOfEnded(t, rec); continue; }

            string? path = rec?.ImagePath ?? _imagePathOf(t.Id.Pid);
            string name = rec?.DisplayName ?? (path is not null ? Path.GetFileName(path) : "pid " + t.Id.Pid);
            var verdict = _policy.Evaluate(new FreezeCandidate(t.Id.Pid, name, path), IsOrigin(t.Role) || t.Role == DescendantRole ? FreezeRole.Ancestor : FreezeRole.Culprit);   // a descendant is judged as something found on the way (the user's windows and the explorer are never frozen as one)
            if (verdict != FreezeVerdict.Freeze)
            {
                // B63-1: the real conhost.exe below the culprit is only the console window: it is marked so that the screen does not list it (the row itself is returned as before).
                // All four must hold; the last one is the record as it is now (ended children too; not in the record any more = not marked), not the map the walk read earlier.
                bool screenPart = verdict == FreezeVerdict.ProtectedHostWindow && t.Role == DescendantRole && _policy.IsSystemConhost(name, path) && _book.Processes.KnownChildless(t.Id);
                parties.Add((t, Party(t, rec, false, "not frozen: " + verdict, path) with { IsScreenPart = screenPart }, null)); continue;
            }
            if (_mayFreeze is not null && !_mayFreeze(os.Value)) { parties.Add((t, Party(t, rec, false, "not frozen: refused by the bench", path), null)); continue; }
            AddChildrenOf(t);   // the children of whoever may be frozen (also when the put-in below fails: they still run)

            // Already frozen in a job of ours by an earlier answer (the same opponent seen again, e.g. the tail of the same incident): that job is the one to answer for.
            // A second job would nest around a process the first one still holds, and letting the newest job go would then claim "running again" while the first still holds it.
            FreezeJob? held; lock (_gate) held = _members.Where(m => m.Id == os.Value).Select(m => m.Job).FirstOrDefault();
            if (held is not null && held.IsFrozenPerOs() == true)
            {
                if (!requests.ContainsKey(held)) requests[held] = new FreezeRequest(true, held.ActiveProcesses(), null);
                parties.Add((t, Party(t, rec, false, null, path) with { PutInJob = os.Value }, held));
                continue;
            }

            // B71: a process that already is in a job (a tool that puts its children in one, a packaged app) can only join a new empty job, or one nested in its own: the job that holds the culprit refuses it.
            // The one refused gets a job of its own. A job that is still empty and refuses says nothing about nesting (no right): then no further job is made for it.
            FreezeJob? job = null;
            var at = AttachResult.AssignFailed;
            bool emptyRefused = false;
            foreach (var j in jobs.Count <= MaxJobsTried ? jobs : jobs.Take(1).Concat(jobs.Skip(jobs.Count - MaxJobsTried + 1)))   // the first one (the culprit's) is always asked
            {
                job = j;
                at = job.Attach(os.Value);
                if (at != AttachResult.AssignFailed) break;
                if (!requests.ContainsKey(job)) emptyRefused = true;
            }
            if (at == AttachResult.AssignFailed && !emptyRefused)
            {
                job = NewJob();
                if (job is not null) { jobs.Add(job); at = job.Attach(os.Value); }
            }
            if (job is null) { parties.Add((t, Party(t, rec, false, "the job could not be made", path), null)); continue; }
            if (at != AttachResult.Attached) { parties.Add((t, Party(t, rec, false, "not put in the job: " + at, path), null)); continue; }
            lock (_gate) { _members.RemoveAll(m => m.Id == os.Value); _members.Add((os.Value, job)); }   // a process rung again after an unfreeze belongs to its newest job
            parties.Add((t, Party(t, rec, false, null, path) with { PutInJob = os.Value }, job));   // listed before the freeze call: an error in the call must not take it out of the list (it is in the job already)
            requests[job] = Request(job, requests.TryGetValue(job, out var before) ? before : null);   // freeze at once after each one: the culprit first (every millisecond counts), then the origin. Nothing is waited for here.
        }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Whoever was already put in a job stays in the list (the person must be able to end or release them); the one the error stopped at and the ones not reached are listed as not frozen.
            error = e.GetType().Name + ": " + e.Message;
            try { WalkWaiting(); } catch (Exception e2) when (e2 is not OutOfMemoryException) { }   // B93: those below the ones dealt with are listed as not frozen too
            if (!lateDone) { try { AddLate(); } catch (Exception e2) when (e2 is not OutOfMemoryException) { } }   // the registered agents not yet put in are listed as not frozen too
            for (int i = next; i < targets.Count; i++)
                if (!parties.Any(x => ReferenceEquals(x.T, targets[i])))
                    parties.Add((targets[i], Party(targets[i], targets[i].Record, false, "not frozen: an error stopped the answer before it was dealt with", null), null));
            foreach (var j in parties.Select(x => x.Job).Where(j => j is not null))
                if (!requests.ContainsKey(j!)) requests[j!] = new FreezeRequest(false, -1, "the freeze call was interrupted by an error");
        }

        // The freeze calls are made: let the lock go now (the other side stands waiting on it; frozen, it cannot go on), and only then look at whether the freeze took hold.
        // Not when no call was accepted (nobody frozen, every target forbidden or ended, the call refused): the lock then stays to its upper bound.
        if (hold is not null && requests.Values.Any(q => q.Called))
        {
            try { hold.Release(); }
            catch (Exception e) when (e is not OutOfMemoryException) { error ??= "letting the decoy lock go failed: " + e.GetType().Name + ": " + e.Message; }
        }

        // B72: everyone is frozen and the lock is let go: now leave in each member the handle that lets a restarted service open its job again (one member that takes it is enough for the job; without any, its members can only be ended after a restart).
        foreach (var (_, p, pj) in parties)
            if (pj is not null && p.PutInJob is { } put) pj.LeaveHandleIn(put);

        // Only now look (and wait) to see that it worked: once per job, and each party gets the answer for ITS OWN process,
        // not the answer of whichever freeze call happened to be last.
        var outcomes = new Dictionary<FreezeJob, FreezeOutcome>();
        foreach (var kv in requests)
        {
            // B71: the jobs of one answer share the one limit (a job each would make the answer wait a limit each). A later job still gets its look, and by then its freeze has had the time the others used.
            try { outcomes[kv.Key] = kv.Key.Confirm(kv.Value, FreezeJob.ConfirmLimitMs - outcomes.Values.Sum(x => x.ConfirmElapsedMs)); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error ??= e.GetType().Name + ": " + e.Message;
                outcomes[kv.Key] = new FreezeOutcome(false, false, null, -1, "the confirmation failed: " + e.Message);   // nothing is claimed frozen
            }
        }
        var final = new List<StoppedParty>();
        foreach (var (t, p, pj) in parties)
        {
            if (pj is null) { final.Add(p); continue; }
            var o = outcomes[pj];
            // Frozen is the party's OWN answer: its threads were seen stopped. The job as a whole being Confirmed says nothing about a member that ended (or left the job) before the freeze took hold.
            bool frozen = o.StoppedPids?.Contains(t.Id.Pid) ?? false;
            ProcessSeen? seen = o.LastSeen is null ? null : o.LastSeen.TryGetValue(t.Id.Pid, out var s) ? s : ProcessSeen.Ended;   // not in the list of the job at the last look = it is no longer in it
            string? note = frozen ? (o.Called ? null : o.Note)
                : seen == ProcessSeen.Ended ? EndedBeforeFreezeNote
                : seen == ProcessSeen.Unreadable ? "its threads could not be read, so the freeze is not confirmed"
                : (o.Called ? "frozen call accepted but a thread was still running" : "the freeze call failed");
            final.Add(p with { Frozen = frozen, Note = note });
        }
        int notReached = skipped.Count + unreadable.Count + relaysNotWalked.Count;
        if (notReached > 0 && r.Kind == AttributionKind.Unique) ack |= AckReason.LeftUnstopped;   // B66: the walk is made only for a decided owner
        return new StopOutcome(r.Kind, r.Reason, final, error, notReached, ack | (r.Kind == AttributionKind.Unknown ? AckReason.MainUnknown : AckReason.None))
        { NotReached = notReached == 0 ? null : skipped.Concat(unreadable).Concat(relaysNotWalked).ToHashSet() };
    }

    /// <summary>
    /// Makes the freeze call again after one more process joined the job (the OS may refuse a second call on a job that is already frozen; a process that joins a frozen job is stopped with it).
    /// Called = any call of this job was accepted; the refusal of the latest call is kept as the note. Whether it worked is Confirm's job, not this one's.
    /// </summary>
    private static FreezeRequest Request(FreezeJob job, FreezeRequest? before)
    {
        var o = job.RequestFreeze();
        return new FreezeRequest(o.Called || (before?.Called ?? false), o.ProcessesInJob, o.Called ? null : o.Note);
    }

    // ---- B72: after the service died, the parties of its list are taken over by the next run ----

    internal const string OrphanUnfreezeNote = "it cannot be unfrozen since the service started again (it can be ended)";

    /// <summary>
    /// Takes over a process an earlier run of the service had frozen. Only asks: nothing is frozen, unfrozen or ended here.
    /// True = every job it may be held by was opened again and it is in one: it can be unfrozen and ended as before. False = it is remembered as one that can only be ended (a job that cannot be opened may still hold it).
    /// The caller has checked that the PID and the start time are those of a running process.
    /// </summary>
    public bool Restore(ProcessIdentity member, IReadOnlyList<string> jobNames)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            FreezeJob? mine = null;
            var lost = new List<string>();
            foreach (string name in jobNames)
            {
                var job = _jobs.FirstOrDefault(j => j.Name == name);
                bool opened = false;
                if (job is null) { job = FreezeJob.Open(name); opened = job is not null; }
                if (job is null) { lost.Add(name); continue; }
                bool? inIt = job.Contains(member);
                if (opened) { if (inIt == true) { JobSetup?.Invoke(job); _jobs.Add(job); } else job.Dispose(); }
                if (inIt is null) lost.Add(name);   // it may be held by it
                if (inIt == true) mine ??= job;   // the first one is the one it was a member of; the others are seen by ListedByFrozenJob
            }
            if (mine is not null) { _members.RemoveAll(m => m.Id == member); _members.Add((member, mine)); }
            if (mine is not null && lost.Count == 0) return true;
            if (mine is null) lost = jobNames.ToList();
            if (lost.Count == 0) lost.Add(FreezeJob.NewName());   // held by a job nobody knows the name of: a name that opens nothing says so in the file too, also after it joined a newer job
            _orphans[member] = lost;
            return false;
        }
    }

    /// <summary>No job of ours that may be frozen lists this process any more (it was let go before the earlier run ended). Asked of a member Restore said true for.</summary>
    public bool RunsAgain(ProcessIdentity member) => !ReadJobs().ListedByFrozenJob(member.Pid, except: null);

    /// <summary>Ends one process that has no job of ours (only one taken over without its job). Done = the OS says it has ended.</summary>
    private static (bool Done, string? Note) EndAlone(ProcessIdentity id, int waitMs)
    {
        IntPtr h = FreezeNative.OpenProcess(0x0001 /* terminate */ | 0x1000 /* query limited */ | 0x00100000 /* synchronize */, false, id.Pid);
        if (h == IntPtr.Zero) return (false, "it cannot be opened to end it");
        try
        {
            var (check, os) = ProcessProbe.ReadFromHandle(h, id.Pid);
            if (check != IdentityCheck.Same || os.StartFileTime != id.StartFileTime) return (false, "the end could not be confirmed");
            if (!FreezeNative.TerminateProcess(h, 1)) return (false, "the end request failed");
            return FreezeNative.WaitForSingleObject(h, (uint)Math.Max(0, waitMs)) == 0 ? (true, null) : (false, "still running after the end request");
        }
        finally { FreezeNative.CloseHandle(h); }
    }

    // ---- B63-2: the two things a clean-up judges a listed party by ----

    private static bool SameStart(long a, long b) => Math.Abs(a - b) <= StartToleranceTicks;

    private static ProcessIdentity IdOf(StoppedParty p) => new(p.Pid, p.StartedAt.ToFileTime());

    /// <summary>
    /// B63-2 "gone": the OS has no process under the PID, or the one it has started more than <see cref="StartToleranceTicks"/> away from the row's start time AND the row's identity is confirmed
    /// (an unconfirmed start time is made up: a difference from it says nothing). Within the tolerance it is the same process, as when it is frozen. A PID that cannot be read is not gone.
    /// </summary>
    public static bool IsGone(StoppedParty party) => IsGone(party, ProcessProbe.Read);

    internal static bool IsGone(StoppedParty party, Func<int, (IdentityCheck, ProcessIdentity)> read)
    {
        var (check, os) = read(party.Pid);
        if (check == IdentityCheck.Gone) return true;
        if (check == IdentityCheck.Unknown) return false;
        return !party.IdentityUnconfirmed && !SameStart(os.StartFileTime, party.StartedAt.ToFileTime());
    }

    /// <summary>
    /// The member of a job that a row means. A row this responder put in a job says so itself (PutInJob: the OS identity that went in), and that is who it means, confirmed or not.
    /// Else, for a confirmed row only, the same PID with the nearest start time within the tolerance. From an unconfirmed start time nobody is searched: a match of it (even an exact one) may be another process that had the PID.
    /// </summary>
    private static (ProcessIdentity Id, FreezeJob Job) FindMember(IReadOnlyList<(ProcessIdentity Id, FreezeJob Job)> members, StoppedParty row)
    {
        if (row.PutInJob is { } put) return members.FirstOrDefault(m => m.Id == put);   // no longer a member (its end was confirmed): nobody, not somebody near
        if (row.IdentityUnconfirmed) return default;
        var id = IdOf(row);
        return members.Where(m => m.Id.Pid == id.Pid && SameStart(m.Id.StartFileTime, id.StartFileTime))
            .OrderBy(m => Math.Abs(m.Id.StartFileTime - id.StartFileTime)).FirstOrDefault();
    }

    /// <summary>Tests only: what is read from a job: the PIDs in it (null = the list cannot be read) and whether it is frozen (null = cannot be read).</summary>
    internal Func<FreezeJob, (IReadOnlyList<int>? Ids, bool? Frozen)> ReadJob { get; set; } = j =>
    {
        bool? frozen = j.IsFrozenPerOs();
        return (frozen == false ? null : j.ProcessIds(), frozen);   // the list of a job that is not frozen is not needed
    };

    /// <summary>The members and the jobs as they are now, each job read once (ask every row of one reading).</summary>
    public JobsView ReadJobs()
    {
        List<(ProcessIdentity Id, FreezeJob Job)> members;
        List<FreezeJob> jobs;
        Dictionary<ProcessIdentity, IReadOnlyList<string>> orphans;
        lock (_gate) { members = _members.ToList(); jobs = _jobs.ToList(); orphans = new(_orphans); }   // the OS is not read under the lock: a freeze takes it
        return new JobsView(members, jobs.Select(j => { var (ids, frozen) = ReadJob(j); return (j, ids, frozen); }).ToList(), orphans);
    }

    /// <summary>
    /// U3: rows whose freeze the answer did not confirm are looked at once more (one look, no waiting; nothing is frozen, let go or ended). Returned: those whose process is a member of a job of ours
    /// that the OS calls frozen, is still that process (PID and start time) in that job, and has every live thread stopped (FreezeJob.IsStopped). Nothing is claimed about the others.
    /// </summary>
    public IReadOnlyList<StoppedParty> LookAgain(IReadOnlyList<StoppedParty> rows)
    {
        List<(ProcessIdentity Id, FreezeJob Job)> members;
        lock (_gate) members = _members.ToList();   // the OS is not read under the lock: a freeze takes it
        var found = new List<StoppedParty>();
        foreach (var held in rows.Select(r => (Row: r, Member: FindMember(members, r))).Where(x => x.Member.Job is not null).GroupBy(x => x.Member.Job))
        {
            var stopped = held.Key.LookAt(held.Select(x => x.Member.Id.Pid).ToHashSet());
            if (stopped is not null) found.AddRange(held.Where(x => stopped.Contains(x.Member.Id.Pid) && held.Key.Contains(x.Member.Id) == true).Select(x => x.Row));
        }
        return found;
    }

    public sealed class JobsView
    {
        private readonly IReadOnlyList<(ProcessIdentity Id, FreezeJob Job)> _members;
        private readonly IReadOnlyList<(FreezeJob Job, IReadOnlyList<int>? Ids, bool? Frozen)> _jobs;

        private readonly IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<string>> _orphans;

        internal JobsView(IReadOnlyList<(ProcessIdentity Id, FreezeJob Job)> members, IReadOnlyList<(FreezeJob Job, IReadOnlyList<int>? Ids, bool? Frozen)> jobs, IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<string>> orphans) { _members = members; _jobs = jobs; _orphans = orphans; }

        /// <summary>B63-2 "held": the party was put in a job by this responder, or a job of ours that is frozen (or cannot be read) lists its PID (or cannot be listed). Who an operation may reach is narrower (see FindMember).</summary>
        public bool Held(StoppedParty party)
        {
            if (FindMember(_members, party).Job is not null) return true;
            if (party.PutInJob is { } put && _orphans.ContainsKey(put)) return true;   // B72: it can still be ended
            return ListedByFrozenJob(party.Pid, except: null);   // whoever has the PID now is frozen by us, whether or not the row's start time was confirmed
        }

        /// <summary>B72: the names of every job that may hold this member (the one it is a member of first, then any other that is not known to run and may list it, then the ones that could not be opened).</summary>
        public IReadOnlyList<string> JobNamesOf(ProcessIdentity member)
        {
            var own = _members.FirstOrDefault(m => m.Id == member).Job;
            var names = new List<string?> { own?.Name };
            names.AddRange(_jobs.Where(j => j.Frozen != false && (j.Ids is null || j.Ids.Contains(member.Pid))).Select(j => j.Job.Name));
            if (_orphans.TryGetValue(member, out var lost)) names.AddRange(lost);
            return names.OfType<string>().Distinct().ToList();
        }

        /// <summary>A job (other than the excepted one) that is not known to run lists the PID, or cannot say which it lists.</summary>
        internal bool ListedByFrozenJob(int pid, FreezeJob? except) =>
            _jobs.Any(j => !ReferenceEquals(j.Job, except) && j.Frozen != false && (j.Ids is null || j.Ids.Contains(pid)));
    }

    /// <summary>The result of ending or unfreezing one party. Done only when the OS confirmed it for the party's whole job.</summary>
    public sealed record PartyResult(ProcessIdentity Id, bool Done, string? Note);

    /// <summary>
    /// Ends the jobs the given parties are in (a job acts as one: its members and what they started inside it all end). Done = the OS says nothing is left in the job.
    /// A party this responder never put in a job is not found here (Done=false, "not in a job"): it was never touched.
    /// </summary>
    public IReadOnlyList<PartyResult> Terminate(IReadOnlyCollection<StoppedParty> rows, int waitMs = 8000)
    {
        var results = PerJob(rows, job => job.Terminate(waitMs) switch
        {
            TerminateOutcome.Confirmed => (true, null),
            TerminateOutcome.StillRunning => (false, "still running after the end request"),
            _ => (false, "the end could not be confirmed"),
        }, forget: true);
        // B72: the results come in the order of the rows. Who a row means is the identity that was put in the job (its own start time may differ from the OS's a little).
        return results.Zip(rows, (r, row) =>
        {
            var who = row.PutInJob ?? r.Id;
            bool orphan; lock (_gate) orphan = _orphans.ContainsKey(who);
            if (!orphan) return r;
            if (!r.Done) { var (done, note) = EndAlone(who, waitMs); r = r with { Done = done, Note = note }; }
            if (r.Done) lock (_gate) _orphans.Remove(who);
            return r;
        }).ToList();
    }

    /// <summary>By identity: the same as a confirmed row of it.</summary>
    public IReadOnlyList<PartyResult> Terminate(IReadOnlyCollection<ProcessIdentity> ids, int waitMs = 8000) => Terminate(ids.Select(ConfirmedRow).ToList(), waitMs);

    private static StoppedParty ConfirmedRow(ProcessIdentity id) => new("", id.Pid, DateTimeOffset.FromFileTime(id.StartFileTime), "", false);

    /// <summary>Lets the jobs the given parties are in run again. Done = the OS reports the job is no longer frozen. The job is kept (and its members are not ended) so a later ring of the same process can freeze it again.</summary>
    /// <remarks>B63-2: a process can be in two of our jobs; it is Done only when no other job that lists it is frozen or unreadable.</remarks>
    public IReadOnlyList<PartyResult> Unfreeze(IReadOnlyCollection<StoppedParty> rows)
    {
        var used = new Dictionary<ProcessIdentity, FreezeJob>();   // the job each result is about (looked up once: a ring meanwhile may move a member to a new, frozen job, which must count as "another")
        var results = PerJob(rows, job => job.Unfreeze() switch
        {
            UnfreezeOutcome.Unfrozen => (true, null),
            UnfreezeOutcome.Unconfirmed => ShownRunning(job) ? (true, null) : (false, "the unfreeze could not be confirmed"),   // B63-2: the flag could not be read right after the call: asked once more
            // B63-2: the OS refuses to unfreeze a job that already runs (it was let go before, and a row of it was not settled then). A job the OS shows as running is confirmed, the same as one let go now.
            _ => ShownRunning(job) ? (true, null) : (false, "the unfreeze failed"),
        }, forget: false, used);
        // B72: a job it may still be in could not be opened: whatever a newer job answered, it is not known to run again.
        lock (_gate) results = results.Zip(rows, (r, row) => _orphans.ContainsKey(row.PutInJob ?? r.Id) ? r with { Done = false, Note = OrphanUnfreezeNote } : r).ToList();
        if (!results.Any(r => r.Done)) return results;
        var view = ReadJobs();   // after all the operations: a job of another row may just have been let go
        return results.Select(r => r.Done && view.ListedByFrozenJob(r.Id.Pid, used[r.Id])
            ? r with { Done = false, Note = "another job that holds it is still frozen or cannot be read" } : r).ToList();
    }

    // Only of a job that is still ours: a closed job has no handle, and a query with no handle reads the job of the calling process. Dispose takes the lock before it closes, so it cannot close meanwhile.
    private bool ShownRunning(FreezeJob job) { lock (_gate) return _jobs.Contains(job) && job.IsFrozenPerOs() == false; }

    /// <summary>By identity: the same as a confirmed row of it.</summary>
    public IReadOnlyList<PartyResult> Unfreeze(IReadOnlyCollection<ProcessIdentity> ids) => Unfreeze(ids.Select(ConfirmedRow).ToList());

    private IReadOnlyList<PartyResult> PerJob(IReadOnlyCollection<StoppedParty> rows, Func<FreezeJob, (bool Done, string? Note)> act, bool forget, Dictionary<ProcessIdentity, FreezeJob>? used = null)
    {
        List<(ProcessIdentity Id, FreezeJob Job)> mine;
        lock (_gate) mine = _members.ToList();
        var byJob = new Dictionary<FreezeJob, (bool Done, string? Note)>();
        var results = new List<PartyResult>();
        foreach (var row in rows)
        {
            var id = IdOf(row);
            var m = FindMember(mine, row);
            if (m.Job is null) { results.Add(new PartyResult(id, false, "not in a job")); continue; }
            if (used is not null) used[id] = m.Job;
            if (!byJob.TryGetValue(m.Job, out var r)) byJob[m.Job] = r = act(m.Job);   // once per job, however many parties it holds
            results.Add(new PartyResult(id, r.Done, r.Note));
        }
        if (forget)
            lock (_gate) _members.RemoveAll(m => byJob.TryGetValue(m.Job, out var r) && r.Done);
        return results;
    }

    private FreezeJob? NewJob()
    {
        try
        {
            var j = FreezeJob.Create(_killOnClose, FreezeJob.NewName());
            JobSetup?.Invoke(j);
            lock (_gate)
            {
                if (_disposed) { j.Dispose(); return null; }
                _jobs.Add(j);
            }
            return j;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    public void Dispose()
    {
        List<FreezeJob> all;
        lock (_gate) { if (_disposed) return; _disposed = true; all = _jobs.ToList(); _jobs.Clear(); }
        foreach (var j in all) j.Dispose();
    }
}

/// <summary>Image path of a live process by PID (null when it cannot be read).</summary>
internal static class ImagePath
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder buf, ref uint size);

    public static string? Of(int pid)
    {
        IntPtr h = FreezeNative.OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint n = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString(0, (int)n) : null;
        }
        finally { FreezeNative.CloseHandle(h); }
    }
}
