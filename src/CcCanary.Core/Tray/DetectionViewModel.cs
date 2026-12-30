using System.Globalization;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

public enum UnstoppableReason { OutOfScope, Privilege, Share, Wsl, Defender, Remote, Unknown }

public sealed record UnstoppableSubject(string Name, UnstoppableReason Reason, string? Note = null);

// What a detection looks like. Built from the service's answer by DetectionFactsReader; null means nothing to show yet ("相手を調べています").
// Found = n (opponents found to freeze), Frozen = m (frozen and confirmed). Count describes the interval's records.
public sealed record DetectionFacts(
    int Found,
    int Frozen,
    DateTimeOffset ConfirmedAt,
    CountRecord Count,
    DateTimeOffset CountedUntil,
    int? MaxPerSecond,
    string? Classification,
    IReadOnlyList<UnstoppableSubject> Unstoppable,
    IReadOnlyList<StoppedParty>? Stopped = null,
    string? Attribution = null,
    StoppedTotals? Totals = null,
    bool OpenedOnly = false,
    bool Over = false);   // 1.5.1: DetectionFactsReader.IsOver

public enum DetectionScene { Investigating, AllFrozen, NotAllStopped, Over }

public sealed record SubjectLine(string Name, string Text, IReadOnlyList<string> Actions);

// What the detection window shows (D3 scenes 06 and 07). Only confirmed facts and times are worded (I1, I2):
// never "守った" or "手前で止めた". The wording tables are in the design doc "画面が伝えること（事実だけ）".
public sealed record DetectionViewModel(
    DetectionScene Scene,
    string StopLine,
    string? ChangeLine,
    string? CountLine,
    string? MaxLine,
    string? ClassificationLine,
    string? RecommendLine,
    IReadOnlyList<SubjectLine> Subjects,
    IReadOnlyList<string> Buttons,
    string Footnote,
    string? AttributionLine = null,
    IReadOnlyList<string>? Opponents = null,
    bool CulpritUnknown = false,
    int FrozenCount = 0,
    string? OmittedLine = null,
    string? StaleLine = null)   // the content is an earlier answer's (no answer now): said at the top (1.3.4, U2; put by DetectionMemory)
{
    /// <summary>What is said when the answer could not hold every opponent (null: nothing was left out).</summary>
    public static string? OmittedWords(StoppedTotals? t) => t is not { Omitted: > 0 } ? null
        : "相手は全部で " + N(t.All) + " 件（まだ済んでいない相手は " + N(t.Open) + " 件）です。画面に入りきらないため、" + N(t.Omitted) + " 件を一覧から省いています。まだ済んでいない相手は、省いた物も「終了する」「フリーズを解除する」の対象です（サービスが再起動する前にフリーズの対象にした相手は、終了だけできます）";

    public const string ClassifyingLine = "分類を判定しています";
    /// <summary>The two answers: each opens the confirmation exe already at that operation (the password is asked there).</summary>
    public const string TerminateButton = "終了する（フリーズの対象を全部）";
    public const string UnfreezeButton = "誤報なのでフリーズを解除する";
    /// <summary>The button that starts the confirmation exe with nothing chosen (the other choices are made there).</summary>
    public const string ConfirmButton = "ほかの選び方";

    /// <summary>What the confirmation exe is told for a button of this window (null: nothing chosen).</summary>
    public static string? ArgumentsFor(string button) => button switch
    {
        TerminateButton => ConfirmArgs.Terminate,
        UnfreezeButton => ConfirmArgs.Unfreeze,
        _ => null,
    };
    public const string InvestigatingLine = "相手を調べています";
    /// <summary>1.5.1: said instead of the buttons when nothing is left to do.</summary>
    public const string DoneLine = "片付きました。このウィンドウは閉じて構いません";
    public const string FootnoteText = "別の仕組み（タスク・WMI・サービス）から起動された処理は見つけられないことがあります";
    /// <summary>B74: the way to delete a guarded place on purpose. There is no "allow this one": the place is taken off the list first.</summary>
    public const string DeleteOnPurpose = "この場所ごと消したい時は「終了する」→ ホームの「外す」→ 消し直す";
    private const string Head = "カナリアの削除を検知しました。";
    public const string OpenedHead = "カナリアが、書き込みもできる形で開かれました。";
    /// <summary>The first sentence when the culprit is not known; also the headline of scene 08.</summary>
    public const string UnknownCulprit = "削除の主は特定できておりません";
    /// <summary>The same when the decoy was only opened: nothing was deleted, so no deleter is named.</summary>
    public const string UnknownOpener = "カナリアを開いた相手は特定できておりません";
    public const string OpenedRecommend = "自分で開いただけなら「誤報なのでフリーズを解除する」を選んでください。「終了する」は、フリーズの対象を全部終わらせます";

    public static DetectionViewModel From(DetectionFacts? f, TimeZoneInfo tz)
    {
        if (f == null)
            return new DetectionViewModel(DetectionScene.Investigating, InvestigatingLine, null, null, null, null, null, [], [], FootnoteText);

        if (f.Found < 0) throw new ArgumentOutOfRangeException(nameof(f), "Found must not be negative.");
        if (f.Frozen < 0 || f.Frozen > f.Found) throw new ArgumentOutOfRangeException(nameof(f), "Frozen must be between 0 and Found.");
        if (f.MaxPerSecond is < 0) throw new ArgumentOutOfRangeException(nameof(f), "MaxPerSecond must not be negative.");

        if (f.Over)   // 1.5.1: no button is offered for what is already done
            return new DetectionViewModel(DetectionScene.Over, DoneLine, null, null, null, null, null, [], [], FootnoteText, AttributionWording(f.Attribution, f.Stopped, f.OpenedOnly), BuildOpponents(f.Stopped, tz));

        var n = f.Found;
        var m = f.Frozen;
        var at = Hm(f.ConfirmedAt, tz);
        var head = f.OpenedOnly ? OpenedHead : Head;
        var stop = n == 0 ? head + "フリーズできた相手はおりません"
            : m == 0 ? head + n + " 件の相手のどれもフリーズを確認できておりません"
            : m < n ? head + n + " 件中 " + m + " 件のプロセスをフリーズしております（" + at + " に確認）。" + (n - m) + " 件はフリーズを確認できておりません"
            : head + "対象プロセスはフリーズしております（" + n + " 件の全部。" + at + " に確認）";

        var allFrozen = n > 0 && m == n;
        var count = CountWording.Choose(f.Count);
        var until = Hm(f.CountedUntil, tz);
        var change = count.Kind switch
        {
            CountWordingKind.SuccessAndFailure =>
                until + " までに、囮のほかに " + N(f.Count.Attempts - f.Count.Failures) + " 件の削除・移動・書き換えを記録しました（試み "
                + N(f.Count.Attempts) + " 件のうち失敗した " + N(f.Count.Failures) + " 件は含めません）",
            CountWordingKind.AttemptsOnly =>
                until + " までに、囮のほかに " + N(f.Count.Attempts) + " 件の削除などの試みを記録しました。成否は分かりません",
            _ => "囮のほかの削除などの件数は分かりません",
        };

        var subjects = f.Unstoppable.Select(Subject).ToList();
        // B48 (2026-12-16): every scene with facts, scene 07 too. Without a way from here an opponent that was frozen, a detection that needs the acknowledgement (B47)
        // or a detection with nobody to stop has no way to the end / unfreeze / acknowledgement, and the place stays in P6.
        IReadOnlyList<string> buttons = [TerminateButton, UnfreezeButton, ConfirmButton];
        return new DetectionViewModel(
            allFrozen ? DetectionScene.AllFrozen : DetectionScene.NotAllStopped,
            stop,
            change,
            count.Text,
            f.MaxPerSecond is int max ? "最大で毎秒 " + N(max) + " 件" : null,
            string.IsNullOrWhiteSpace(f.Classification) ? ClassifyingLine : f.Classification!.Trim() + "とみられます",
            m > 0 ? (f.OpenedOnly ? OpenedRecommend : "プロセスの終了を推奨します") : null,
            subjects, buttons, m > 0 && m == n && !f.OpenedOnly ? DeleteOnPurpose + "\n" + FootnoteText : FootnoteText, AttributionWording(f.Attribution, f.Stopped, f.OpenedOnly), BuildOpponents(f.Stopped, tz), f.Attribution == "Unknown", m, OmittedWords(f.Totals));
    }

    // Design doc "主を特定できない": said as a fact, never as a promise. "Multiple" has no table row: provisional wording (stated only what is known).
    public static string? AttributionWording(string? a) => AttributionWording(a, null);

    /// <summary>B49 ④ (2026-12-16): when the answer also froze the live registered agents on top of whoever the match decided (a hole in the history, touches not looked at, the source not reading,
    /// an ended owner with no origin), the words say so: "候補の全部を対象にしております" alone said less than what was done. Facts only: it is read from the roles of the parties the service listed.</summary>
    public static string? AttributionWording(string? a, IReadOnlyList<StoppedParty>? stopped, bool openedOnly = false)
    {
        const string registered = "登録の AI エージェントも対象にしております";
        bool alsoRegistered = (stopped ?? []).Any(p => p.Role == "登録のエージェント");
        return a switch
        {
            "Unknown" => (openedOnly ? UnknownOpener : UnknownCulprit) + "。" + UnknownOpponents(stopped ?? []) + "ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください",
            "Multiple" => "削除の主は 1 つに絞れておりません。候補の全部を対象にしております" + (alsoRegistered ? "。" + registered : ""),
            _ => alsoRegistered ? "記録に見えていない所があるため、" + registered : null,
        };
    }

    // B61 (2026-12-23): who was dealt with is read from the list, never assumed: with nobody in it (no registered agent alive, or the deletion came from another PC) the old fixed words named agents that were not there.
    // Design doc "主を特定できない": the opponents are everybody this detection dealt with (the registered agents and the known candidates).
    private static string UnknownOpponents(IReadOnlyList<StoppedParty> stopped)
    {
        if (stopped.Count == 0) return "";
        bool registered = stopped.Any(p => p.Role == "登録のエージェント"), others = stopped.Any(p => p.Role != "登録のエージェント");
        var who = registered && others ? "分かっている候補と、登録の AI エージェント" : registered ? "登録の AI エージェント" : "分かっている候補";
        return "相手は" + who + "です。";
    }

    // One line per opponent the service handled: who, when it started, and whether the freeze was confirmed (facts only).
    public static IReadOnlyList<string> BuildOpponents(IReadOnlyList<StoppedParty>? stopped, TimeZoneInfo tz) =>
        (stopped ?? []).Select(p =>
            p.Name + "（PID " + p.Pid + "、開始 " + Hm(p.StartedAt, tz) + "、" + p.Role + "）　"
            + (p.Resolution is not null ? ResolutionWords(p.Resolution)
               : p.TerminateOnly ? "サービスが再起動したため、フリーズの解除はできません（終了はできます）"
               : p.Frozen ? "フリーズを確認しました" : NotConfirmed(p.Note))).ToList();

    /// <summary>1.4.1: how a settlement is said on the screen. The value itself (in the answer and the records, also an older service's) is not changed.</summary>
    public static string ResolutionWords(string value) => value switch
    {
        StoppedParty.ResolvedTerminated => "終了しました",
        StoppedParty.ResolvedUnfrozen => "フリーズを解除しました",
        StoppedParty.ResolvedGone => "もう居ませんでした",
        StoppedParty.ResolvedWithoutStopping => "フリーズしないまま進めました",
        _ => value,
    };

    private static string NotConfirmed(string? note)
    {
        var words = NoteWording.Read(note);
        if (words.Any(w => w.Advice == NoteAdvice.Explorer)) return NoteWording.ExplorerReason;
        return "フリーズを確認できておりません" + (words.Count == 0 ? "" : "（" + string.Join(" / ", words.Select(w => w.Reason)) + "）");
    }

    // D3 section 4: for each opponent that cannot be stopped, at least one way is always shown. Each way is a sentence the person follows, not a button.
    public static SubjectLine Subject(UnstoppableSubject s)
    {
        const string cut = "ネットワークを切るには、LAN の線を抜くか、Wi-Fi をオフにします";
        const string taskMgr = "Ctrl＋Shift＋Esc でタスクマネージャーを開き、「詳細」でこの相手を探します";
        // The reason is known: say it, with a way that fits it (never telling the person to end a part of Windows).
        if (s.Reason == UnstoppableReason.Unknown && NoteWording.Read(s.Note) is { Count: > 0 } words)
        {
            var why = words.FirstOrDefault(w => w.Advice == NoteAdvice.Explorer) ?? words[0];
            var said = why.Advice == NoteAdvice.AsWritten ? why.Reason + "　対象プロセスはフリーズできません" : why.Reason;
            return new(s.Name, said, why.Advice switch
            {
                NoteAdvice.Explorer => ["コピーや削除の進み具合のウィンドウが出ていれば、そこで「キャンセル」を押します"],
                NoteAdvice.Windows => [cut],
                NoteAdvice.HostWindow => ["そのウィンドウで動いている台本があれば、Ctrl＋C で止めます", cut],
                NoteAdvice.Ended => ["同じ処理がまた動いていないか、Ctrl＋Shift＋Esc のタスクマネージャーで確かめます"],
                _ => [cut, taskMgr],
            });
        }
        return s.Reason switch
        {
            UnstoppableReason.Share => new(s.Name, "共有（SMB）　対象プロセスはフリーズできません", ["共有を切るには、管理者のターミナルで fsmgmt.msc と打ち、「セッション」でその接続を閉じます"]),
            UnstoppableReason.Wsl => new(s.Name, "WSL　対象プロセスはフリーズできません", ["WSL を閉じるには、管理者でないターミナルで wsl --shutdown と打ちます"]),
            UnstoppableReason.Defender => new(s.Name, "Windows Defender　カナリアが削除されました", ["検出の記録は、Windows セキュリティの「保護の履歴」で見られます"]),
            UnstoppableReason.Privilege => new(s.Name, "権限が足りません", ["管理者として開いたタスクマネージャーで、この相手を終了します"]),
            UnstoppableReason.Remote => new(s.Name, "遠隔（ssh 等）　対象プロセスはフリーズできません", [cut]),
            UnstoppableReason.OutOfScope => new(s.Name, "対象外　対象プロセスはフリーズできません", [cut, taskMgr]),
            _ => new(s.Name, "理由は分かっておりません　対象プロセスはフリーズできません", [cut, taskMgr]),
        };
    }

    private static string N(int v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string Hm(DateTimeOffset t, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(t, tz).ToString("HH:mm");
}
