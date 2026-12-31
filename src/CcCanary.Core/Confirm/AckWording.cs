using CcCanary.Core.Ipc;
using CcCanary.Core.Language;

namespace CcCanary.Core.Confirm;

/// <summary>
/// B47: the words for why a detection needs the person's acknowledgement, said from the reasons as the service's list carries them (AckLedger.Words).
/// One place for the service's answers (AdminCommands.AckBecause) and the confirmation exe's list, so they never say it differently.
/// The three reasons are looked for on their own (the words of one are not inside the words of another).
/// </summary>
public static class AckWording
{
    public static string OwnerUnknown => Words.T("囮に触ったプロセスが分かっていない");
    public static string OriginUnknown => Words.T("囮に触ったプロセスは分かっているが、その元が分かっていない");
    public static string UnseenNotices => Words.T("見えていない通知がある");
    // Marks: the words of AckLedger.Words as the list carries them. They are only looked for, never shown, and stay Japanese in every language.
    private const string OwnerUnknownMark = "主が分からない";
    private const string OriginUnknownMark = "主が終わっていて元も分からない";
    private const string UnseenNoticesMark = "見えていない通知";
    private const string LeftUnstoppedMark = "止めきれなかった相手が居る";
    public static string LeftUnstoppedAdvice => Words.T("。フリーズできなかったプロセスは、動き続けているかもしれません。ファイルが消え続けるときは、使っている AI やターミナルを閉じるか、パソコンを再起動してください");

    private static bool Has(DetectionAckInfo d, string mark) => d.Reasons.Contains(mark, StringComparison.Ordinal);

    /// <summary>The reasons that any of these detections has, in a fixed order.</summary>
    public static List<string> Parts(IEnumerable<DetectionAckInfo> ack)
    {
        var list = ack as IReadOnlyCollection<DetectionAckInfo> ?? ack.ToList();
        var parts = new List<string>();
        if (list.Any(a => Has(a, OwnerUnknownMark))) parts.Add(OwnerUnknown);
        if (list.Any(a => Has(a, OriginUnknownMark))) parts.Add(OriginUnknown);
        if (list.Any(a => Has(a, UnseenNoticesMark))) parts.Add(UnseenNotices);
        return parts;
    }

    // B66: kept apart from Parts: it is a fact that holds beside the others, not one more "or". "At least": how many are below a branch is not known.
    private static string? LeftRunning(IReadOnlyList<DetectionAckInfo> ack)
    {
        var left = ack.Where(a => Has(a, LeftUnstoppedMark)).ToList();
        return left.Count == 0 ? null : Words.T("フリーズできなかったプロセスが少なくとも {0} 件居る", Math.Max(1, left.Max(a => a.NotStopped)));
    }

    private static string? Joined(IReadOnlyList<DetectionAckInfo> ack)
    {
        var parts = Parts(ack);
        string? others = parts.Count == 0 ? null : parts.Aggregate((x, y) => Words.T("{0}か、{1}", x, y));
        string? left = LeftRunning(ack);
        return others is null ? left : left is null ? others : Words.T("{0}うえ、{1}", others, left);
    }

    /// <summary>The reasons of the list as one phrase that a sentence can embed: ending in "ため", or in English starting with "because" (an empty or unreadable one says the owner is not known).</summary>
    public static string Because(IReadOnlyList<DetectionAckInfo> ack)
    {
        return Words.T("{0}ため", Joined(ack) ?? OwnerUnknown);
    }

    /// <summary>The reasons of one detection (no "ため").</summary>
    public static string Reasons(DetectionAckInfo d)
    {
        return Joined([d]) ?? OwnerUnknown;
    }

    /// <summary>One line of the list the person is shown: the number, the reasons, and how many opponents the detection holds (0 is said too). B47: the service counts every opponent it tried to freeze (the frozen one is not checked), so the words say that and not "frozen".</summary>
    /// <param name="advice">False for the list: what to do is said once, with the line right before the question.</param>
    public static string Line(DetectionAckInfo d, bool advice = true) => Words.T("検知 {0}：{1}（フリーズの対象にしたプロセス {2} 件。フリーズを確かめられなかったプロセスも含む）", d.Id, Reasons(d), d.PartyCount) + (advice && Has(d, LeftUnstoppedMark) ? LeftUnstoppedAdvice : "");
}