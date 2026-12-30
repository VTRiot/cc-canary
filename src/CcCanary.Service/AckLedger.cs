using System.Security.Cryptography;
using System.Text;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;

namespace CcCanary.Service;

/// <summary>What Acknowledge answered.</summary>
public enum AcknowledgeKind { Acked, NoSuchDetection, MarkDiffers, AlreadyAcked }

/// <summary>
/// N4 first slice (design D2 / I5): the detections that need the person's acknowledgement ("承知が要る検知"), and whether each has a valid one.
/// A detection has a class (the reasons that make it need an acknowledgement) and a list of opponents (the processes its answers listed; none is possible).
/// An acknowledgement is bound to the mark (版) of that class and list at the time it was written: the mark is a digest of the class and the sorted list, so it is the same exactly when
/// the class and the list are the same (design: "分類か相手の一覧が変わったら無効"; the same class and list again, in any order, keeps it). Memory only (a restart, the ledger file, a lost ledger and the
/// uninstall are outside this slice). Not thread-safe: the engine calls it under its _state lock.
/// One detection is open at a time: a later answer that needs an acknowledgement is put into the open one (the class gets the new reasons, the list gets the new opponents), so the mark moves when it adds anything.
/// A detection is closed (forgotten) only by Clear, after the clean-up has gone through with every acknowledgement valid.
/// </summary>
internal sealed class AckLedger
{
    private sealed class Detection
    {
        public int Id;
        public AckReason Reasons;
        public int NotStopped;   // B66: the most any one answer counted (answers count the same ones again, so they are not added up)
        public readonly HashSet<ProcessIdentity> Left = new();   // B66: everyone an answer left out: somebody new = the person has not been told
        public readonly HashSet<ProcessIdentity> Parties = new();
        public string? AckedMark;
    }

    private readonly List<Detection> _list = new();
    private int _seq;

    private static string MarkOf(Detection d)
    {
        var sb = new StringBuilder();
        sb.Append((int)d.Reasons);
        if (d.NotStopped > 0) sb.Append('+').Append(d.NotStopped);   // B66: "at least" grew = the person has not seen it
        foreach (var p in d.Parties.OrderBy(x => x.Pid).ThenBy(x => x.StartFileTime)) sb.Append('|').Append(p.Pid).Append(':').Append(p.StartFileTime);
        foreach (var p in d.Left.OrderBy(x => x.Pid).ThenBy(x => x.StartFileTime)) sb.Append('-').Append(p.Pid).Append(':').Append(p.StartFileTime);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static bool Valid(Detection d) => d.AckedMark is not null && d.AckedMark == MarkOf(d);

    /// <summary>An answer that needs an acknowledgement: put into the open detection, or a new one when none is open. Returns its number.</summary>
    public int Observe(AckReason reasons, IEnumerable<ProcessIdentity> parties, int notStopped = 0, IEnumerable<ProcessIdentity>? left = null)
    {
        var d = _list.Count > 0 ? _list[^1] : null;
        if (d is null) { d = new Detection { Id = ++_seq }; _list.Add(d); }
        d.Reasons |= reasons;
        if ((reasons & AckReason.LeftUnstopped) != 0) { d.NotStopped = Math.Max(d.NotStopped, notStopped); if (left is not null) d.Left.UnionWith(left); }
        foreach (var p in parties) d.Parties.Add(p);
        return d.Id;
    }

    /// <summary>The class and the list of a detection are said anew (the way a later restatement of a detection will do it): the class and the list are replaced, not added to. False when there is no such detection.</summary>
    public bool Restate(int id, AckReason reasons, IEnumerable<ProcessIdentity> parties)
    {
        var d = _list.FirstOrDefault(x => x.Id == id);
        if (d is null) return false;
        d.Reasons = reasons;
        if ((reasons & AckReason.LeftUnstopped) == 0) { d.NotStopped = 0; d.Left.Clear(); }
        d.Parties.Clear();
        foreach (var p in parties) d.Parties.Add(p);
        return true;
    }

    public AcknowledgeKind Acknowledge(int id, string? mark)
    {
        var d = _list.FirstOrDefault(x => x.Id == id);
        if (d is null) return AcknowledgeKind.NoSuchDetection;
        if (Valid(d)) return AcknowledgeKind.AlreadyAcked;
        if (mark is null || mark != MarkOf(d)) return AcknowledgeKind.MarkDiffers;
        d.AckedMark = mark;
        return AcknowledgeKind.Acked;
    }

    /// <summary>True while some detection has no valid acknowledgement (the clean-up must not go on).</summary>
    public bool AnyAwaiting => _list.Any(d => !Valid(d));

    // B66: an unfreeze ("false alarm") lets the listed ones run again, so what was left running is not asked for when it is the only reason.
    private static bool Asked(Detection d, bool unfreeze) => !Valid(d) && !(unfreeze && d.Reasons == AckReason.LeftUnstopped);

    /// <summary>True while some detection keeps the clean-up of this operation from going on.</summary>
    public bool AnyAwaitingFor(bool unfreeze) => _list.Any(d => Asked(d, unfreeze));

    public bool IsAcked(int id) => _list.FirstOrDefault(x => x.Id == id) is { } d && Valid(d);

    /// <summary>The detections with no valid acknowledgement, oldest first.</summary>
    public List<DetectionAckInfo> Awaiting(bool unfreeze = false) =>
        _list.Where(d => Asked(d, unfreeze)).Select(d => new DetectionAckInfo(d.Id, MarkOf(d), Words(d.Reasons), d.Parties.Count, d.NotStopped)).ToList();

    /// <summary>Forgets every detection when all of them have a valid acknowledgement (the clean-up went through). Returns true when it did.</summary>
    public bool ClearIfAllAcked(bool unfreeze = false)
    {
        if (_list.Count == 0 || AnyAwaitingFor(unfreeze)) return false;
        _list.Clear();
        return true;
    }

    public int Count => _list.Count;

    public static string Words(AckReason r)
    {
        var parts = new List<string>();
        if ((r & AckReason.MainUnknown) != 0) parts.Add("主が分からない");
        if ((r & AckReason.UnseenTouches) != 0) parts.Add("見えていない通知がある");
        if ((r & AckReason.MainEndedNoOrigin) != 0) parts.Add("主が終わっていて元も分からない");
        if ((r & AckReason.LeftUnstopped) != 0) parts.Add("止めきれなかった相手が居る");
        return string.Join("、", parts);
    }
}
