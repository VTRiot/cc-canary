using System.Globalization;
using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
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

/// <summary>Which answer a button of the detection window is. What it does is decided by this, never by its words.</summary>
public enum DetectionAnswer { Terminate, Unfreeze, Other }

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
    IReadOnlyList<DetectionAnswer> Answers,
    string Footnote,
    string? AttributionLine = null,
    IReadOnlyList<string>? Opponents = null,
    bool CulpritUnknown = false,
    int FrozenCount = 0,
    string? OmittedLine = null,
    string? StaleLine = null,   // the content is an earlier answer's (no answer now): said at the top (1.3.4, U2; put by DetectionMemory)
    bool UnknownOpened = false,   // the culprit is not known and the decoy was only opened
    bool CountUnknown = false,    // CountLine only says that the number is not known
    bool Classifying = false)     // ClassificationLine is only ClassifyingLine (no guess yet)
{
    /// <summary>The words of the buttons, in the current language.</summary>
    public IReadOnlyList<string> Buttons => Answers.Select(ButtonText).ToList();

    /// <summary>What is said when the answer could not hold every opponent (null: nothing was left out).</summary>
    public static string? OmittedWords(StoppedTotals? t) => t is not { Omitted: > 0 } ? null
        : Words.T("相手は全部で {0} 件（まだ済んでいない相手は {1} 件）です。画面に入りきらないため、{2} 件を一覧から省いています。まだ済んでいない相手は、省いた物も「終了する」「フリーズを解除する」の対象です（サービスが再起動する前にフリーズの対象にした相手は、終了だけできます）", N(t.All), N(t.Open), N(t.Omitted));

    public static string ClassifyingLine => Words.T("分類を判定しています");
    /// <summary>The two answers: each opens the confirmation exe already at that operation (the password is asked there).</summary>
    public static string TerminateButton => Words.T("終了する（フリーズの対象を全部）");
    public static string UnfreezeButton => Words.T("誤報なのでフリーズを解除する");
    /// <summary>The button that starts the confirmation exe with nothing chosen (the other choices are made there).</summary>
    public static string ConfirmButton => Words.T("ほかの選び方");

    public static string ButtonText(DetectionAnswer answer) => answer switch
    {
        DetectionAnswer.Terminate => TerminateButton,
        DetectionAnswer.Unfreeze => UnfreezeButton,
        _ => ConfirmButton,
    };

    /// <summary>What the confirmation exe is told for a button of this window (null: nothing chosen).</summary>
    public static string? ArgumentsFor(DetectionAnswer answer) => answer switch
    {
        DetectionAnswer.Terminate => ConfirmArgs.Terminate,
        DetectionAnswer.Unfreeze => ConfirmArgs.Unfreeze,
        _ => null,
    };
    public static string InvestigatingLine => Words.T("相手を調べています");
    /// <summary>1.5.1: said instead of the buttons when nothing is left to do.</summary>
    public static string DoneLine => Words.T("片付きました。このウィンドウは閉じて構いません");
    public static string FootnoteText => Words.T("別の仕組み（タスク・WMI・サービス）から起動された処理は見つけられないことがあります");
    /// <summary>B74: the way to delete a guarded place on purpose. There is no "allow this one": the place is taken off the list first.</summary>
    public static string DeleteOnPurpose => Words.T("この場所ごと消したい時は「終了する」→ ホームの「外す」→ 消し直す");
    private static string Head => Words.T("カナリアの削除を検知しました。");
    public static string OpenedHead => Words.T("カナリアが、書き込みもできる形で開かれました。");
    /// <summary>The first sentence when the culprit is not known; also the headline of scene 08.</summary>
    public static string UnknownCulprit => Words.T("削除の主は特定できておりません");
    /// <summary>The same when the decoy was only opened: nothing was deleted, so no deleter is named.</summary>
    public static string UnknownOpener => Words.T("カナリアを開いた相手は特定できておりません");
    public static string OpenedRecommend => Words.T("自分で開いただけなら「誤報なのでフリーズを解除する」を選んでください。「終了する」は、フリーズの対象を全部終わらせます");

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
        var stop = n == 0 ? Words.T("{0}フリーズできた相手はおりません", head)
            : m == 0 ? Words.T("{0}{1} 件の相手のどれもフリーズを確認できておりません", head, n)
            : m < n ? Words.T("{0}{1} 件中 {2} 件のプロセスをフリーズしております（{3} に確認）。{4} 件はフリーズを確認できておりません", head, n, m, at, n - m)
            : Words.T("{0}対象プロセスはフリーズしております（{1} 件の全部。{2} に確認）", head, n, at);

        var allFrozen = n > 0 && m == n;
        var count = CountWording.Choose(f.Count);
        var until = Hm(f.CountedUntil, tz);
        var change = count.Kind switch
        {
            CountWordingKind.SuccessAndFailure =>
                Words.T("{0} までに、囮のほかに {1} 件の削除・移動・書き換えを記録しました（試み {2} 件のうち失敗した {3} 件は含めません）",
                    until, N(f.Count.Attempts - f.Count.Failures), N(f.Count.Attempts), N(f.Count.Failures)),
            CountWordingKind.AttemptsOnly =>
                Words.T("{0} までに、囮のほかに {1} 件の削除などの試みを記録しました。成否は分かりません", until, N(f.Count.Attempts)),
            _ => Words.T("囮のほかの削除などの件数は分かりません"),
        };

        var subjects = f.Unstoppable.Select(Subject).ToList();
        // B48 (2026-12-16): every scene with facts, scene 07 too. Without a way from here an opponent that was frozen, a detection that needs the acknowledgement (B47)
        // or a detection with nobody to stop has no way to the end / unfreeze / acknowledgement, and the place stays in P6.
        IReadOnlyList<DetectionAnswer> answers = [DetectionAnswer.Terminate, DetectionAnswer.Unfreeze, DetectionAnswer.Other];
        return new DetectionViewModel(
            allFrozen ? DetectionScene.AllFrozen : DetectionScene.NotAllStopped,
            stop,
            change,
            count.Text,
            f.MaxPerSecond is int max ? Words.T("最大で毎秒 {0} 件", N(max)) : null,
            string.IsNullOrWhiteSpace(f.Classification) ? ClassifyingLine : Words.T("{0}とみられます", f.Classification!.Trim()),
            m > 0 ? (f.OpenedOnly ? OpenedRecommend : Words.T("プロセスの終了を推奨します")) : null,
            subjects, answers, m > 0 && m == n && !f.OpenedOnly ? DeleteOnPurpose + "\n" + FootnoteText : FootnoteText, AttributionWording(f.Attribution, f.Stopped, f.OpenedOnly), BuildOpponents(f.Stopped, tz), f.Attribution == "Unknown", m, OmittedWords(f.Totals), UnknownOpened: f.Attribution == "Unknown" && f.OpenedOnly,
            CountUnknown: count.Kind == CountWordingKind.Unknown, Classifying: string.IsNullOrWhiteSpace(f.Classification));
    }

    // Design doc "主を特定できない": said as a fact, never as a promise. "Multiple" has no table row: provisional wording (stated only what is known).
    public static string? AttributionWording(string? a) => AttributionWording(a, null);

    /// <summary>B49 ④ (2026-12-16): when the answer also froze the live registered agents on top of whoever the match decided (a hole in the history, touches not looked at, the source not reading,
    /// an ended owner with no origin), the words say so: "候補の全部を対象にしております" alone said less than what was done. Facts only: it is read from the roles of the parties the service listed.</summary>
    public static string? AttributionWording(string? a, IReadOnlyList<StoppedParty>? stopped, bool openedOnly = false)
    {
        bool alsoRegistered = (stopped ?? []).Any(p => p.Role == StopResponder.RegisteredAgentRole);
        return a switch
        {
            "Unknown" => Words.T("{0}。{1}ほかの処理はフリーズできていないかもしれません。動いている台本や端末を確認し、必要ならネットワークを切ってください",
                openedOnly ? UnknownOpener : UnknownCulprit, UnknownOpponents(stopped ?? [])),
            "Multiple" => alsoRegistered
                ? Words.T("削除の主は 1 つに絞れておりません。候補の全部を対象にしております。登録の AI エージェントも対象にしております")
                : Words.T("削除の主は 1 つに絞れておりません。候補の全部を対象にしております"),
            _ => alsoRegistered ? Words.T("記録に見えていない所があるため、登録の AI エージェントも対象にしております") : null,
        };
    }

    // B61 (2026-12-23): who was dealt with is read from the list, never assumed: with nobody in it (no registered agent alive, or the deletion came from another PC) the old fixed words named agents that were not there.
    // Design doc "主を特定できない": the opponents are everybody this detection dealt with (the registered agents and the known candidates).
    private static string UnknownOpponents(IReadOnlyList<StoppedParty> stopped)
    {
        if (stopped.Count == 0) return "";
        bool registered = stopped.Any(p => p.Role == StopResponder.RegisteredAgentRole), others = stopped.Any(p => p.Role != StopResponder.RegisteredAgentRole);
        return registered && others ? Words.T("相手は分かっている候補と、登録の AI エージェントです。")
            : registered ? Words.T("相手は登録の AI エージェントです。")
            : Words.T("相手は分かっている候補です。");
    }

    // One line per opponent the service handled: who, when it started, and whether the freeze was confirmed (facts only).
    public static IReadOnlyList<string> BuildOpponents(IReadOnlyList<StoppedParty>? stopped, TimeZoneInfo tz) =>
        (stopped ?? []).Select(p =>
            Words.T("{0}（PID {1}、開始 {2}、{3}）　{4}", PartyName(p.Name), p.Pid, Hm(p.StartedAt, tz), RoleName(p.Role),
                p.Resolution is not null ? ResolutionWords(p.Resolution)
                : p.TerminateOnly ? Words.T("サービスが再起動したため、フリーズの解除はできません（終了はできます）")
                : p.Frozen ? Words.T("フリーズを確認しました") : NotConfirmed(p.Note))).ToList();

    // Roles and the one name the product gives are marks: the values stay as they are sent and saved, only what is shown is translated.
    /// <summary>How a role (StoppedParty.Role) is shown. A value not known here is shown as it is.</summary>
    public static string RoleName(string role) => role switch
    {
        "主" => Words.T("主"),
        "候補" => Words.T("候補"),
        "元のエージェント" => Words.T("元のエージェント"),
        StopResponder.WslOriginRole => Words.T("元のエージェント（WSL を使用中）"),
        StopResponder.RegisteredAgentRole => Words.T("登録のエージェント"),
        StopResponder.DescendantRole => Words.T("子孫"),
        _ => role,
    };

    /// <summary>How a party's name is shown: only the product's own name for the WSL relay is translated, a real process name never.</summary>
    public static string PartyName(string name) => name == WslRelay.ShownName ? Words.T("WSL の受け渡し役（DllHost.exe）") : name;

    /// <summary>1.4.1: how a settlement is said on the screen. The value itself (in the answer and the records, also an older service's) is not changed.</summary>
    public static string ResolutionWords(string value) => value switch
    {
        StoppedParty.ResolvedTerminated => Words.T("終了しました"),
        StoppedParty.ResolvedUnfrozen => Words.T("フリーズを解除しました"),
        StoppedParty.ResolvedGone => Words.T("もう居ませんでした"),
        StoppedParty.ResolvedWithoutStopping => Words.T("フリーズしないまま進めました"),
        _ => value,
    };

    private static string NotConfirmed(string? note)
    {
        var words = NoteWording.Read(note);
        if (words.Any(w => w.Advice == NoteAdvice.Explorer)) return NoteWording.ExplorerReason;
        return words.Count == 0 ? Words.T("フリーズを確認できておりません")
            : Words.T("フリーズを確認できておりません（{0}）", string.Join(" / ", words.Select(w => w.Reason)));
    }

    // D3 section 4: for each opponent that cannot be stopped, at least one way is always shown. Each way is a sentence the person follows, not a button.
    public static SubjectLine Subject(UnstoppableSubject s)
    {
        var cut = Words.T("ネットワークを切るには、LAN の線を抜くか、Wi-Fi をオフにします");
        var taskMgr = Words.T("Ctrl＋Shift＋Esc でタスクマネージャーを開き、「詳細」でこの相手を探します");
        var name = PartyName(s.Name);
        // The reason is known: say it, with a way that fits it (never telling the person to end a part of Windows).
        if (s.Reason == UnstoppableReason.Unknown && NoteWording.Read(s.Note) is { Count: > 0 } words)
        {
            var why = words.FirstOrDefault(w => w.Advice == NoteAdvice.Explorer) ?? words[0];
            var said = why.Advice == NoteAdvice.AsWritten ? Words.T("{0}　対象プロセスはフリーズできません", why.Reason) : why.Reason;
            return new(name, said, why.Advice switch
            {
                NoteAdvice.Explorer => [Words.T("コピーや削除の進み具合のウィンドウが出ていれば、そこで「キャンセル」を押します")],
                NoteAdvice.Windows => [cut],
                NoteAdvice.HostWindow => [Words.T("そのウィンドウで動いている台本があれば、Ctrl＋C で止めます"), cut],
                NoteAdvice.Ended => [Words.T("同じ処理がまた動いていないか、Ctrl＋Shift＋Esc のタスクマネージャーで確かめます")],
                _ => [cut, taskMgr],
            });
        }
        return s.Reason switch
        {
            UnstoppableReason.Share => new(name, Words.T("共有（SMB）　対象プロセスはフリーズできません"), [Words.T("共有を切るには、管理者のターミナルで fsmgmt.msc と打ち、「セッション」でその接続を閉じます")]),
            UnstoppableReason.Wsl => new(name, Words.T("WSL　対象プロセスはフリーズできません"), [Words.T("WSL を閉じるには、管理者でないターミナルで wsl --shutdown と打ちます")]),
            UnstoppableReason.Defender => new(name, Words.T("Windows Defender　カナリアが削除されました"), [Words.T("検出の記録は、Windows セキュリティの「保護の履歴」で見られます")]),
            UnstoppableReason.Privilege => new(name, Words.T("権限が足りません"), [Words.T("管理者として開いたタスクマネージャーで、この相手を終了します")]),
            UnstoppableReason.Remote => new(name, Words.T("遠隔（ssh 等）　対象プロセスはフリーズできません"), [cut]),
            UnstoppableReason.OutOfScope => new(name, Words.T("対象外　対象プロセスはフリーズできません"), [cut, taskMgr]),
            _ => new(name, Words.T("理由は分かっておりません　対象プロセスはフリーズできません"), [cut, taskMgr]),
        };
    }

    private static string N(int v) => v.ToString("N0", CultureInfo.InvariantCulture);
    private static string Hm(DateTimeOffset t, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(t, tz).ToString("HH:mm");
}
