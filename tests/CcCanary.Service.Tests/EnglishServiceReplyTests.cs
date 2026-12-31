using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Ipc;
using CcCanary.Core.Password;
using CcCanary.Core.Places;

namespace CcCanary.Service.Tests;

// 1.6.0 stage 3b: the sentence of every kind of reply, asked for in Japanese and in English through the same steps.
// Every folder is a temporary one; only child processes the test started are frozen, ended or unfrozen.
[Collection("RealFreeze")]   // real child processes, timed by the settlement: run alone (B36)
public class EnglishServiceReplyTests
{
    // kana, CJK ideographs, CJK punctuation and full width forms
    private static bool Japanese(char c) => (int)c is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x9FFF or >= 0xFF00 and <= 0xFFEF;

    private sealed class Talk(AdminHarness h, string lang)
    {
        public readonly List<string> Said = new();

        public AdminResponse Send(string kind, string? pw = AdminHarness.Pw, string? place = null, string? newPw = null, int? before = null, int? after = null, int? deadline = null, int? id = null, string? mark = null)
        {
            var r = h.Commands.Handle(new AdminRequest(kind, pw, newPw, place, before, after, deadline, id, mark, Lang: lang));
            Said.Add(r.Result + " " + r.Message);
            return r;
        }
    }

    private static List<string> Passwords(string lang)
    {
        using var h = new AdminHarness(setPassword: false);
        var t = new Talk(h, lang);
        t.Send(AdminProtocol.AddPlaceKind, place: h.T.Sub("other"));
        t.Send(AdminProtocol.SetPasswordKind, null, newPw: "");
        t.Send(AdminProtocol.SetPasswordKind, null, newPw: new string('a', PasswordStore.MaxLength + 1));
        t.Send(AdminProtocol.SetPasswordKind, null, newPw: AdminHarness.Pw);
        for (int i = 0; i < 6; i++) t.Send(AdminProtocol.ResetAttributionSettingsKind, "wrong-pw-0000");
        return t.Said;
    }

    private static List<string> Settings(string lang)
    {
        using var h = new AdminHarness();
        var t = new Talk(h, lang);
        t.Send(AdminProtocol.GetAttributionSettingsKind, null);
        t.Send(AdminProtocol.SetAttributionSettingsKind, before: 2000, after: 100, deadline: 3000);
        t.Send(AdminProtocol.ResetAttributionSettingsKind);
        t.Send(AdminProtocol.SetAttributionSettingsKind, before: 2000, after: 100);
        t.Send(AdminProtocol.SetAttributionSettingsKind, before: -1, after: 100, deadline: 3000);
        Directory.CreateDirectory(h.Opt.AttributionSettingsFile + ".new");
        File.Delete(h.Opt.AttributionSettingsFile);
        Directory.CreateDirectory(h.Opt.AttributionSettingsFile);   // the save cannot write here
        t.Send(AdminProtocol.ResetAttributionSettingsKind);
        t.Send("no-such-kind");
        return t.Said;
    }

    private static List<string> Places(string lang)
    {
        using var h = new AdminHarness(placeLimit: 2);
        var t = new Talk(h, lang);
        string second = h.T.Sub("second");
        t.Send(AdminProtocol.AddPlaceKind, place: " ");
        t.Send(AdminProtocol.AddPlaceKind, place: h.Place);
        t.Send(AdminProtocol.AddPlaceKind, place: Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        t.Send(AdminProtocol.AddPlaceKind, place: second);
        t.Send(AdminProtocol.AddPlaceKind, place: h.T.Sub("third"));
        t.Send(AdminProtocol.RemovePlaceKind, place: " ");
        t.Send(AdminProtocol.RemovePlaceKind, place: h.T.Sub("never-listed"));
        t.Send(AdminProtocol.RemovePlaceKind, place: second);
        return t.Said;
    }

    // places put on the list without being inspected (not watched), so that their records and decoys can be changed without a ring
    private static List<string> Leftovers(string lang)
    {
        using var h = new AdminHarness();
        var t = new Talk(h, lang);

        string changed = h.T.Sub("changed");
        var placed = DecoyPlacer.Place(changed);
        LedgerStore.Save(h.Opt.LedgerFileFor(changed), placed.Ledger);
        File.WriteAllText(Path.Combine(changed, placed.Ledger.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel), "written by the test");
        h.Engine.AddPlace(changed);
        t.Send(AdminProtocol.RemovePlaceKind, place: changed);

        string noRecord = h.T.Sub("no-record");
        h.Engine.AddPlace(noRecord);
        t.Send(AdminProtocol.RemovePlaceKind, place: noRecord);

        string broken = h.T.Sub("broken");
        h.Engine.AddPlace(broken);
        File.WriteAllText(h.Opt.LedgerFileFor(broken), "not a record");
        t.Send(AdminProtocol.RemovePlaceKind, place: broken);

        string foreign = h.T.Sub("foreign");
        h.Engine.AddPlace(foreign);
        LedgerStore.Save(h.Opt.LedgerFileFor(foreign), placed.Ledger);
        t.Send(AdminProtocol.RemovePlaceKind, place: foreign);

        string gone = Path.Combine(h.T.Path, "gone");
        string was = h.T.Sub("gone");
        LedgerStore.Save(h.Opt.LedgerFileFor(was), DecoyPlacer.Place(was).Ledger);
        h.Engine.AddPlace(was);
        Directory.Move(was, gone + "-moved");
        t.Send(AdminProtocol.RemovePlaceKind, place: was);
        return t.Said;
    }

    private static List<string> Settlement(string lang, string kind)
    {
        using var h = new AdminHarness();
        var t = new Talk(h, lang);
        t.Send(kind);                                                   // nobody to settle
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        t.Send(AdminProtocol.RemovePlaceKind, place: h.Place);          // not now
        var row = h.Status().Stopped!.Single();
        h.Engine.Absorb(new StopOutcome(AttributionKind.Unknown, "r", [row], AckReasons: AckReason.MainUnknown));
        var det = Assert.Single(t.Send(kind).Detections!);              // settled, but the detection needs the acknowledgement
        t.Send(kind);
        t.Send(AdminProtocol.AcknowledgeKind);
        t.Send(AdminProtocol.AcknowledgeKind, id: det.Id + 100, mark: det.Mark);
        t.Send(AdminProtocol.AcknowledgeKind, id: det.Id, mark: "another");
        t.Send(AdminProtocol.AcknowledgeKind, id: det.Id, mark: det.Mark);
        t.Send(AdminProtocol.AcknowledgeKind, id: det.Id, mark: det.Mark);
        t.Send(kind);
        return t.Said;
    }

    private static List<string> Refusals()
    {
        return Enum.GetValues<PlaceRefusal>().Where(r => r != PlaceRefusal.None).Select(r => r + " " + PlaceRules.Words(r)).ToList();
    }

    private static List<string> RefusalsIn(string lang)
    {
        using var _ = CcCanary.Core.Language.Words.Use(lang == "en" ? CcCanary.Core.Language.UiLanguage.English : CcCanary.Core.Language.UiLanguage.Japanese);
        return Refusals();
    }

    private static List<string> Run(string what, string lang) => what switch
    {
        "password" => Passwords(lang),
        "settings" => Settings(lang),
        "places" => Places(lang),
        "leftovers" => Leftovers(lang),
        "refusals" => RefusalsIn(lang),
        "terminate" => Settlement(lang, AdminProtocol.TerminateKind),
        _ => Settlement(lang, AdminProtocol.UnfreezeKind),
    };

    private static readonly Dictionary<string, string[]> English = new()
    {
        ["password"] =
        [
            "PasswordNotSet No password is set yet. Set one first",
            "BadRequest The password must be at least 1 character",
            "BadRequest The password is too long",
            "Done Password set",
            "WrongPassword Wrong password",
            "WrongPassword Wrong password",
            "WrongPassword Wrong password",
            "WrongPassword Wrong password",
            "WrongPassword Wrong password. Too many wrong attempts, so you must wait 60 seconds",
            "Locked Too many wrong attempts. Wait 60 more seconds",
        ],
        ["settings"] =
        [
            "Done Read the matching time window and deadline",
            "Done Changed: window before 2000 ms, window after 100 ms, deadline 3000 ms. Applies from the next time a decoy is triggered",
            "Done Reset to default: window before 2000 ms, window after 100 ms, deadline 3000 ms. Applies from the next time a decoy is triggered",
            "BadRequest Specify all of window before, window after and deadline",
            "BadRequest Enter whole numbers: window before must be 100–10000 ms (entered: -1)",
            "Failed Couldn't save the settings. The current values are unchanged",
            "BadRequest This request is not accepted here",
        ],
        ["places"] =
        [
            "BadRequest No folder to protect was specified",
            "Refused That folder is already protected",
            "Refused Windows and Program Files (and anything inside them) can't be protected",
            "Done Decoys placed. Now watching the folder",
            "Refused You can protect up to 2 folders",
            "BadRequest No folder to remove was specified",
            "Refused That folder is not a protected folder",
            "Done Removed 21 decoy items and removed the folder from the list.",
        ],
        ["leftovers"] =
        [
            "Incomplete Removed 271 decoy items and removed the folder from the list. However, 2 items were left because they differ from the record or couldn't be deleted (e.g. 1000c000\\1000c000.docx, 1000c000). Nothing else was touched.",
            "Done Removed the folder from the list. The decoys were not removed because there is no record of them.",
            "Done Removed the folder from the list. The decoys were not removed because their record can't be read.",
            "Done Removed the folder from the list. The decoys were not removed because their record belongs to another folder.",
            "Done Removed the folder from the list. The decoys were not removed because the folder can't be found (their record was kept).",
        ],
        ["refusals"] =
        [
            "NotFullPath Enter the full folder path, starting with the drive letter (network locations can't be used)",
            "ShortName Short names (like ~1) can't be used. Use the normal name",
            "DriveRoot The top level of this drive can't be protected (only the top level of an internal NTFS drive can)",
            "SystemFolder Windows and Program Files (and anything inside them) can't be protected",
            "SharedRoot ProgramData itself can't be protected. Choose an app's own folder inside it",
            "UserProfileRoot A user folder itself (C:\\Users and the folders directly in it) can't be protected. Choose a folder inside it",
            "OwnFolder CC Canary's own folder (and anything inside it) can't be protected",
            "NotFound That folder can't be found",
            "ReparsePoint A link folder (such as a junction) can't be protected. Choose the real folder",
            "NotNtfs Only folders on an internal NTFS drive can be protected",
            "DecoyFolder Another protected folder's decoy folder (or anything inside it) can't be protected",
        ],
        ["terminate"] =
        [
            "Done There were no processes to end.",
            "Refused You can't remove this folder now. Clean up after the detection first (while on alert, only folders that failed the check can be removed)",
            "Incomplete 1 process has been handled. 1 detection needs acknowledgment because the process that touched the decoy has not been identified. The decoys can't be placed again until you choose \"Continue despite the remaining risk\".",
            "Incomplete 1 detection needs acknowledgment because the process that touched the decoy has not been identified. The decoys can't be placed again until you choose \"Continue despite the remaining risk\".",
            "BadRequest The detection number and the version you reviewed are required",
            "Refused There is no detection with that number (it is already finished, or the number is wrong)",
            "Refused The reasons or the process list of this detection changed after you reviewed it. Review it again, then retry",
            "Done Acknowledged detection 1. Run \"End process\" or \"Unfreeze\" to see whether the decoys can be placed again",
            "Refused That detection is already acknowledged",
            "Done Checked 1 protected folder again.",
        ],
        ["unfreeze"] =
        [
            "Done There were no processes to unfreeze.",
            "Refused You can't remove this folder now. Clean up after the detection first (while on alert, only folders that failed the check can be removed)",
            "Incomplete 1 process has been handled. 1 detection needs acknowledgment because the process that touched the decoy has not been identified. The decoys can't be placed again until you choose \"Continue despite the remaining risk\".",
            "Incomplete 1 detection needs acknowledgment because the process that touched the decoy has not been identified. The decoys can't be placed again until you choose \"Continue despite the remaining risk\".",
            "BadRequest The detection number and the version you reviewed are required",
            "Refused There is no detection with that number (it is already finished, or the number is wrong)",
            "Refused The reasons or the process list of this detection changed after you reviewed it. Review it again, then retry",
            "Done Acknowledged detection 1. Run \"End process\" or \"Unfreeze\" to see whether the decoys can be placed again",
            "Refused That detection is already acknowledged",
            "Done Checked 1 protected folder again.",
        ],
    };

    // the same as before this stage (compared against the sources as they were)
    private static readonly Dictionary<string, string[]> InJapanese = new()
    {
        ["password"] =
        [
            "PasswordNotSet パスワードがまだ決まっていません。先に決めてください",
            "BadRequest パスワードは 1 文字以上にしてください",
            "BadRequest パスワードが長すぎます",
            "Done パスワードを決めました",
            "WrongPassword パスワードが違います",
            "WrongPassword パスワードが違います",
            "WrongPassword パスワードが違います",
            "WrongPassword パスワードが違います",
            "WrongPassword パスワードが違います。続けて違えたので 60 秒待たせます",
            "Locked 続けて違えたので、あと 60 秒待ってください",
        ],
        ["settings"] =
        [
            "Done 照合の時間の幅と期限を読みました",
            "Done 変えました。前の幅 2000 ミリ秒、後の幅 100 ミリ秒、期限 3000 ミリ秒。次に囮が鳴った時から効きます",
            "Done 既定に戻しました。前の幅 2000 ミリ秒、後の幅 100 ミリ秒、期限 3000 ミリ秒。次に囮が鳴った時から効きます",
            "BadRequest 前の幅と後の幅と期限の全部を指定してください",
            "BadRequest 前の幅は 100〜10000 ミリ秒（指定: -1） の整数で指定してください",
            "Failed 設定を保存できませんでした。今の値のままです",
            "BadRequest この口で受けない要求です",
        ],
        ["places"] =
        [
            "BadRequest 守るフォルダが指定されていません",
            "Refused そのフォルダは、もう守る場所に入っています",
            "Refused Windows と Program Files（とその中）は守る場所にできません",
            "Done 囮を置いて、見張りを始めました",
            "Refused 守る場所は 2 か所までです",
            "BadRequest 外すフォルダが指定されていません",
            "Refused そのフォルダは、守る場所に入っていません",
            "Done 囮の項目を 21 個片付けて、場所を一覧から外しました",
        ],
        ["leftovers"] =
        [
            "Incomplete 囮の項目を 271 個片付けて、場所を一覧から外しました。ただし 2 個は控えと違うか消せなかったので残しています（例: 1000c000\\1000c000.docx、1000c000）。ほかの物には触っていません",
            "Done 場所を一覧から外しました。囮の控えが無いので、囮は片付けていません",
            "Done 場所を一覧から外しました。囮の控えが読めないので、囮は片付けていません",
            "Done 場所を一覧から外しました。囮の控えが別の場所の物なので、囮は片付けていません",
            "Done 場所を一覧から外しました。場所が見つからないので、囮は片付けていません（控えは残しました）",
        ],
        ["refusals"] =
        [
            "NotFullPath フォルダの場所をドライブの文字から全部書いてください（ネットワークの場所は使えません）",
            "ShortName 短い名前（~1 のような名前）は使えません。ふつうの名前で指定してください",
            "DriveRoot このドライブの直下は守れません（NTFS の内蔵ドライブの直下だけ守れます）",
            "SystemFolder Windows と Program Files（とその中）は守る場所にできません",
            "SharedRoot ProgramData そのものは守る場所にできません。アプリごとのフォルダを選んでください",
            "UserProfileRoot ユーザーのフォルダそのもの（C:\\Users とその直下）は守る場所にできません。中のフォルダを選んでください",
            "OwnFolder CC Canary 自身の置き場（とその中）は守る場所にできません",
            "NotFound そのフォルダは見つかりません",
            "ReparsePoint リンク（ジャンクションなど）のフォルダは守る場所にできません。実体のフォルダを選んでください",
            "NotNtfs NTFS の内蔵ドライブのフォルダだけ守れます",
            "DecoyFolder ほかの守る場所の囮のフォルダ（とその中）は守る場所にできません",
        ],
        ["terminate"] =
        [
            "Done 終了するプロセスはありませんでした。",
            "Refused 今は、この場所を外せません（検知の後の片付けが先です。警戒中は、点検に落ちた場所だけ外せます）",
            "Incomplete 1 件のプロセスが済みました。1 件の検知は、囮に触ったプロセスが分かっていないため、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）",
            "Incomplete 1 件の検知は、囮に触ったプロセスが分かっていないため、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）",
            "BadRequest 承知する検知の番号と、確かめた時の印が要ります",
            "Refused その番号の検知はありません（もう済んだか、番号が違います）",
            "Refused 確かめた時から、検知の分類か相手の一覧が変わっています。印を確かめ直してから、もう一度",
            "Done 検知 1 の承知を書きました。置き直しに進めるかは、片付けの操作で確かめます",
            "Refused その検知は、もう承知が済んでいます",
            "Done 守る場所 1 か所を点検し直しました",
        ],
        ["unfreeze"] =
        [
            "Done フリーズを解除するプロセスはありませんでした。",
            "Refused 今は、この場所を外せません（検知の後の片付けが先です。警戒中は、点検に落ちた場所だけ外せます）",
            "Incomplete 1 件のプロセスが済みました。1 件の検知は、囮に触ったプロセスが分かっていないため、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）",
            "Incomplete 1 件の検知は、囮に触ったプロセスが分かっていないため、「残る危険を承知で進める」が済むまで、置き直しに進めません（理由: 承知が要る）",
            "BadRequest 承知する検知の番号と、確かめた時の印が要ります",
            "Refused その番号の検知はありません（もう済んだか、番号が違います）",
            "Refused 確かめた時から、検知の分類か相手の一覧が変わっています。印を確かめ直してから、もう一度",
            "Done 検知 1 の承知を書きました。置き直しに進めるかは、片付けの操作で確かめます",
            "Refused その検知は、もう承知が済んでいます",
            "Done 守る場所 1 か所を点検し直しました",
        ],
    };

    [Theory]
    [InlineData("password")]
    [InlineData("settings")]
    [InlineData("places")]
    [InlineData("leftovers")]
    [InlineData("refusals")]
    [InlineData("terminate")]
    [InlineData("unfreeze")]
    public async Task Each_reply_is_in_the_language_of_its_request(string what)
    {
        // side by side: neither run may pick up the other's language
        var en = Task.Run(() => Run(what, "en"));
        var ja = Task.Run(() => Run(what, "ja"));
        Assert.Equal(English[what], await en);
        Assert.Equal(InJapanese[what], await ja);
        // the only Japanese left could be a person's file or process name; none is used here
        Assert.DoesNotContain(await en, s => s.Any(Japanese));
    }

    // Which of "ended" and "unfrozen" is said: the two must never change places.
    [Theory]
    [InlineData(ResolveAction.Terminate, "Ended 1 process.", "Ended 2 processes.", "Could not confirm that 1 process ended. Cleanup has not continued.",
        "1 process has been handled (it was already gone or confirmed ended).", "2 processes have been handled (including those confirmed ended and those already gone).", "There were no processes to end.")]
    [InlineData(ResolveAction.Unfreeze, "Unfroze 1 process.", "Unfroze 2 processes.", "Could not confirm that 1 process was unfrozen. Cleanup has not continued.",
        "1 process has been handled (it was already gone or confirmed unfrozen).", "2 processes have been handled (including those confirmed unfrozen and those already gone).", "There were no processes to unfreeze.")]
    public void A_settlement_says_what_was_done_in_English(ResolveAction action, string one, string two, string unconfirmed, string oneGone, string twoGone, string nothing)
    {
        using var _ = CcCanary.Core.Language.Words.Use(CcCanary.Core.Language.UiLanguage.English);
        string Said(int resolved = 0, int remaining = 0, int places = 0, bool busy = false, int gone = 0, int left = 0, int unstoppable = 0, bool rang = false, IReadOnlyList<DetectionAckInfo>? ack = null) =>
            AdminCommands.SettleResponse(new ResolveReport(action, resolved, remaining, places, busy, gone, ack, LeftRunning: left, UnstoppableCount: unstoppable, RangDuring: rang), action).Message;

        Assert.Equal(one, Said(resolved: 1));
        Assert.Equal(two, Said(resolved: 2));
        Assert.Equal(unconfirmed, Said(remaining: 1));
        Assert.Equal(oneGone, Said(resolved: 1, gone: 1));
        Assert.Equal(twoGone, Said(resolved: 2, gone: 1));
        Assert.Equal(nothing, Said());
        Assert.Equal("Continued without freezing 2 processes.", Said(left: 2));
        Assert.Equal(one + " Also continued without freezing 1 other process.", Said(resolved: 1, left: 1));
        Assert.Equal("CC Canary can't freeze 2 processes, and can't confirm that they are gone. Cleanup has not continued.", Said(remaining: 2, unstoppable: 2));
        Assert.Equal(one + " Checked 1 protected folder again. A new detection arrived meanwhile and is being checked. Check the status, then try again.", Said(resolved: 1, places: 1, rang: true));
        Assert.Equal("Cleanup can't continue yet (a process is not yet handled, or a detection is still being checked). Wait a moment, then try again.", Said(busy: true));
        Assert.Equal("Checked 2 protected folders again. Cleanup stopped for some folders (a process is not yet handled, or a detection is still being checked). Check the status, then try again. Also, 1 detection needs acknowledgment because some notifications were missed. The decoys can't be placed again until you choose \"Continue despite the remaining risk\".",
            Said(places: 2, busy: true, ack: [new(1, "m", "見えていない通知がある", 1)]));
    }

    // Every shape a settlement can report: whole sentences with one space between them, and no Japanese.
    [Theory]
    [InlineData(ResolveAction.Terminate)]
    [InlineData(ResolveAction.Unfreeze)]
    public void Every_settlement_answer_reads_as_sentences_in_English(ResolveAction action)
    {
        using var _ = CcCanary.Core.Language.Words.Use(CcCanary.Core.Language.UiLanguage.English);
        // the reasons are marks of the wire: they stay Japanese in the list and are said in English in the message
        var acks = new IReadOnlyList<DetectionAckInfo>?[] { null, [new(1, "m", "主が分からない", 1)], [new(1, "m", "主が終わっていて元も分からない、見えていない通知がある", 1), new(2, "n", "止めきれなかった相手が居る", 0, 3)] };
        foreach (bool refused in new[] { false, true })
        foreach (int resolved in new[] { 0, 1, 2 })
        foreach (int remaining in new[] { 0, 1, 3 })
        foreach (int places in new[] { 0, 1, 2 })
        foreach (var (busy, only) in new[] { (false, false), (true, false), (true, true) })
        foreach (int gone in new[] { 0, 1 })
        foreach (var ack in acks)
        foreach (int left in new[] { 0, 1, 2 })
        foreach (bool rang in new[] { false, true })
        foreach (int unstoppable in new[] { 0, 1 })
        {
            var rep = new ResolveReport(action, resolved, remaining, places, busy, gone, ack, only, LeftRunning: left, UnstoppableCount: unstoppable, RangDuring: rang,
                NotShown: refused ? [] : null);
            string said = AdminCommands.SettleResponse(rep, action).Message;
            Assert.False(said.Length == 0 || said.Any(Japanese) || said.Contains("  ") || said.Contains("..") || said != said.Trim(), rep + " -> " + said);
            Assert.DoesNotMatch(@"[a-z)""]\.[A-Za-z]", said);   // no sentence run into the next
            Assert.DoesNotMatch(@"[a-z)""] (The|Check|Cleanup|Also|Continued|Wait|A new) ", said);   // no period left out between sentences
        }
    }
}
