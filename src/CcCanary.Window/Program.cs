using System.Globalization;
using System.Security.Principal;
using System.Windows;
using CcCanary.Core.Confirm;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Ui;

namespace CcCanary.Setup;

// CcCanary.Window.exe [案内 | 終了 | 解凍 | パスワード | 場所を足す <フォルダ> | 場所を外す <フォルダ> | 照合の幅を変える <前> <後> <期限> | 照合の幅を戻す | 残る危険を承知で進める]
//                     [--pipe-name <name>] [--status-pipe-name <name>] [--no-elevation-check]
// The words after 案内 are those of CcCanary.Confirm.exe. The password is typed in the window only, never taken from the command line.
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var (language, rest) = LanguageChoice.TakeArgument(args);   // first: the words that follow are read as before
        Words.Set(LanguageChoice.Decide(language, LanguageChoice.ReadFile(LanguageChoice.DefaultFilePath()), CultureInfo.CurrentUICulture));
        args = rest;
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
        {
            // the kind of failure only: a message could carry what was typed
            e.Handled = true;
            MessageBox.Show(Words.T("CC Canary のウィンドウで失敗しました（{0}）。もう一度開いてください。", e.Exception.GetType().Name), "CC Canary");
            app.Shutdown(1);
        };
#if !DEBUG
        args = StartOptions.Shipped(args);
#endif
        bool afterSetup = args.Contains(StartOptions.AfterSetupWord);
        var start = StartOptions.Read([.. args.Where(a => a != StartOptions.AfterSetupWord)]);
#if DEBUG
        // the benches start this exe against a pipe of their own, made by the same account (PipeOwner; compiled out of the shipped exe)
        PipeOwner.OwnAccountAllowed = name => name == start.AdminPipe || name == start.ReadStatusFrom;
#endif
        if (start.NeedsElevation && !IsElevated()) return Notice(app, 4, NotElevatedView.Fill);
        if (!(afterSetup && start.Guide) && SetupRunning.IsNow()) return Notice(app, 5, (shell, close) => NotElevatedView.Fill(shell, Glyph.Gear, SetupRunning.Title, SetupRunning.Words, close));
        return start.Guide ? RunGuide(app, start) : RunConfirm(app, start);
    }

    private static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static int Notice(Application app, int code, Action<CanaryShell, Action> fill)
    {
        var window = new CanaryWindow();
        fill(window.Shell, window.Close);
        app.Run(window);
        return code;
    }

    private static int RunConfirm(Application app, StartOptions start)
    {
        var options = start.Confirm!;
        var window = new CanaryWindow(ConfirmView.IsWarning(options) ? CanaryTone.Alert : CanaryTone.Normal);
        var view = new ConfirmView(window.Shell, options,
            console => ConfirmFlow.RunAsync(options, console, readElevation: ElevationCheck.ReadCurrent, statusPipe: start.StatusPipe));
        view.CloseRequested += window.Close;
        window.Closed += (_, _) => view.Abandon();
        window.ContentRendered += (_, _) => view.Start();
        app.Run(window);
        return view.ExitCode ?? 1;
    }

    private static int RunGuide(Application app, StartOptions start)
    {
        var model = new GuideModel(
            async () =>
            {
                if (start.ReadStatusFrom is not { } pipe) return null;
                var read = await StatusPipeClient.ReadStatusAsync(pipe, TimeSpan.FromSeconds(10));
                return read.IsOk ? read.Response : null;
            },
            GuideModel.SendTo(start.AdminPipe));
        var window = new CanaryWindow();
        var view = new GuideView(window.Shell, model, () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Words.T("守るフォルダを選ぶ") };
            return dialog.ShowDialog(window) == true ? dialog.FolderName : null;
        }, GuideView.UsualFolders());
        view.CloseRequested += window.Close;
        window.Closed += (_, _) => view.Abandon();
        app.Run(window);
        return 0;
    }
}
