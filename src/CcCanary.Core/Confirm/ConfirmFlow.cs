using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Settings;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Confirm;

public enum ConfirmMode { Terminate, Unfreeze, SetPassword, AddPlace, RemovePlace, SetAttribution, ResetAttribution, Acknowledge, Check }

/// <param name="Mode">Null: the person chooses on the console.</param>
/// <param name="Place">AddPlace / RemovePlace: the folder (the word is followed by it on the command line).</param>
/// <param name="SkipElevationCheck">Development only: lets the exe run without being elevated (the design wants it elevated; the check itself is in the exe's Program).</param>
/// <param name="Before">SetAttribution: milliseconds before the ring (checked against the allowed range when the command line is read).</param>
/// <param name="After">SetAttribution: milliseconds after the ring.</param>
/// <param name="Deadline">SetAttribution: milliseconds the response waits for the record to catch up (the deadline).</param>
public sealed record ConfirmOptions(ConfirmMode? Mode, string PipeName, bool SkipElevationCheck, string? Error, string? Place = null, int? Before = null, int? After = null, int? Deadline = null);

/// <summary>What a question read with ReadFreshLine is: the three things to do, or go on / stop.</summary>
public enum FreshKind { Menu, YesNo }

/// <param name="Kind">How a screen asks it, said here so that nothing has to be read out of the words.</param>
/// <param name="Text">The question itself.</param>
/// <param name="Keys">What follows it on the black window (which keys answer); a window has buttons instead.</param>
public sealed record FreshQuestion(FreshKind Kind, string Text, string Keys = "")
{
    public string Prompt => Text + Keys;
}

/// <summary>The console the flow talks to. The real one reads a password without echo; a test supplies its own.</summary>
public interface IConfirmConsole
{
    void WriteLine(string text);
    string? ReadLine(string prompt);
    /// <summary>B63-2: an answer typed after the question was shown. The real console throws away what was typed before (a "y" typed ahead would say yes to a list nobody has read).</summary>
    string? ReadFreshLine(string prompt) => ReadLine(prompt);
    /// <summary>What the flow calls. A console on the keyboard shows the question with its keys.</summary>
    string? ReadFreshLine(FreshQuestion question) => ReadFreshLine(question.Prompt);
    /// <summary>A password: typed without echo. Never taken from the command line.</summary>
    string? ReadSecret(string prompt);
    /// <summary>1.5.1: the password that does a named thing (a window names its button after it).</summary>
    string? ReadSecret(string prompt, string action) => ReadSecret(prompt);
}

/// <summary>
/// What the small confirmation exe does (design doc "パスワード": the password is typed only in this exe's window and goes to the service, which checks it).
/// The command line says only WHAT to do (end / unfreeze / set the password), never the password: an argument is not an action.
/// Exit codes: 0 done, 1 refused or not completely done, 2 the service is not reachable, 3 the command line is not understood, 4 not elevated (set by the exe), 5 (only "状態") an opponent is still held, 6 there was nothing to do (end / unfreeze).
/// </summary>
public static class ConfirmFlow
{
    public const string SetAttributionWord = "照合の幅を変える";   // followed by the two widths and the deadline in milliseconds: before, after, deadline
    public const string ResetAttributionWord = "照合の幅を戻す";
    public const string AcknowledgeWord = "残る危険を承知で進める";
    /// <summary>For the installer (tools/install/installer-steps.ps1): stopping the service while an opponent is frozen would leave it frozen with no way back (the service keeps the list only in memory). Asks nothing and changes nothing.</summary>
    public const string CheckWord = "状態";
    public const int HeldExitCode = 5;
    /// <summary>1.5.1: end / unfreeze found nothing to do (or the person stopped before anything was done): not to be shown as "done".</summary>
    public const int NothingExitCode = 6;
    public static string NothingWords => Words.T("フリーズ中のプロセスはありません。すでに片付いています");
    private static string GoAheadKeys => Words.T("（y・yes・はい = 進める / ほかのキー = 進めない）: ");
    private static string TerminateChangedText => Words.T("このプロセスをすべて終了しますか");
    private static string UnfreezeChangedText => Words.T("このプロセスすべてのフリーズを解除しますか");
    private static string GoOnText => Words.T("このプロセスをフリーズしないまま進めますか");
    public static string TerminateChangedQuestion => TerminateChangedText + GoAheadKeys;
    public static string UnfreezeChangedQuestion => UnfreezeChangedText + GoAheadKeys;
    public static string HeldWords => Words.T("フリーズの対象にした相手がいます。先に、トレイの「検知アラート」で「終了する」か「誤報なのでフリーズを解除する」を選んでください。このまま入れ直したり外したりすると、その相手のフリーズを解除できなくなります。");

    /// <summary>B47: how many times one detection is asked again after its mark changed under the person (PROVISIONAL: see the plan's number table; look again when a record of the mark changing over and over comes from a real machine).</summary>
    public const int MaxReask = 2;
    /// <summary>B47: a safety stop for the whole acknowledgement loop of one run (PROVISIONAL).</summary>
    public const int MaxAckSteps = 30;

    /// <summary>B63-2: how many lists of opponents that cannot be stopped are asked about in one run (PROVISIONAL, the same number as MaxAckSteps).</summary>
    public const int MaxListAsks = 30;

    public static string UnstoppableHead => Words.T("次のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません");
    public static string UnstoppableTail => Words.T("進めると、このプロセスをそのままにして片付けを続けます。");
    public static string GoOnQuestion => GoOnText + GoAheadKeys;
    public static string CannotDiscardWords => Words.T("先に打たれた入力を捨てられないので、答えを受け取れません。");
    public static string ListChangedWords => Words.T("一覧が変わったか、続きがあります。");
    public static string GoOnDeclinedWords => Words.T("フリーズしないまま進めると答えていないプロセスがあるので、置き直しに進めません。");
    public static string TooManyListsWords => Words.T("一覧の確かめが続きすぎました。ここで止めます。上の返事で済んだと出た分は、済んだままです。もう一度同じ操作をすると、残りから続けられます。");

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);   // a termination may take several seconds per job; PROVISIONAL

    public static ConfirmOptions Parse(string[] args)
    {
        ConfirmMode? mode = null;
        string pipe = AdminProtocol.DefaultPipeName;
        bool skip = false;
        string? place = null;
        int? before = null, after = null, deadline = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--pipe-name" && i + 1 < args.Length) { pipe = args[++i]; continue; }
            if (a == "--no-elevation-check") { skip = true; continue; }
            ConfirmMode? m = a.ToLowerInvariant() switch
            {
                "終了" or "terminate" => ConfirmMode.Terminate,
                "解凍" or "unfreeze" => ConfirmMode.Unfreeze,
                "パスワード" or "set-password" => ConfirmMode.SetPassword,
                "場所を足す" or "add-place" => ConfirmMode.AddPlace,
                "場所を外す" or "remove-place" => ConfirmMode.RemovePlace,
                "照合の幅を変える" or "set-attribution" => ConfirmMode.SetAttribution,
                "照合の幅を戻す" or "reset-attribution" => ConfirmMode.ResetAttribution,
                "残る危険を承知で進める" or "acknowledge" => ConfirmMode.Acknowledge,
                CheckWord or "check" => ConfirmMode.Check,
                _ => null,
            };
            if (m is null || mode is not null) return new ConfirmOptions(null, pipe, skip, Words.T("分からない指定です: {0}{1}", a,
                Words.T("（終了 / 解凍 / パスワード / 場所を足す <フォルダ> / 場所を外す <フォルダ> / 照合の幅を変える <前の幅> <後の幅> <期限> / 照合の幅を戻す / 残る危険を承知で進める）")));
            mode = m;
            if (m is ConfirmMode.AddPlace or ConfirmMode.RemovePlace)
            {
                // the folder is the next word, and only there (a folder is data, never a command)
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return new ConfirmOptions(null, pipe, skip, Words.T("{0} の後に、フォルダを書いてください", Named(m.Value, a)));
                place = args[++i];
            }
            if (m == ConfirmMode.SetAttribution)
            {
                // the two widths and the deadline are the next three words, whole numbers of milliseconds (a number is data, never a command)
                if (i + 3 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || args[i + 2].StartsWith("--", StringComparison.Ordinal) || args[i + 3].StartsWith("--", StringComparison.Ordinal))
                    return new ConfirmOptions(null, pipe, skip, Words.T("{0} の後に、前の幅と後の幅と期限（ミリ秒）を書いてください", Named(m.Value, a)));
                var (b, af, dl, problem) = AttributionSettingsViewModel.ReadInput(args[i + 1], args[i + 2], args[i + 3]);
                i += 3;
                if (problem is not null) return new ConfirmOptions(null, pipe, skip, problem);
                before = b; after = af; deadline = dl;
            }
        }
        return new ConfirmOptions(mode, pipe, skip, null, place, before, after, deadline);
    }

    // The word a usage error points at: as typed; in English the English word of the same mode.
    private static string Named(ConfirmMode mode, string typed) => Words.Current != UiLanguage.English ? typed : mode switch
    {
        ConfirmMode.AddPlace => "add-place",
        ConfirmMode.RemovePlace => "remove-place",
        _ => "set-attribution",
    };

    private static async Task<int> RunCheckAsync(string statusPipe, IConfirmConsole console, CancellationToken ct)
    {
        var r = await StatusPipeClient.ReadStatusAsync(statusPipe, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (!r.IsOk) { console.WriteLine(Words.T("サービスから状態を読めません。")); return 2; }
        // Everyone without an answer, also the ones shown as "not confirmed frozen" (the job may hold them all the same). Confirming (S4): someone may be about to be frozen.
        bool held = r.Response!.Stopped?.Any(p => !p.IsSettled) == true || r.Response.StoppedTotals?.Open > 0 || r.Response.Condition == State.ServiceCondition.Confirming;
        console.WriteLine(held ? HeldWords : Words.T("フリーズの対象にした相手はいません。"));
        return held ? HeldExitCode : 0;
    }

    /// <param name="readElevation">B57: what to say at the head of the password flow (the exe passes ElevationCheck.ReadCurrent; null = say nothing).</param>
    /// <param name="statusPipe">Tests only: the status pipe "状態" reads (null = the product's).</param>
    public static async Task<int> RunAsync(ConfirmOptions o, IConfirmConsole console, CancellationToken ct = default, Func<ElevationVerdict>? readElevation = null, string? statusPipe = null)
    {
        if (o.Error is not null) { console.WriteLine(o.Error); return 3; }
        var mode = o.Mode;
        if (mode is null)
        {
            console.WriteLine(Words.T("検知の後の片付けをどうしますか（フリーズの対象にしたプロセスと、承知が要る検知）。"));   // B47: option 3 is needed also when no opponent was confirmed frozen
            console.WriteLine(Words.T("  1 = 終了する"));
            console.WriteLine(Words.T("  2 = 誤報なのでフリーズを解除する"));
            console.WriteLine(Words.T("  3 = 残る危険を承知で進める（承知が要る検知を見て、承知するか選ぶ）"));
            mode = console.ReadFreshLine(new FreshQuestion(FreshKind.Menu, Words.T("番号（ほかのキーでやめる）: ")))?.Trim() switch   // B68: a number typed before the menu was shown is not an answer to it
            {
                "1" => ConfirmMode.Terminate,
                "2" => ConfirmMode.Unfreeze,
                "3" => ConfirmMode.Acknowledge,
                _ => null,
            };
            if (mode is null) { console.WriteLine(Words.T("何もしませんでした。")); return 1; }
        }

        if (mode.Value == ConfirmMode.Check) return await RunCheckAsync(statusPipe ?? IpcProtocol.DefaultPipeName, console, ct).ConfigureAwait(false);
        if (mode.Value == ConfirmMode.Acknowledge) return await RunAcknowledgeAsync(o, console, ct).ConfigureAwait(false);

        AdminRequest req;
        string? settlePassword = null;   // B47: kept in this run's memory only, to answer an acknowledgement wait in the same window
        switch (mode.Value)
        {
            case ConfirmMode.Terminate:
            case ConfirmMode.Unfreeze:
            {
                bool end = mode == ConfirmMode.Terminate;
                // 1.5.1: who it is done to is shown before the password is asked (another admin pipe, in tests, does not belong to the installed service)
                string? from = statusPipe ?? (o.PipeName == AdminProtocol.DefaultPipeName ? IpcProtocol.DefaultPipeName : null);
                var status = from is null ? null : await StatusPipeClient.ReadStatusAsync(from, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false) is { IsOk: true } read ? read.Response : null;
                IReadOnlyList<ShownParty>? shown = null;
                if (status is null)
                    console.WriteLine(end
                        ? Words.T("対象のプロセスの一覧は読めませんでした。進めると、フリーズの対象にしたプロセスの全部を終了します。")
                        : Words.T("対象のプロセスの一覧は読めませんでした。進めると、フリーズの対象にしたプロセスの全部のフリーズを解除します。"));
                else
                {
                    if (DetectionFactsReader.IsOver(status)) { console.WriteLine(NothingWords); return NothingExitCode; }
                    var rows = (status.Stopped ?? []).Where(p => !p.IsSettled).DistinctBy(p => (p.Pid, p.StartedAt)).ToList();
                    int more = status.StoppedTotals is { Omitted: > 0 } t ? Math.Max(0, t.Open - rows.Count) : 0;   // only those not yet settled (StatusFit counts each process once): the rows left out may all be settled ones
                    if (rows.Count == 0 && more == 0)
                        console.WriteLine(end ? Words.T("終了するプロセスはありません。囮を置き直します。") : Words.T("フリーズを解除するプロセスはありません。囮を置き直します。"));
                    else
                    {
                        console.WriteLine(NextHead(end));
                        foreach (var p in rows)
                        {
                            string line = PartyLine(p.Name, p.Pid, p.StartedAt);
                            console.WriteLine(!end && p.TerminateOnly ? Words.T("{0}　サービスが再起動したため、フリーズの解除はできません（終了はできます）", line) : line);
                        }
                        if (more > 0) console.WriteLine(MoreNotShown(more));
                    }
                    if (more == 0) shown = rows.Select(p => new ShownParty(p.Pid, p.StartedAt)).ToList();
                }
                console.WriteLine(Words.T("続けるにはパスワードを入れてください。"));
                var pw = console.ReadSecret(PasswordPrompt, end ? Words.T("終了する") : Words.T("フリーズを解除する"));
                if (string.IsNullOrEmpty(pw)) { console.WriteLine(Words.T("パスワードが空です。何もしませんでした。")); return 1; }
                req = new AdminRequest(end ? AdminProtocol.TerminateKind : AdminProtocol.UnfreezeKind, pw, Shown: shown);
                settlePassword = pw;
                break;
            }
            case ConfirmMode.AddPlace:
            case ConfirmMode.RemovePlace:
            {
                if (string.IsNullOrWhiteSpace(o.Place)) { console.WriteLine(Words.T("フォルダが指定されていません。何もしませんでした。")); return 3; }
                bool add = mode == ConfirmMode.AddPlace;
                console.WriteLine(add
                    ? Words.T("守る場所に足します: {0}（囮を置いて見張りを始めます）。続けるにはパスワードを入れてください。", o.Place)
                    : Words.T("守る場所から外します: {0}（控えと一致した、CC Canary の囮だけを片付けます。ほかのファイルには触りません）。続けるにはパスワードを入れてください。", o.Place));
                var pw = console.ReadSecret(PasswordPrompt);
                if (string.IsNullOrEmpty(pw)) { console.WriteLine(Words.T("パスワードが空です。何もしませんでした。")); return 1; }
                req = new AdminRequest(add ? AdminProtocol.AddPlaceKind : AdminProtocol.RemovePlaceKind, pw, Place: o.Place);
                break;
            }
            case ConfirmMode.SetAttribution:
            {
                // a command line built by hand may carry nothing or a value out of range: refuse here as well, before a password is asked
                if (AttributionSettings.Problem(o.Before, o.After, o.Deadline) is { } problem) { console.WriteLine(Words.T("{0}。何もしませんでした。", problem)); return 3; }
                console.WriteLine(Words.T("照合の時間の幅を変えます: {0}。次に囮が鳴った時から効きます。続けるにはパスワードを入れてください。", AttributionSettingsWording.Values(new AttributionSettings(o.Before!.Value, o.After!.Value, o.Deadline!.Value))));
                var pw = console.ReadSecret(PasswordPrompt);
                if (string.IsNullOrEmpty(pw)) { console.WriteLine(Words.T("パスワードが空です。何もしませんでした。")); return 1; }
                req = new AdminRequest(AdminProtocol.SetAttributionSettingsKind, pw, WindowBeforeMs: o.Before, WindowAfterMs: o.After, DeadlineMs: o.Deadline);
                break;
            }
            case ConfirmMode.ResetAttribution:
            {
                console.WriteLine(Words.T("照合の時間の幅を既定に戻します（{0}）。続けるにはパスワードを入れてください。", AttributionSettingsWording.DefaultLine));
                var pw = console.ReadSecret(PasswordPrompt);
                if (string.IsNullOrEmpty(pw)) { console.WriteLine(Words.T("パスワードが空です。何もしませんでした。")); return 1; }
                req = new AdminRequest(AdminProtocol.ResetAttributionSettingsKind, pw);
                break;
            }
            default:
            {
                var verdict = readElevation?.Invoke();
                if (ElevationWording.Headline(verdict) is { } head)
                {
                    console.WriteLine(head);
                    console.WriteLine(ElevationWording.Detail(verdict)!);
                }
                // Only when one is set is the present one asked (on the first time any answer to it would be ignored, and it reads like the box for the new one). Not known = asked, as before.
                string? readFrom = statusPipe ?? (o.PipeName == AdminProtocol.DefaultPipeName ? IpcProtocol.DefaultPipeName : null);   // another admin pipe (tests) does not belong to the installed service
                bool first = readFrom is not null && await StatusPipeClient.ReadStatusAsync(readFrom, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false) is { IsOk: true, Response.PasswordSet: false };
                console.WriteLine(first ? Words.T("はじめのパスワードを決めます。終了する・フリーズを解除する・場所を足す時に使います。")
                    : Words.T("パスワードを変えます（まだ決めていない時は、今のパスワードは空のまま Enter）。"));
                var old = first ? null : console.ReadSecret(Words.T("今のパスワード: "));
                var n1 = console.ReadSecret(first ? Words.T("決めるパスワード: ") : Words.T("新しいパスワード: "));
                var n2 = console.ReadSecret(first ? Words.T("決めるパスワード（もう一度）: ") : Words.T("新しいパスワード（もう一度）: "));
                if (string.IsNullOrEmpty(n1) || n1 != n2) { console.WriteLine(Words.T("パスワードが空か、2 回が一致しません。何もしませんでした。")); return 1; }
                req = new AdminRequest(AdminProtocol.SetPasswordKind, string.IsNullOrEmpty(old) ? null : old, n1);
                break;
            }
        }

        if (settlePassword is not null)
        {
            var asks = new Count();
            var (answer, exit, sent) = await SendSettlementAsync(o, console, req, asks, first: true, ct).ConfigureAwait(false);
            if (answer is null) return exit;
            SaySettlement(console, sent, answer);
            if (answer is { Result: AdminResult.Done, Idle: true }) return NothingExitCode;
            return await FollowSettlementAsync(o, console, sent, answer, settlePassword, asks, ct).ConfigureAwait(false);
        }

        var (res, code) = await CallAsync(o, console, req, ct).ConfigureAwait(false);
        if (res is null) return code;
        console.WriteLine(mode is ConfirmMode.SetAttribution or ConfirmMode.ResetAttribution ? AttributionReply.Line(res) : res.Message);
        return res.Result == AdminResult.Done ? 0 : 1;
    }

    private sealed class Count { public int Value; }

    private static string PartyLine(string name, int pid, DateTimeOffset startedAt) =>
        Words.T("  {0}（PID {1}、{2} 開始）", SafeText.Clean(DetectionViewModel.PartyName(name)), pid, startedAt.ToLocalTime().ToString("M/d HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));

    private static string PasswordPrompt => Words.T("パスワード: ");
    private static string NextHead(bool end) => end ? Words.T("次のプロセスを終了します") : Words.T("次のプロセスのフリーズを解除します");
    private static string MoreNotShown(int more) => Words.T("  ほか {0} 件（ここに出していない物も対象です）", more);

    /// <summary>1.5.1: one line for each opponent the service says it dealt with (nothing for an older service: its words alone), then the service's words.</summary>
    private static void SaySettlement(IConfirmConsole console, AdminRequest req, AdminResponse res)
    {
        bool end = req.Kind == AdminProtocol.TerminateKind;
        foreach (var p in res.Settled ?? [])
        {
            string line = PartyLine(p.Name, p.Pid, p.StartedAt);
            console.WriteLine(p.How switch
            {
                SettledHow.Terminated => Words.T("{0}を終了しました", line),
                SettledHow.Unfrozen => Words.T("{0}のフリーズを解除しました", line),
                SettledHow.Gone => Words.T("{0}は、もう居ませんでした", line),
                SettledHow.LeftRunning => Words.T("{0}は、フリーズしないまま進めました", line),
                _ => end ? Words.T("{0}の終了を確かめられませんでした", line) : Words.T("{0}のフリーズの解除を確かめられませんでした", line),
            });
        }
        if (res.SettledMore > 0) console.WriteLine(Words.T("  ほか {0} 件", res.SettledMore));
        console.WriteLine(res.Message);
    }

    /// <summary>
    /// 1.5.1: sends an end / an unfreeze. When the service refuses it because there are opponents the person was not shown, the list as it is now is shown and asked about; on yes the same request
    /// goes again with that list (the password is not asked again). The request returned is the one that was answered. A null answer: the words are said and Code is the exit code.
    /// </summary>
    private static async Task<(AdminResponse? Res, int Code, AdminRequest Sent)> SendSettlementAsync(ConfirmOptions o, IConfirmConsole console, AdminRequest req, Count asks, bool first, CancellationToken ct)
    {
        while (true)
        {
            var (res, code) = await CallAsync(o, console, req, ct).ConfigureAwait(false);
            if (res is null) return (null, code, req);
            if (res.Result != AdminResult.Refused || res.Current is not { Count: > 0 } now) return (res, code, req);
            bool end = req.Kind == AdminProtocol.TerminateKind;
            console.WriteLine(res.Message);
            if (asks.Value++ >= MaxListAsks) { console.WriteLine(TooManyListsWords); return (null, 1, req); }
            console.WriteLine(NextHead(end));
            foreach (var p in now) console.WriteLine(PartyLine(p.Name, p.Pid, p.StartedAt));
            if (res.CurrentMore > 0) console.WriteLine(MoreNotShown(res.CurrentMore));
            if (!IsYes(console.ReadFreshLine(new FreshQuestion(FreshKind.YesNo, end ? TerminateChangedText : UnfreezeChangedText, GoAheadKeys))))
            {
                console.WriteLine(end ? Words.T("ここでは終了していません。") : Words.T("ここではフリーズを解除していません。"));
                return (null, first ? NothingExitCode : 1, req);
            }
            req = req with { Shown = res.CurrentMore > 0 ? null : now.Select(p => new ShownParty(p.Pid, p.StartedAt)).ToList() };
        }
    }

    /// <summary>
    /// What follows the answer to an end or an unfreeze (its words are already said). Only the NEWEST answer decides what comes next:
    /// done; a detection that waits for the acknowledgement (B47: asked once in a run, before any list, then the same request without a mark);
    /// a list of opponents that cannot be stopped (B63-2: shown and asked; on yes the same request with the mark of that very list); anything else ends here.
    /// </summary>
    private static async Task<int> FollowSettlementAsync(ConfirmOptions o, IConfirmConsole console, AdminRequest first, AdminResponse res, string password, Count asks, CancellationToken ct)
    {
        bool ackAsked = false;
        int lists = 0;
        while (res.Result == AdminResult.Incomplete)
        {
            AdminRequest next;
            if (res.Detections is { Count: > 0 } waiting)
            {
                if (ackAsked) break;   // once: an answer that still waits does not start another loop (also when it carries a list)
                ackAsked = true;
                console.WriteLine(Words.T("置き直しに進む前に、承知が要る検知があります。"));
                var outcome = await AckLoopAsync(o, console, waiting, password, ct).ConfigureAwait(false);
                if (outcome.Kind == AckOutcomeKind.Declined) { console.WriteLine(Words.T("承知が済むまで置き直しに進めません。")); return 1; }
                if (outcome.Kind != AckOutcomeKind.AllAcked) return outcome.ExitCode;
                console.WriteLine(Words.T("承知が済みました。もう一度、同じ操作を送ります。"));
                next = first;
            }
            else if (res.Unstoppable is { Count: > 0 } list && !string.IsNullOrEmpty(res.UnstoppableMark))
            {
                if (lists >= MaxListAsks) { console.WriteLine(TooManyListsWords); return 1; }
                if (lists++ > 0) console.WriteLine(ListChangedWords);
                console.WriteLine(Words.T("{0}（全部で {1} 件）。", UnstoppableHead, res.UnstoppableCount));
                foreach (var p in list) console.WriteLine(UnstoppableLine(p));
                console.WriteLine(UnstoppableTail);
                if (!IsYes(console.ReadFreshLine(new FreshQuestion(FreshKind.YesNo, GoOnText, GoAheadKeys)))) { console.WriteLine(GoOnDeclinedWords); return 1; }
                next = first with { GoOnMark = res.UnstoppableMark };
            }
            else break;

            var (again, code, sent) = await SendSettlementAsync(o, console, next, asks, first: false, ct).ConfigureAwait(false);
            if (again is null) return code;
            SaySettlement(console, sent, again);
            first = sent with { GoOnMark = first.GoOnMark };   // the list the person last saw stays the list of this run
            res = again;
        }
        return res.Result == AdminResult.Done ? 0 : 1;
    }

    /// <summary>B63-2: one opponent of the list. The start time goes to the second (a PID can be used again).</summary>
    internal static string UnstoppableLine(UnstoppableParty p) =>
        Words.T("  {0}（PID {1}、開始 {2}）", DetectionViewModel.PartyName(p.Name), p.Pid, p.StartedAt.ToLocalTime().ToString("M/d HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>B63-2: the question is shown first, then what was typed until now is thrown away, then the answer is read. When it cannot be thrown away there is no answer (null = does not go on).</summary>
    public static string? ReadFresh(string prompt, Action<string> write, Func<bool> discardTyped, Func<string?> readLine, Action<string> say)
    {
        write(prompt);
        if (discardTyped()) return readLine();
        say("");
        say(CannotDiscardWords);
        return null;
    }

    /// <summary>The only answers that go on. Everything else, no input included, does not.</summary>
    private static bool IsYes(string? answer) => answer?.Trim().ToLowerInvariant() is "y" or "yes" or "はい";

    /// <summary>Sends one request. A null response means the call did not get an answer (the words are already said) and Code is the exit code.</summary>
    private static async Task<(AdminResponse? Res, int Code)> CallAsync(ConfirmOptions o, IConfirmConsole console, AdminRequest req, CancellationToken ct)
    {
        // the answer is wanted in this screen's language (every request of the flow leaves here: first, again, acknowledgement)
        req = req with { Lang = Words.Code(Words.Current) };
        var call = await AdminPipeClient.SendAsync(o.PipeName, req, Timeout, ct).ConfigureAwait(false);
        switch (call.Kind)
        {
            case AdminCallKind.NotConnected:
                console.WriteLine(Words.T("CC Canary のサービスに繋がりません（止まっているか、このウィンドウに権限がありません）。"));
                return (null, 2);
            case AdminCallKind.Timeout:
                console.WriteLine(Words.T("サービスが時間内に答えませんでした。状態を確かめてください。"));
                return (null, 1);
            case AdminCallKind.Untrusted:
                console.WriteLine(PipeOwner.UntrustedWords);
                return (null, 2);
            case AdminCallKind.BadReply:
                console.WriteLine(Words.T("サービスの答えが読めませんでした。"));
                return (null, 1);
        }
        return (call.Response!, 0);
    }

    private enum AckOutcomeKind { AllAcked, Declined, Failed }
    private readonly record struct AckOutcome(AckOutcomeKind Kind, int ExitCode = 1);

    /// <summary>
    /// B47 "残る危険を承知で進める" on its own: the password once, the list of detections that wait (read from the service: an Acknowledge with no number is refused as BadRequest and carries the list),
    /// then the same loop as a settlement that stopped for an acknowledgement.
    /// </summary>
    private static async Task<int> RunAcknowledgeAsync(ConfirmOptions o, IConfirmConsole console, CancellationToken ct)
    {
        console.WriteLine(Words.T("承知が要る検知の一覧を見て、承知するかを選びます。承知は、危険（囮に触ったプロセスが分からない・フリーズできなかったプロセスがある、など）が残ったまま進むことを引き受ける操作です。続けるにはパスワードを入れてください。"));
        var pw = console.ReadSecret(PasswordPrompt);
        if (string.IsNullOrEmpty(pw)) { console.WriteLine(Words.T("パスワードが空です。何もしませんでした。")); return 1; }
        var (res, code) = await CallAsync(o, console, new AdminRequest(AdminProtocol.AcknowledgeKind, pw), ct).ConfigureAwait(false);
        if (res is null) return code;
        if (res.Result != AdminResult.BadRequest)
        {
            // the password was not accepted (or the service could not answer): its words, nothing else
            console.WriteLine(res.Message);
            return 1;
        }
        if (res.Detections is not { Count: > 0 } list)
        {
            console.WriteLine(Words.T("承知が要る検知は、今ありません。"));
            return 0;
        }
        var outcome = await AckLoopAsync(o, console, list, pw, ct).ConfigureAwait(false);
        switch (outcome.Kind)
        {
            case AckOutcomeKind.AllAcked:
                console.WriteLine(Words.T("承知が済みました。置き直しに進むには、終了かフリーズ解除の操作をもう一度してください。"));
                return 0;
            case AckOutcomeKind.Declined:
                console.WriteLine(Words.T("承知しなかった検知があります。承知が済むまで置き直しに進めません。"));
                return 1;
            default:
                return outcome.ExitCode;
        }
    }

    /// <summary>
    /// B47: asks about each detection that waits and sends the acknowledgement for the ones the person accepts. The list and its marks are the service's: the mark sent is the mark of the line the person was shown,
    /// and after each answer the list is the one the answer carries (nothing is made or kept here). A refusal because the mark moved shows the new line and asks again (MaxReask times for one detection).
    /// </summary>
    private static async Task<AckOutcome> AckLoopAsync(ConfirmOptions o, IConfirmConsole console, IReadOnlyList<DetectionAckInfo> list, string password, CancellationToken ct)
    {
        console.WriteLine(Words.T("承知が要る検知は {0} 件です。", list.Count));
        foreach (var d in list) console.WriteLine("  " + AckWording.Line(d, advice: false));
        var declined = new HashSet<int>();
        var reasked = new Dictionary<int, int>();
        int steps = 0;
        var cur = list;
        bool repeat = false;   // the line about to be asked is a changed one
        int? again = null;     // B47: the detection refused for a moved mark is asked next, whatever the order of the new list
        while (true)
        {
            var d = (again is { } aid ? cur.FirstOrDefault(x => x.Id == aid) : null) ?? cur.FirstOrDefault(x => !declined.Contains(x.Id));
            again = null;
            if (d is null) break;
            if (++steps > MaxAckSteps)
            {
                console.WriteLine(Words.T("承知の確かめが続きすぎました。ここで止めます。状態を確かめてから、もう一度やり直してください。"));
                return new AckOutcome(AckOutcomeKind.Failed);
            }
            // B47: the line of the very detection asked is said right before the question, every time (a detection that came in a later answer is never asked by its number alone)
            console.WriteLine(repeat ? Words.T("確かめた時から変わっています。新しい内容: {0}", AckWording.Line(d)) : "  " + AckWording.Line(d));
            repeat = false;
            // B68: only what is typed after the question counts (a "y" typed ahead would acknowledge a detection nobody has read).
            var answer = console.ReadFreshLine(new FreshQuestion(FreshKind.YesNo, Words.T("検知 {0} を承知して進めますか", d.Id), Words.T("（y・yes・はい = 承知する / ほかのキー = 承知しない）: ")));
            if (!IsYes(answer)) { declined.Add(d.Id); continue; }

            var (res, code) = await CallAsync(o, console, new AdminRequest(AdminProtocol.AcknowledgeKind, password, DetectionId: d.Id, Mark: d.Mark), ct).ConfigureAwait(false);
            if (res is null) return new AckOutcome(AckOutcomeKind.Failed, code);
            switch (res.Result)
            {
                case AdminResult.Done:
                    console.WriteLine(res.Message);
                    cur = res.Detections ?? [];
                    break;
                case AdminResult.Refused:
                    cur = res.Detections ?? [];
                    var now = cur.FirstOrDefault(x => x.Id == d.Id);
                    if (now is null) { console.WriteLine(res.Message); break; }   // no such detection / already acknowledged: the service's words
                    reasked[d.Id] = reasked.GetValueOrDefault(d.Id) + 1;
                    if (reasked[d.Id] > MaxReask)
                    {
                        console.WriteLine(Words.T("検知 {0} の内容が、確かめるたびに変わっています。ここで止めます。状態を確かめてから、もう一度やり直してください。", d.Id));
                        return new AckOutcome(AckOutcomeKind.Failed);
                    }
                    console.WriteLine(res.Message);
                    repeat = true;
                    again = d.Id;
                    break;
                default:
                    console.WriteLine(res.Message);
                    return new AckOutcome(AckOutcomeKind.Failed);
            }
        }
        return new AckOutcome(declined.Count > 0 ? AckOutcomeKind.Declined : AckOutcomeKind.AllAcked, declined.Count > 0 ? 1 : 0);
    }
}
