using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Password;
using CcCanary.Core.Places;
using CcCanary.Core.Settings;
using CcCanary.Core.State;

namespace CcCanary.Service;

/// <summary>
/// What the service does for a request that came in on the admin pipe (the "管理の口"): check the password, then act. Only this class checks the password
/// (the confirmation exe never does). Nothing is changed unless the password was right. No password and no hash is ever put into a message or a note.
/// </summary>
public sealed class AdminCommands
{
    private readonly PasswordStore _password;
    private readonly WatchEngine _engine;

    public AdminCommands(PasswordStore password, WatchEngine engine)
    {
        _password = password;
        _engine = engine;
    }

    /// <summary>The status answer with "a password has been set" (true / false only), for the screen's first-step guide. Kept here because this class holds the store.</summary>
    public StatusResponse WithPasswordState(StatusResponse s) => s with { PasswordSet = _password.IsSet };

    // The service decides no language of its own: each request is answered in its own, for this flow only.
    public AdminResponse Handle(AdminRequest r)
    {
        using var language = Words.Use(LanguageChoice.Parse(r.Lang) ?? UiLanguage.Japanese);
        return Answer(r);
    }

    private AdminResponse Answer(AdminRequest r)
    {
        switch (r.Kind)
        {
            case AdminProtocol.SetPasswordKind:
                return SetPassword(r);
            case AdminProtocol.AddPlaceKind:
                return AddPlace(r);
            case AdminProtocol.RemovePlaceKind:
                return RemovePlace(r);
            case AdminProtocol.GetAttributionSettingsKind:
                return new AdminResponse(AdminResult.Done, Words.T("照合の時間の幅と期限を読みました"), Attribution: _engine.AttributionWindow);   // reading changes nothing: no password
            case AdminProtocol.SetAttributionSettingsKind:
                return ChangeAttribution(r, reset: false);
            case AdminProtocol.ResetAttributionSettingsKind:
                return ChangeAttribution(r, reset: true);
            case AdminProtocol.AcknowledgeKind:
                return Acknowledge(r);
            case AdminProtocol.TerminateKind:
            case AdminProtocol.UnfreezeKind:
                return Settle(r, r.Kind == AdminProtocol.TerminateKind ? ResolveAction.Terminate : ResolveAction.Unfreeze);
            default:
                return new AdminResponse(AdminResult.BadRequest, Words.T("この口で受けない要求です"));
        }
    }

    private static AdminResponse? Refuse(PasswordVerdict v) => v.Check switch
    {
        PasswordCheck.Ok => null,
        PasswordCheck.Wrong => new AdminResponse(AdminResult.WrongPassword,
            v.WaitSeconds > 0 ? Words.T("パスワードが違います。続けて違えたので {0} 秒待たせます", v.WaitSeconds) : Words.T("パスワードが違います"), WaitSeconds: v.WaitSeconds),
        PasswordCheck.Locked => new AdminResponse(AdminResult.Locked, Words.T("続けて違えたので、あと {0} 秒待ってください", v.WaitSeconds), WaitSeconds: v.WaitSeconds),
        _ => new AdminResponse(AdminResult.PasswordNotSet, Words.T("パスワードがまだ決まっていません。先に決めてください")),
    };

    private AdminResponse SetPassword(AdminRequest r)
    {
        // First setting: no password is needed (none exists). A change needs the present one (PROVISIONAL: the design's "昇格の確認の後に決め直す" is the pipe's own access list here).
        // A hash file that cannot be read counts as "not set": setting a new password is then the way to recover.
        if (_password.IsSet && Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        return _password.Set(r.NewPassword ?? "") switch
        {
            PasswordSetResult.Set => new AdminResponse(AdminResult.Done, Words.T("パスワードを決めました")),
            PasswordSetResult.TooShort => new AdminResponse(AdminResult.BadRequest, Words.T("パスワードは {0} 文字以上にしてください", PasswordStore.MinLength)),
            PasswordSetResult.TooLong => new AdminResponse(AdminResult.BadRequest, Words.T("パスワードが長すぎます")),
            _ => new AdminResponse(AdminResult.Failed, Words.T("パスワードを保存できませんでした")),
        };
    }

    // "場所を足す": the password first (nothing is looked at before it is right), then the folder rules, then the placement and the first inspection.
    // PROVISIONAL: the design says adding needs no elevation and no password (it is the guarding direction); the order of this stage asks for the password on both.
    private AdminResponse AddPlace(AdminRequest r)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        if (string.IsNullOrWhiteSpace(r.Place)) return new AdminResponse(AdminResult.BadRequest, Words.T("守るフォルダが指定されていません"));
        var rep = _engine.AddPlaceChecked(r.Place);
        switch (rep.Kind)
        {
            case AddPlaceKind.Refused: return new AdminResponse(AdminResult.Refused, PlaceRules.Words(rep.Refusal));
            case AddPlaceKind.AlreadyListed: return new AdminResponse(AdminResult.Refused, Words.T("そのフォルダは、もう守る場所に入っています"));
            case AddPlaceKind.TooMany: return new AdminResponse(AdminResult.Refused, Words.T("守る場所は {0} か所までです", _engine.PlaceLimit));
            case AddPlaceKind.Busy: return new AdminResponse(AdminResult.Incomplete, Words.T("検知を判定している途中か、片付け中です。少し待ってからもう一度"));
        }
        return rep.State switch
        {
            PlaceState.P2Watching => new AdminResponse(AdminResult.Done, Words.T("囮を置いて、見張りを始めました")),
            PlaceState.P3PartialGap => new AdminResponse(AdminResult.Done, Words.T("囮を置いて見張りを始めましたが、一部欠けています。メインウィンドウで確かめてください")),
            _ => new AdminResponse(AdminResult.Incomplete, Words.T("場所は一覧に入れましたが、囮を置けていません。メインウィンドウで確かめてください")),
        };
    }

    // "場所を外す": the password first, then the engine takes away only the decoys that match its record.
    private AdminResponse RemovePlace(AdminRequest r)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        if (string.IsNullOrWhiteSpace(r.Place)) return new AdminResponse(AdminResult.BadRequest, Words.T("外すフォルダが指定されていません"));
        var rep = _engine.RemovePlace(r.Place);
        switch (rep.Kind)
        {
            case RemovePlaceKind.NotListed: return new AdminResponse(AdminResult.Refused, Words.T("そのフォルダは、守る場所に入っていません"));
            case RemovePlaceKind.NotAllowed:
                return new AdminResponse(AdminResult.Refused, Words.T("今は、この場所を外せません（検知の後の片付けが先です。警戒中は、点検に落ちた場所だけ外せます）"));
            case RemovePlaceKind.Busy: return new AdminResponse(AdminResult.Incomplete, RemoveWhyWords(rep.Why) ?? Words.T("検知を判定している途中か、片付け中です。少し待ってからもう一度"));
            case RemovePlaceKind.RemovedNothingTaken: return new AdminResponse(AdminResult.Done, Sentences(Words.T("場所を一覧から外しました。"), RemoveWhyWords(rep.Why) ?? ""));
        }
        string done = Words.T("囮の項目を {0} 個片付けて、場所を一覧から外しました", rep.Removed);
        if (rep.Kept is { Count: > 0 } kept)
            return new AdminResponse(AdminResult.Incomplete,
                Words.T("{0}。ただし {1} 個は控えと違うか消せなかったので残しています（例: {2}）。ほかの物には触っていません", done, kept.Count, string.Join(Words.T("、"), kept.Take(3).Select(k => k.Rel))),
                rep.Removed, kept.Count);
        return new AdminResponse(AdminResult.Done, done, rep.Removed);
    }

    private static string? RemoveWhyWords(RemovePlaceWhy why) => why switch
    {
        RemovePlaceWhy.DetectionCameIn => Words.T("検知が入ったので、場所は一覧に残しました"),
        RemovePlaceWhy.NoRecord => Words.T("囮の控えが無いので、囮は片付けていません"),
        RemovePlaceWhy.RecordUnreadable => Words.T("囮の控えが読めないので、囮は片付けていません"),
        RemovePlaceWhy.RecordOfAnotherPlace => Words.T("囮の控えが別の場所の物なので、囮は片付けていません"),
        RemovePlaceWhy.PlaceNotFound => Words.T("場所が見つからないので、囮は片付けていません（控えは残しました）"),
        RemovePlaceWhy.RemovalFailed => Words.T("囮を片付けられませんでした"),
        _ => null,
    };

    // "照合の時間の幅": the password first (nothing is looked at before it is right), then the ranges, then save, then it is in force for the next ring.
    private AdminResponse ChangeAttribution(AdminRequest r, bool reset)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        string? problem;
        var res = reset
            ? _engine.ResetAttributionWindow(out problem)
            : _engine.ChangeAttributionWindow(r.WindowBeforeMs, r.WindowAfterMs, r.DeadlineMs, out problem);
        var now = _engine.AttributionWindow;
        return res switch
        {
            WatchEngine.AttributionChange.Done => new AdminResponse(AdminResult.Done,
                reset
                    ? Words.T("既定に戻しました。前の幅 {0} ミリ秒、後の幅 {1} ミリ秒、期限 {2} ミリ秒。次に囮が鳴った時から効きます", now.WindowBeforeMs, now.WindowAfterMs, now.DeadlineMs)
                    : Words.T("変えました。前の幅 {0} ミリ秒、後の幅 {1} ミリ秒、期限 {2} ミリ秒。次に囮が鳴った時から効きます", now.WindowBeforeMs, now.WindowAfterMs, now.DeadlineMs), Attribution: now),
            WatchEngine.AttributionChange.OutOfRange => new AdminResponse(AdminResult.BadRequest, problem ?? Words.T("値が範囲の外です")),
            WatchEngine.AttributionChange.SaveFailed => new AdminResponse(AdminResult.Failed, Words.T("設定を保存できませんでした。今の値のままです")),
            _ => new AdminResponse(AdminResult.Failed, Words.T("設定を保存できませんでした")),
        };
    }

    // N4 first slice, "残る危険を承知で進める": the password first, then the engine takes the acknowledgement only for the mark the person looked at.
    private AdminResponse Acknowledge(AdminRequest r)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        if (r.DetectionId is not { } id || string.IsNullOrEmpty(r.Mark))
        {
            // N4 fix 2: a refusal for the shape of the request (no number, no mark, an empty mark) carries the list as of the refusal too (read in one section by the engine), like every other refusal after the password.
            var now = _engine.DetectionsAwaitingAck();
            return new AdminResponse(AdminResult.BadRequest, Words.T("承知する検知の番号と、確かめた時の印が要ります"), Detections: now.Count > 0 ? now : null);
        }
        // N4 fix 1: the list that goes with the answer is read by the engine in the same section as the decision (a refusal carries the list it was decided against; an acknowledgement, the list as of it)
        var kind = _engine.Acknowledge(id, r.Mark, out var awaiting);
        var list = awaiting.Count > 0 ? awaiting : null;
        switch (kind)
        {
            case AcknowledgeKind.Acked: return new AdminResponse(AdminResult.Done, Words.T("検知 {0} の承知を書きました。置き直しに進めるかは、片付けの操作で確かめます", id), Detections: list);
            case AcknowledgeKind.NoSuchDetection: return new AdminResponse(AdminResult.Refused, Words.T("その番号の検知はありません（もう済んだか、番号が違います）"), Detections: list);
            case AcknowledgeKind.AlreadyAcked: return new AdminResponse(AdminResult.Refused, Words.T("その検知は、もう承知が済んでいます"), Detections: list);
            default: return new AdminResponse(AdminResult.Refused, Words.T("確かめた時から、検知の分類か相手の一覧が変わっています。印を確かめ直してから、もう一度"), Detections: list);
        }
    }

    private AdminResponse Settle(AdminRequest r, ResolveAction action)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        return SettleResponse(_engine.Resolve(action, r.GoOnMark, r.Shown), action);
    }

    /// <summary>The answer to a settlement from what the engine reported (apart from the password check, so a test can ask it for every report).</summary>
    internal static AdminResponse SettleResponse(ResolveReport rep, ResolveAction action)
    {
        if (rep.NotShown is { } now)   // 1.5.1: nothing was done
            return new AdminResponse(AdminResult.Refused, Words.T("確認した後に、対象のプロセスが増えました。まだ何もしていません"), 0, rep.Remaining,
                Current: now.Take(ListLimit).ToList(), CurrentMore: Math.Max(0, now.Count - ListLimit));
        var told = rep.Told ?? [];
        return SettleWords(rep, action) with
        {
            LeftRunning = rep.LeftRunning, Unstoppable = rep.Unstoppable, UnstoppableMark = rep.UnstoppableMark, UnstoppableCount = rep.UnstoppableCount,
            Settled = told.Take(ListLimit).ToList(), SettledMore = Math.Max(0, told.Count - ListLimit),
        };
    }

    private const int ListLimit = 50;   // the same as the list of those that cannot be stopped (B63-2)

    private static AdminResponse SettleWords(ResolveReport rep, ResolveAction action)
    {
        // R28-i: a report can carry places that were cleaned (PlacesReplaced) together with Busy or Remaining (a clean-up of several places where one could not be let go, an opponent that came in meanwhile):
        // then "nothing was cleaned" would be false, and the person is told what was done and that the rest needs another try.
        // What the numbers say, and no more: PlacesReplaced counts the places that LEFT P6 (a place that was gone, or whose decoys could not all be put back, is counted too), so the words say that the clean-up of
        // that many places was carried on and the result of the putting back is each place's own state: they never say that the decoys were put back. Busy says that some place could not be let go of now:
        // an opponent that is not settled, or a detection that is being judged (a ring made, a deletion received, a handling or an answer running): the report cannot tell which of them, so the words name both.
        // Remaining is always said when it is above 0 (also with Busy, also when no place was cleaned), and the words never assume that "another place" exists: only the counts the report carries are said.
        // Resolved counts the opponents settled by this call. The report cannot split it: one that was in a job and gone before the operation is counted by the operation's result (Done is the job's state) only when its row is Done and its version is the one Resolve saw (a row that came in again is settled by the OS check and is in ResolvedGone if gone), so the words
        // never say how many were ended / unfrozen; with ResolvedGone > 0 they say only the total and that opponents found gone are among them. PlacesReplaced > 0 with Remaining > 0 (Busy or not) does not say that a "rest" of
        // clean-up exists (an opponent can come in after the last place was handled): the words say that the opponents are not confirmed and to try again. A Busy report with no place cleaned (PlacesReplaced 0) is also made by the early
        // return before any place was looked at: it does not say that a place waits.
        // 1.6.0: every sentence is one whole template; only whole sentences are put side by side (Sentences).
        string done = rep.PlacesReplaced > 0 ? Words.T("守る場所 {0} か所を点検し直しました。", rep.PlacesReplaced) : "";
        // B63-2: what remains is said in two parts: those that cannot be stopped (the list the person can answer), and the rest (to be ended / unfrozen again). Those left running on the person's word are said apart from Resolved.
        int others = rep.Remaining - rep.UnstoppableCount;
        string notSettled = Sentences(
            rep.UnstoppableCount > 0 ? Words.T("{0} 件のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません。", rep.UnstoppableCount) : "",
            others <= 0 ? "" : action == ResolveAction.Terminate ? Words.T("{0} 件のプロセスを終了したと確かめられませんでした。", others) : Words.T("{0} 件のプロセスのフリーズを解除したと確かめられませんでした。", others));
        bool besides = rep.LeftRunning > 0 && rep.Resolved > 0;   // "also" only where the number settled was said just before
        string left = rep.LeftRunning <= 0 ? ""
            : besides ? Words.T("ほかに {0} 件は、フリーズしないまま進めました。", rep.LeftRunning)
            : Words.T("{0} 件は、フリーズしないまま進めました。", rep.LeftRunning);
        string handled = rep.Resolved > 0 ? Words.T("{0} 件のプロセスが済みました。", rep.Resolved) : "";
        // B63-2: an answer that says how many were left running says the others that were settled too (without that it does not, as before).
        string leftSoFar = besides ? Sentences(handled, left) : left;
        // N4 first slice (design I5, D2): a detection that needs the person's acknowledgement and has no valid one keeps the clean-up from going on, whoever is settled. It is said as a reason of its own and carried in Detections (id, mark, reasons),
        // also alongside the words above (Busy, Remaining) when both hold. Nothing is said about it when there is none.
        var ack = rep.AwaitingAck is { Count: > 0 } a ? a : null;
        // N4 fix 2: the reason said is the reason of the detections in the list (not always "who deleted it is not known": a detection may need the acknowledgement only because some notices were not seen).
        string because = ack is null ? "" : AckBecause(ack);
        string WithAck(string said) => ack is null ? said
            : Words.T("{0}。ほかに、承知が済んでいない検知が {1} 件あります（{2}、「残る危険を承知で進める」が済むまで、置き直しに進めません）", said, ack.Count, because);
        string AckFirst() => Words.T("{0} 件の検知は、{1}、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）", ack!.Count, because);
        // N4 fix 1: stopped for the acknowledgement alone (no opponent, ring or answer in hand anywhere): said as that, not as "an opponent is not settled or a detection is being judged".
        if (rep.Busy && rep.BusyAckOnly && ack is not null)
            return new AdminResponse(AdminResult.Incomplete, Sentences(done, leftSoFar, notSettled, AckFirst()), rep.Resolved, rep.Remaining, Detections: ack);
        if (rep.Busy)
            return new AdminResponse(AdminResult.Incomplete,
                WithAck(Sentences(done, leftSoFar, notSettled, rep.PlacesReplaced > 0
                    ? Words.T("片付けが止まった場所があります（済んでいないプロセスがあるか、判断中の検知があります）。状況を確かめてから、もう一度")
                    : Words.T("片付けはまだ進められません（済んでいないプロセスがあるか、判断中の検知があります）。少し待ってからもう一度"))),
                rep.Resolved, rep.Remaining, Detections: ack);
        if (rep.Remaining > 0)
            return new AdminResponse(AdminResult.Incomplete,
                WithAck(rep.PlacesReplaced > 0
                    ? Sentences(done, leftSoFar, notSettled, Words.T("プロセスを確かめてから、もう一度"))
                    : Sentences(leftSoFar, notSettled, Words.T("片付けは進めていません"))),
                rep.Resolved, rep.Remaining, Detections: ack);
        if (ack is not null)
            return new AdminResponse(AdminResult.Incomplete, Sentences(handled, left, AckFirst()), rep.Resolved, 0, Detections: ack);
        string settledWords = rep.Resolved == 0 ? ""   // 1.5.1: "0 件" is never said
            : rep.ResolvedGone > 0
                ? action == ResolveAction.Terminate
                    ? Words.T("{0} 件のプロセスが済みました（終了を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）。", rep.Resolved)
                    : Words.T("{0} 件のプロセスが済みました（フリーズの解除を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）。", rep.Resolved)
                : action == ResolveAction.Terminate
                    ? Words.T("{0} 件のプロセスを終了しました。", rep.Resolved)
                    : Words.T("{0} 件のプロセスのフリーズを解除しました。", rep.Resolved);
        if (rep.RangDuring)   // B70: a detection came in during the clean-up and is still being judged: not "done"
            return new AdminResponse(AdminResult.Incomplete, Sentences(settledWords, left, done, Words.T("その間に新しい検知があり、いま判断しています。状況を確かめてから、もう一度")), rep.Resolved, 0);
        if (rep.Resolved == 0 && rep.LeftRunning == 0 && rep.PlacesReplaced == 0)   // 1.5.1: nothing was there to do: not to be shown as "done"
            return new AdminResponse(AdminResult.Done, action == ResolveAction.Terminate ? Words.T("終了するプロセスはありませんでした。") : Words.T("フリーズを解除するプロセスはありませんでした。"), Idle: true);
        // 1.5.1: says only that the places were inspected again, not that the decoys could be put back (that is each place's own state). Nothing for none.
        string cleaned = rep.PlacesReplaced > 0 ? Words.T("守る場所 {0} か所を点検し直しました", rep.PlacesReplaced) : "";
        return new AdminResponse(AdminResult.Done, Sentences(settledWords, left, cleaned), rep.Resolved, 0);
    }

    // Whole sentences side by side: English has a space between them, Japanese none.
    private static string Sentences(params string[] sentences) =>
        string.Join(Words.Current == UiLanguage.English ? " " : "", sentences.Where(s => s.Length > 0));

    /// <summary>
    /// N4 fix 2: why the detections in the list need the acknowledgement, from their reasons as the list carries them (AckLedger.Words): the owner is not known ("主が分からない"), the owner is known but has ended and its origin is not ("主が終わっていて元も分からない"), some notices were not seen ("見えていない通知"), or a mix.
    /// Only notices not seen: it says that, not "who deleted it is not known" (the owner of what was seen is decided).
    /// </summary>
    internal static string AckBecause(IReadOnlyList<DetectionAckInfo> ack)
    {
        // B47: the words are kept in one place (Core AckWording) so the confirmation exe's list says them the same way. N4 fix 3: three reasons, said as they are (AckLedger.Words).
        return AckWording.Because(ack);
    }
}
