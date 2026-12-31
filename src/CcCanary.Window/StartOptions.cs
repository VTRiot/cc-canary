using System.Windows;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Ui;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace CcCanary.Setup;

/// <summary>The command line: the guide (GuideWord), or one of the words of the confirmation exe.</summary>
public sealed record StartOptions(bool Guide, ConfirmOptions? Confirm, string AdminPipe, string? StatusPipe, bool NeedsElevation)
{
    public const string GuideWord = "案内";
    /// <summary>Written by the installer when it opens the guide itself, after its last step.</summary>
    public const string AfterSetupWord = "--after-setup";

    /// <summary>The status pipe the guide reads: another admin pipe (tests) does not belong to the installed service, so without its own status pipe nothing is read.</summary>
    public string? ReadStatusFrom => StatusPipe ?? (AdminPipe == AdminProtocol.DefaultPipeName ? IpcProtocol.DefaultPipeName : null);

    /// <summary>The shipped exe takes none of the test options: it opens only elevated, and only to the installed service.</summary>
    public static string[] Shipped(string[] args)
    {
        var rest = args.Where(a => a != "--no-elevation-check").ToList();
        foreach (var name in new[] { "--pipe-name", "--status-pipe-name" })
            for (int at; (at = rest.IndexOf(name)) >= 0;) rest.RemoveRange(at, Math.Min(2, rest.Count - at));
        return [.. rest];
    }

    public static StartOptions Read(string[] args)
    {
        var rest = args.ToList();
        string? status = null;
        int at = rest.IndexOf("--status-pipe-name");
        if (at >= 0 && at + 1 < rest.Count)
        {
            status = rest[at + 1];
            rest.RemoveRange(at, 2);
        }
        if (rest.Count > 0 && rest[0] == GuideWord)
        {
            // only the options may follow; anything else is said the way the confirmation exe says it
            var o = ConfirmFlow.Parse([.. rest.Skip(1)]);
            if (o.Error is null && o.Mode is null)
                return new StartOptions(true, null, o.PipeName, status, !o.SkipElevationCheck);
        }
        var confirm = ConfirmFlow.Parse([.. rest]);
        return new StartOptions(false, confirm, confirm.PipeName, status, confirm.Error is null && !confirm.SkipElevationCheck);
    }
}

/// <summary>Started without administrator rights: nothing is done and the window says so (the same as exit code 4 of the confirmation exe).</summary>
public static class NotElevatedView
{
    public static string Words => CcCanary.Core.Language.Words.T("昇格していないので、何もしませんでした。右下のアイコンのボタンから開き直してください（管理者の権限を求められます）。");

    public static void Fill(CanaryShell shell, Action close)
    {
        Fill(shell, Glyph.Lock, CcCanary.Core.Language.Words.T("管理者の権限が要ります"), Words, close);
    }

    public static void Fill(CanaryShell shell, Glyph icon, string title, string words, Action close)
    {
        shell.Header = Kit.Headline(icon, title);
        var card = Kit.Card(Kit.IconLine(Glyph.Warning, words, Metrics.TitleText, Keys.Caution, 48));
        card.VerticalAlignment = VerticalAlignment.Top;
        shell.Body = card;
        var button = Kit.PrimaryButton(CcCanary.Core.Language.Words.T("閉じる"), click: close);
        button.MinWidth = 300;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.IsDefault = button.IsCancel = true;
        shell.Footer = button;
    }
}
