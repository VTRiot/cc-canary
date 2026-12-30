using CcCanary.Core.Ipc;

namespace CcCanary.Core.Confirm;

/// <summary>
/// B47: the words for why a detection needs the person's acknowledgement, said from the reasons as the service's list carries them (AckLedger.Words).
/// One place for the service's answers (AdminCommands.AckBecause) and the confirmation exe's list, so they never say it differently.
/// The three reasons are looked for on their own (the words of one are not inside the words of another).
/// </summary>
public static class AckWording
{
    public const string OwnerUnknown = "囮に触ったプロセスが分かっていない";
    public const string OriginUnknown = "囮に触ったプロセスは分かっているが、その元が分かっていない";
    public const string UnseenNotices = "見えていない通知がある";
    private const string LeftUnstoppedReason = "止めきれなかった相手が居る";   // as AckLedger.Words says it
    public const string LeftUnstoppedAdvice = "。フリーズできなかったプロセスは、動き続けているかもしれません。ファイルが消え続けるときは、使っている AI やターミナルを閉じるか、パソコンを再起動してください";

    /// <summary>The reasons that any of these detections has, in a fixed order.</summary>
    public static List<string> Parts(IEnumerable<DetectionAckInfo> ack)
    {
        var list = ack as IReadOnlyCollection<DetectionAckInfo> ?? ack.ToList();
        var parts = new List<string>();
        if (list.Any(a => a.Reasons.Contains("主が分からない"))) parts.Add(OwnerUnknown);
        if (list.Any(a => a.Reasons.Contains("主が終わっていて元も分からない"))) parts.Add(OriginUnknown);
        if (list.Any(a => a.Reasons.Contains("見えていない通知"))) parts.Add(UnseenNotices);
        return parts;
    }

    // B66: kept apart from Parts: it is a fact that holds beside the others, not one more "or". "At least": how many are below a branch is not known.
    private static string? LeftRunning(IReadOnlyList<DetectionAckInfo> ack)
    {
        var left = ack.Where(a => a.Reasons.Contains(LeftUnstoppedReason)).ToList();
        return left.Count == 0 ? null : "フリーズできなかったプロセスが少なくとも " + Math.Max(1, left.Max(a => a.NotStopped)) + " 件居る";
    }

    private static string? Joined(IReadOnlyList<DetectionAckInfo> ack)
    {
        var parts = Parts(ack);
        string? others = parts.Count == 0 ? null : string.Join("か、", parts);
        string? left = LeftRunning(ack);
        return others is null ? left : left is null ? others : others + "うえ、" + left;
    }

    /// <summary>The reasons of the list as one phrase ending in "ため" (an empty or unreadable one says the owner is not known).</summary>
    public static string Because(IReadOnlyList<DetectionAckInfo> ack)
    {
        return (Joined(ack) ?? OwnerUnknown) + "ため";
    }

    /// <summary>The reasons of one detection (no "ため").</summary>
    public static string Reasons(DetectionAckInfo d)
    {
        return Joined([d])?.Replace("相手", "プロセス") ?? OwnerUnknown;
    }

    /// <summary>One line of the list the person is shown: the number, the reasons, and how many opponents the detection holds (0 is said too). B47: the service counts every opponent it tried to freeze (the frozen one is not checked), so the words say that and not "frozen".</summary>
    /// <param name="advice">False for the list: what to do is said once, with the line right before the question.</param>
    public static string Line(DetectionAckInfo d, bool advice = true) => "検知 " + d.Id + "：" + Reasons(d) + "（フリーズの対象にしたプロセス " + d.PartyCount + " 件。フリーズを確かめられなかったプロセスも含む）" + (advice && d.Reasons.Contains(LeftUnstoppedReason) ? LeftUnstoppedAdvice : "");
}