using System.Globalization;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Tray;

/// <summary>Every word of the "詳細設定" (detail settings) screen, in one place, so the screen only places them.</summary>
public static class AttributionSettingsWording
{
    public const string WindowTitle = "詳細設定";
    public const string PasswordHeading = "パスワード";
    public const string PasswordWhat = "場所を外す時や、フリーズした相手への答えを決める時に聞くパスワードです。";
    public const string TutorialWhat = "パスワードと守る場所を決める、最初の手順をもう一度開きます。";
    public const string MoreButton = "その他の設定（パスワード・チュートリアル）";
    public const string Heading = "照合の時間の幅と期限";
    public const string What = "囮の錠が鳴った時に、その前後で囮を開いたプロセスを、消しに来た相手として数えます。その時間の幅です。";
    public const string Effect = "後の幅を広げると、同時に来た相手を拾いやすくなりますが、読むだけの相手も「複数」に入りやすくなります。狭めると、その逆です。";
    public const string WhenEffective = "変えた値は、次に囮が鳴った時から効きます。変える時は、パスワードの確認ウィンドウが開きます。";
    public const string BeforeLabel = "前の幅（ミリ秒）";
    public const string AfterLabel = "後の幅（ミリ秒）";
    public const string DeadlineLabel = "期限（ミリ秒）";
    public const string DeadlineWhat = "期限は、錠が鳴ってから、誰が消しに来たかを決めるまで待つ上限です。長くすると、機械が重い時でも相手が決まりやすくなりますが、フリーズはその分遅れます。";
    public const string ChangeButton = "変える";
    public const string ResetButton = "既定に戻す";
    public const string Launched = "確認ウィンドウを開きました。パスワードを入れて終えると、この画面の「今の値」が数秒で変わります。";
    public const string NoChange = "今の値と同じです。変える時は、値を書き換えてください";
    public const string AlreadyDefault = "すでに既定の値です";
    public const string CannotRead = "今の値を読めません";

    public static string BeforeHint => "範囲 " + AttributionSettings.MinBeforeMs + "〜" + AttributionSettings.MaxBeforeMs + "　既定 " + AttributionSettings.DefaultBeforeMs;
    public static string AfterHint => "範囲 " + AttributionSettings.MinAfterMs + "〜" + AttributionSettings.MaxAfterMs + "　既定 " + AttributionSettings.DefaultAfterMs;
    public static string DeadlineHint => "範囲 " + AttributionSettings.MinDeadlineMs + "〜" + AttributionSettings.MaxDeadlineMs + "　既定 " + AttributionSettings.DefaultDeadlineMs;
    public static string DefaultLine => "既定: 前の幅 " + AttributionSettings.DefaultBeforeMs + " ミリ秒、後の幅 " + AttributionSettings.DefaultAfterMs + " ミリ秒、期限 " + AttributionSettings.DefaultDeadlineMs + " ミリ秒";

    public static string Values(AttributionSettings s) => "前の幅 " + s.WindowBeforeMs + " ミリ秒、後の幅 " + s.WindowAfterMs + " ミリ秒、期限 " + s.DeadlineMs + " ミリ秒";
}

/// <summary>What pressing a button does: the confirmation exe's command line, or the reason nothing starts (exactly one of them is set).</summary>
public sealed record AttributionPlan(string? Arguments, string? Problem);

/// <summary>
/// What the detail settings screen shows and what its buttons do, decided away from WPF so it can be tested.
/// The values are read from the service's status answer (AttributionWindow; null = an older service). Changing goes through the elevated confirmation exe.
/// </summary>
public sealed record AttributionSettingsViewModel(AttributionSettings? Current, string CurrentLine, string? Warning)
{
    public bool CanOperate => Current is not null;

    public static AttributionSettingsViewModel From(StatusResponse? s)
    {
        if (s is null) return new(null, "今の値: 読めません", "見張りのサービスに繋がらないので、今の値を読めません。値を変えられません");
        if (s.AttributionWindow is not { } w) return new(null, "今の値: 読めません", "このサービスの版は、この設定に対応していません。値を変えられません");
        return new(w, "今の値: " + AttributionSettingsWording.Values(w) + (w.IsDefault ? "（既定です）" : ""), null);
    }

    /// <summary>Reads the three typed values (full-width digits are accepted). Null for the one that cannot be read; the problem says why.</summary>
    public static (int? Before, int? After, int? Deadline, string? Problem) ReadInput(string? beforeText, string? afterText, string? deadlineText)
    {
        int? b = ReadOne(beforeText), a = ReadOne(afterText), d = ReadOne(deadlineText);
        var bad = new List<string>();
        if (b is null) bad.Add("前の幅は、ミリ秒の整数で入れてください（" + AttributionSettings.MinBeforeMs + "〜" + AttributionSettings.MaxBeforeMs + "）");
        if (a is null) bad.Add("後の幅は、ミリ秒の整数で入れてください（" + AttributionSettings.MinAfterMs + "〜" + AttributionSettings.MaxAfterMs + "）");
        if (d is null) bad.Add("期限は、ミリ秒の整数で入れてください（" + AttributionSettings.MinDeadlineMs + "〜" + AttributionSettings.MaxDeadlineMs + "）");
        if (bad.Count > 0) return (b, a, d, string.Join("。", bad));
        return (b, a, d, AttributionSettings.Problem(b, a, d));
    }

    private static int? ReadOne(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return null;
        string n = t.Normalize(System.Text.NormalizationForm.FormKC).Trim();   // full-width digits and signs become plain ones
        return int.TryParse(n, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>"変える": checked here first, so a wrong value never costs the person an elevation and a password.</summary>
    public AttributionPlan PlanChange(string? beforeText, string? afterText, string? deadlineText)
    {
        if (Current is null) return new(null, Warning);
        var (b, a, d, problem) = ReadInput(beforeText, afterText, deadlineText);
        if (problem is not null) return new(null, problem);
        if (b == Current.WindowBeforeMs && a == Current.WindowAfterMs && d == Current.DeadlineMs) return new(null, AttributionSettingsWording.NoChange);
        return new(ConfirmArgs.ForAttribution(b!.Value, a!.Value, d!.Value), null);
    }

    /// <summary>"既定に戻す".</summary>
    public AttributionPlan PlanReset()
    {
        if (Current is null) return new(null, Warning);
        if (Current.IsDefault) return new(null, AttributionSettingsWording.AlreadyDefault);
        return new(ConfirmArgs.ForAttributionReset(), null);
    }
}

/// <summary>The line the confirmation exe says for the service's answer to an attribution request. The service's own words are kept; a missing one is replaced; a refusal always says the value did not change.</summary>
public static class AttributionReply
{
    public static string Line(AdminResponse r)
    {
        if (r.Result == AdminResult.Done) return string.IsNullOrWhiteSpace(r.Message) ? "変えました。次に囮が鳴った時から効きます" : r.Message;
        string tail = r.Result == AdminResult.Failed ? "（古い値のままです）" : "（値は変わっていません）";
        string body = !string.IsNullOrWhiteSpace(r.Message) ? r.Message : r.Result switch
        {
            AdminResult.WrongPassword => "パスワードが違います",
            AdminResult.Locked => "続けて違えたので、あと " + r.WaitSeconds + " 秒待ってください",
            AdminResult.PasswordNotSet => "パスワードがまだ決まっていません。先に決めてください",
            AdminResult.BadRequest => "値を受け付けられませんでした",
            AdminResult.Failed => "設定を保存できませんでした",
            _ => "できませんでした",
        };
        return body + tail;
    }
}
