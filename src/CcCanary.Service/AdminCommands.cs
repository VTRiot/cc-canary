using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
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

    public AdminResponse Handle(AdminRequest r)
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
                return new AdminResponse(AdminResult.Done, "照合の時間の幅と期限を読みました", Attribution: _engine.AttributionWindow);   // reading changes nothing: no password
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
                return new AdminResponse(AdminResult.BadRequest, "この口で受けない要求です");
        }
    }

    private static AdminResponse? Refuse(PasswordVerdict v) => v.Check switch
    {
        PasswordCheck.Ok => null,
        PasswordCheck.Wrong => new AdminResponse(AdminResult.WrongPassword,
            v.WaitSeconds > 0 ? "パスワードが違います。続けて違えたので " + v.WaitSeconds + " 秒待たせます" : "パスワードが違います", WaitSeconds: v.WaitSeconds),
        PasswordCheck.Locked => new AdminResponse(AdminResult.Locked, "続けて違えたので、あと " + v.WaitSeconds + " 秒待ってください", WaitSeconds: v.WaitSeconds),
        _ => new AdminResponse(AdminResult.PasswordNotSet, "パスワードがまだ決まっていません。先に決めてください"),
    };

    private AdminResponse SetPassword(AdminRequest r)
    {
        // First setting: no password is needed (none exists). A change needs the present one (PROVISIONAL: the design's "昇格の確認の後に決め直す" is the pipe's own access list here).
        // A hash file that cannot be read counts as "not set": setting a new password is then the way to recover.
        if (_password.IsSet && Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        return _password.Set(r.NewPassword ?? "") switch
        {
            PasswordSetResult.Set => new AdminResponse(AdminResult.Done, "パスワードを決めました"),
            PasswordSetResult.TooShort => new AdminResponse(AdminResult.BadRequest, "パスワードは " + PasswordStore.MinLength + " 文字以上にしてください"),
            PasswordSetResult.TooLong => new AdminResponse(AdminResult.BadRequest, "パスワードが長すぎます"),
            _ => new AdminResponse(AdminResult.Failed, "パスワードを保存できませんでした"),
        };
    }

    // "場所を足す": the password first (nothing is looked at before it is right), then the folder rules, then the placement and the first inspection.
    // PROVISIONAL: the design says adding needs no elevation and no password (it is the guarding direction); the order of this stage asks for the password on both.
    private AdminResponse AddPlace(AdminRequest r)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        if (string.IsNullOrWhiteSpace(r.Place)) return new AdminResponse(AdminResult.BadRequest, "守るフォルダが指定されていません");
        var rep = _engine.AddPlaceChecked(r.Place);
        switch (rep.Kind)
        {
            case AddPlaceKind.Refused: return new AdminResponse(AdminResult.Refused, PlaceRules.Words(rep.Refusal));
            case AddPlaceKind.AlreadyListed: return new AdminResponse(AdminResult.Refused, "そのフォルダは、もう守る場所に入っています");
            case AddPlaceKind.TooMany: return new AdminResponse(AdminResult.Refused, "守る場所は " + _engine.PlaceLimit + " か所までです");
            case AddPlaceKind.Busy: return new AdminResponse(AdminResult.Incomplete, "検知を判定している途中か、片付け中です。少し待ってからもう一度");
        }
        return rep.State switch
        {
            PlaceState.P2Watching => new AdminResponse(AdminResult.Done, "囮を置いて、見張りを始めました"),
            PlaceState.P3PartialGap => new AdminResponse(AdminResult.Done, "囮を置いて見張りを始めましたが、一部欠けています。メインウィンドウで確かめてください"),
            _ => new AdminResponse(AdminResult.Incomplete, "場所は一覧に入れましたが、囮を置けていません。メインウィンドウで確かめてください"),
        };
    }

    // "場所を外す": the password first, then the engine takes away only the decoys that match its record.
    private AdminResponse RemovePlace(AdminRequest r)
    {
        if (Refuse(_password.Verify(r.Password)) is { } refused) return refused;
        if (string.IsNullOrWhiteSpace(r.Place)) return new AdminResponse(AdminResult.BadRequest, "外すフォルダが指定されていません");
        var rep = _engine.RemovePlace(r.Place);
        switch (rep.Kind)
        {
            case RemovePlaceKind.NotListed: return new AdminResponse(AdminResult.Refused, "そのフォルダは、守る場所に入っていません");
            case RemovePlaceKind.NotAllowed:
                return new AdminResponse(AdminResult.Refused, "今は、この場所を外せません（検知の後の片付けが先です。警戒中は、点検に落ちた場所だけ外せます）");
            case RemovePlaceKind.Busy: return new AdminResponse(AdminResult.Incomplete, rep.Detail ?? "検知を判定している途中か、片付け中です。少し待ってからもう一度");
            case RemovePlaceKind.RemovedNothingTaken: return new AdminResponse(AdminResult.Done, "場所を一覧から外しました。" + rep.Detail);
        }
        string done = "囮の項目を " + rep.Removed + " 個片付けて、場所を一覧から外しました";
        if (rep.Kept is { Count: > 0 } kept)
            return new AdminResponse(AdminResult.Incomplete,
                done + "。ただし " + kept.Count + " 個は控えと違うか消せなかったので残しています（例: " + string.Join("、", kept.Take(3).Select(k => k.Rel)) + "）。ほかの物には触っていません",
                rep.Removed, kept.Count);
        return new AdminResponse(AdminResult.Done, done, rep.Removed);
    }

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
                (reset ? "既定に戻しました。" : "変えました。") + "前の幅 " + now.WindowBeforeMs + " ミリ秒、後の幅 " + now.WindowAfterMs + " ミリ秒、期限 " + now.DeadlineMs + " ミリ秒。次に囮が鳴った時から効きます", Attribution: now),
            WatchEngine.AttributionChange.OutOfRange => new AdminResponse(AdminResult.BadRequest, problem ?? "値が範囲の外です"),
            _ => new AdminResponse(AdminResult.Failed, problem ?? "設定を保存できませんでした"),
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
            return new AdminResponse(AdminResult.BadRequest, "承知する検知の番号と、確かめた時の印が要ります", Detections: now.Count > 0 ? now : null);
        }
        // N4 fix 1: the list that goes with the answer is read by the engine in the same section as the decision (a refusal carries the list it was decided against; an acknowledgement, the list as of it)
        var kind = _engine.Acknowledge(id, r.Mark, out var awaiting);
        var list = awaiting.Count > 0 ? awaiting : null;
        switch (kind)
        {
            case AcknowledgeKind.Acked: return new AdminResponse(AdminResult.Done, "検知 " + id + " の承知を書きました。置き直しに進めるかは、片付けの操作で確かめます", Detections: list);
            case AcknowledgeKind.NoSuchDetection: return new AdminResponse(AdminResult.Refused, "その番号の検知はありません（もう済んだか、番号が違います）", Detections: list);
            case AcknowledgeKind.AlreadyAcked: return new AdminResponse(AdminResult.Refused, "その検知は、もう承知が済んでいます", Detections: list);
            default: return new AdminResponse(AdminResult.Refused, "確かめた時から、検知の分類か相手の一覧が変わっています。印を確かめ直してから、もう一度", Detections: list);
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
            return new AdminResponse(AdminResult.Refused, "確認した後に、対象のプロセスが増えました。まだ何もしていません", 0, rep.Remaining,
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
        string done = rep.PlacesReplaced > 0 ? CleanedWords(rep.PlacesReplaced) + "。" : "";
        // B63-2: what remains is said in two parts: those that cannot be stopped (the list the person can answer), and the rest (to be ended / unfrozen again). Those left running on the person's word are said apart from Resolved.
        int others = rep.Remaining - rep.UnstoppableCount;
        string notSettled = (rep.UnstoppableCount > 0 ? rep.UnstoppableCount + " 件のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません。" : "")
            + (others > 0 ? others + " 件のプロセス" + (action == ResolveAction.Terminate ? "を終了した" : "のフリーズを解除した") + "と確かめられませんでした。" : "");
        string left = rep.LeftRunning > 0 ? rep.LeftRunning + " 件は、フリーズしないまま進めました。" : "";
        string besides = rep.LeftRunning > 0 && rep.Resolved > 0 ? "ほかに " : "";   // only where the number settled was said just before
        // B63-2: an answer that says how many were left running says the others that were settled too (without that it does not, as before).
        string leftSoFar = besides == "" ? left : rep.Resolved + " 件のプロセスが済みました。" + besides + left;
        // N4 first slice (design I5, D2): a detection that needs the person's acknowledgement and has no valid one keeps the clean-up from going on, whoever is settled. It is said as a reason of its own and carried in Detections (id, mark, reasons),
        // also alongside the words above (Busy, Remaining) when both hold. Nothing is said about it when there is none.
        var ack = rep.AwaitingAck is { Count: > 0 } a ? a : null;
        // N4 fix 2: the reason said is the reason of the detections in the list (not always "who deleted it is not known": a detection may need the acknowledgement only because some notices were not seen).
        string because = ack is null ? "" : AckBecause(ack);
        string ackWords = ack is null ? "" : "。ほかに、承知が済んでいない検知が " + ack.Count + " 件あります（" + because + "、「残る危険を承知で進める」が済むまで、置き直しに進めません）";
        // N4 fix 1: stopped for the acknowledgement alone (no opponent, ring or answer in hand anywhere): said as that, not as "an opponent is not settled or a detection is being judged".
        if (rep.Busy && rep.BusyAckOnly && ack is not null)
            return new AdminResponse(AdminResult.Incomplete,
                done + leftSoFar + notSettled + ack.Count + " 件の検知は、" + because + "、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）", rep.Resolved, rep.Remaining, Detections: ack);
        if (rep.Busy)
            return new AdminResponse(AdminResult.Incomplete,
                done + leftSoFar + notSettled + (rep.PlacesReplaced > 0
                    ? "片付けが止まった場所があります（済んでいないプロセスがあるか、判断中の検知があります）。状況を確かめてから、もう一度"
                    : "片付けはまだ進められません（済んでいないプロセスがあるか、判断中の検知があります）。少し待ってからもう一度") + ackWords,
                rep.Resolved, rep.Remaining, Detections: ack);
        if (rep.Remaining > 0)
            return new AdminResponse(AdminResult.Incomplete,
                (rep.PlacesReplaced > 0 ? done + leftSoFar + notSettled + "プロセスを確かめてから、もう一度" : leftSoFar + notSettled + "片付けは進めていません") + ackWords,
                rep.Resolved, rep.Remaining, Detections: ack);
        if (ack is not null)
        {
            string settledSoFar = rep.Resolved > 0 ? rep.Resolved + " 件のプロセスが済みました。" : "";
            return new AdminResponse(AdminResult.Incomplete,
                settledSoFar + besides + left + ack.Count + " 件の検知は、" + because + "、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）",
                rep.Resolved, 0, Detections: ack);
        }
        string settledWords = rep.ResolvedGone > 0
            ? rep.Resolved + " 件のプロセスが済みました（" + (action == ResolveAction.Terminate ? "終了" : "フリーズの解除") + "を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）。"
            : rep.Resolved + " 件のプロセス" + (action == ResolveAction.Terminate ? "を終了しました。" : "のフリーズを解除しました。");
        if (rep.Resolved == 0) settledWords = "";   // 1.5.1: "0 件" is never said
        if (rep.RangDuring)   // B70: a detection came in during the clean-up and is still being judged: not "done"
            return new AdminResponse(AdminResult.Incomplete, settledWords + besides + left + (rep.PlacesReplaced > 0 ? CleanedWords(rep.PlacesReplaced) + "。" : "") + "その間に新しい検知があり、いま判断しています。状況を確かめてから、もう一度", rep.Resolved, 0);
        string said = settledWords + besides + left + CleanedWords(rep.PlacesReplaced);
        if (rep.Resolved == 0 && rep.LeftRunning == 0 && rep.PlacesReplaced == 0)   // 1.5.1: nothing was there to do: not to be shown as "done"
            return new AdminResponse(AdminResult.Done, action == ResolveAction.Terminate ? "終了するプロセスはありませんでした。" : "フリーズを解除するプロセスはありませんでした。", Idle: true);
        return new AdminResponse(AdminResult.Done, said, rep.Resolved, 0);
    }

    /// <summary>
    /// N4 fix 2: why the detections in the list need the acknowledgement, from their reasons as the list carries them (AckLedger.Words): the owner is not known ("主が分からない"), the owner is known but has ended and its origin is not ("主が終わっていて元も分からない"), some notices were not seen ("見えていない通知"), or a mix.
    /// Only notices not seen: it says that, not "who deleted it is not known" (the owner of what was seen is decided).
    /// </summary>
    internal static string AckBecause(IReadOnlyList<DetectionAckInfo> ack)
    {
        // B47: the words are kept in one place (Core AckWording) so the confirmation exe's list says them the same way. N4 fix 3: three reasons, said as they are (AckLedger.Words).
        return AckWording.Because(ack);
    }

    // 1.5.1: says only that the places were inspected again, not that the decoys could be put back (that is each place's own state). Nothing for none.
    private static string CleanedWords(int places) => places > 0 ? "守る場所 " + places + " か所を点検し直しました" : "";
}
