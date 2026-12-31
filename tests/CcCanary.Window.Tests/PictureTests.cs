using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Ui;

namespace CcCanary.Setup.Tests;

// The guide and the confirmation window drawn to pictures, to lay beside design/gui/v3 and v4. Nothing is shown and nothing is connected:
// the answers of the service are made here. Set CCC_UI_SHOTS to a folder to keep the pictures.
public class PictureTests
{
    private static string Shots => Environment.GetEnvironmentVariable("CCC_UI_SHOTS") is { Length: > 0 } dir
        ? dir : Path.Combine(Path.GetTempPath(), "ccc-ui-shots");

    private static void Save(CanaryShell shell, string name)
    {
        Ui.Pump();
        var path = Path.Combine(Shots, name + ".png");
        Offscreen.SaveShell(shell, path);
        Assert.True(new FileInfo(path).Length > 10_000, name);
    }

    // Laid out by Save: the text has its full size and lies inside the picture.
    private static void AssertDrawn(CanaryShell shell, string text)
    {
        var all = new List<TextBlock>();
        void Walk(DependencyObject o)
        {
            if (o is TextBlock t) all.Add(t);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) Walk(VisualTreeHelper.GetChild(o, i));
        }
        Walk(shell);
        var found = all.Single(t => t.Text == text);
        var at = found.TransformToAncestor(shell).TransformBounds(new System.Windows.Rect(0, 0, found.ActualWidth, found.ActualHeight));
        Assert.True(at.Width > 0 && at.Height > 0 && at.Left >= 0 && at.Top >= 0 && at.Right <= shell.ActualWidth && at.Bottom <= shell.ActualHeight, at + " in " + shell.ActualWidth + "x" + shell.ActualHeight);
        Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(found));
    }

    private static readonly (string, string)[] Folders =
    [
        ("C ドライブの直下", @"C:\"),
        ("ドキュメント", @"C:\Users\user\Documents"), ("ピクチャ", @"C:\Users\user\Pictures"),
        ("デスクトップ", @"C:\Users\user\Desktop"), ("ダウンロード", @"C:\Users\user\Downloads"),
    ];

    [Fact]
    public void The_steps_of_the_guide_are_drawn() => Ui.Sta(() =>
    {
        var places = new List<PlaceStatus>();
        bool? passwordSet = false;
        var hold = new TaskCompletionSource<AdminCallResult>();
        bool slow = false;
        var model = new GuideModel(
            () => Task.FromResult<StatusResponse?>(new StatusResponse(default, default, TrayIcon.Watching, [.. places], "t", DateTimeOffset.Now, PasswordSet: passwordSet)),
            r =>
            {
                if (slow) return hold.Task;
                AdminResponse answer;
                if (r.Kind == AdminProtocol.AddPlaceKind && r.Place!.EndsWith("Windows", StringComparison.Ordinal))
                    answer = new(AdminResult.Refused, "Windows のフォルダは守れません");
                else if (r.Kind == AdminProtocol.AddPlaceKind)
                {
                    places.Add(new PlaceStatus(r.Place!, PlaceState.P2Watching, 256, 256));
                    answer = new(AdminResult.Done, "囮を置いて、見張りを始めました");
                }
                else if (r.Kind == AdminProtocol.AcknowledgeKind) answer = new(AdminResult.WrongPassword, "パスワードが違います");
                else answer = new(AdminResult.Done, "パスワードを決めました");
                return Task.FromResult(new AdminCallResult(AdminCallKind.Ok, answer, ""));
            });
        var shell = new CanaryShell();
        var view = new GuideView(shell, model, () => null, Folders, TimeSpan.Zero);
        Save(shell, "guide_1_welcome");

        passwordSet = true;
        _ = model.BeginAsync();
        _ = model.EnterPasswordAsync("wrong-password");
        Save(shell, "guide_2_current_wrong");

        model.Back();
        passwordSet = false;
        _ = model.BeginAsync();
        view.First!.Password = "picture-pw-1";
        view.Second!.Password = "picture-pw-1";
        Save(shell, "guide_2_new");

        _ = model.SetPasswordAsync("picture-pw-1", "picture-pw-1");
        Save(shell, "guide_3_empty");
        _ = model.AddPlaceAsync(@"Q:\");   // the service is the one made above: only the words are drawn
        _ = model.AddPlaceAsync(@"C:\Users\user\Documents");
        _ = model.AddPlaceAsync(@"C:\Projects");
        Save(shell, "guide_3_added");
        AssertDrawn(shell, CcCanary.Core.Tray.StatusViewModel.RenameNote);
        _ = model.AddPlaceAsync(@"C:\Windows");
        Save(shell, "guide_3_refused");
        AssertDrawn(shell, CcCanary.Core.Tray.StatusViewModel.RenameNote);

        slow = true;
        var waiting = model.AddPlaceAsync(@"D:\Data");
        Save(shell, "guide_3_placing");
        hold.SetResult(new AdminCallResult(AdminCallKind.Ok, new AdminResponse(AdminResult.Done, "囮を置いて、見張りを始めました"), ""));
        Ui.Until(() => waiting.IsCompleted, "placing");
        _ = model.FinishAsync();
        Save(shell, "guide_4_done");

        places.Clear();
        var again = new GuideModel(() => Task.FromResult<StatusResponse?>(new StatusResponse(default, default, TrayIcon.Caution, [], "t", DateTimeOffset.Now)), _ => hold.Task);
        var empty = new CanaryShell();
        _ = new GuideView(empty, again, () => null, Folders, TimeSpan.Zero);
        _ = again.FinishAsync();
        Save(empty, "guide_4_no_place");

        var gone = new GuideModel(() => Task.FromResult<StatusResponse?>(null), _ => hold.Task);
        var lost = new CanaryShell();
        _ = new GuideView(lost, gone, () => null, Folders, TimeSpan.Zero);
        _ = gone.BeginAsync();
        Save(lost, "guide_1_not_connected");
    });

    // A run that says the lines and asks the questions a case of the flow does.
    private static void Draw(string name, string[] args, Func<IConfirmConsole, int> flow, int answersBefore = 0, string[]? press = null, bool giveUp = false) => Ui.Sta(() =>
    {
        var options = ConfirmFlow.Parse(args);
        var shell = new CanaryShell(ConfirmView.IsWarning(options) ? CanaryTone.Alert : CanaryTone.Normal);
        var view = new ConfirmView(shell, options, c => Task.FromResult(flow(c)), TimeSpan.Zero);
        view.Start();
        for (int i = 0; i < answersBefore; i++)
        {
            Ui.Until(() => view.Current is not null, "a question");
            if (view.Secret is { } field) { field.Password = "picture-pw-1"; Ui.Click(shell.Footer!, view.Current!.Action ?? "次へ"); }
            else Ui.Click(shell.Footer!, press![i]);
        }
        Ui.Until(() => view.Current is not null || view.ExitCode is not null, "the scene");
        if (giveUp)
        {
            Ui.Click(shell.Footer!, "やめる");
            Ui.Until(() => view.ExitCode is not null, "giving up");
            Assert.Contains("やめました", Ui.Words(shell));
        }
        Ui.Pump();
        Assert.DoesNotContain("人の確認", Ui.Words(shell));   // it looked like a button and did not say what is confirmed
        Save(shell, name);
        view.Abandon();
        Ui.Until(() => view.ExitCode is not null, "the end");
    });

    private static void Shown(IConfirmConsole c, string head)
    {
        c.WriteLine(head);
        c.WriteLine("  powershell.exe（PID 42232、12/28 14:07:13 開始）");
        c.WriteLine("  codex-windows-sandbox-setup.exe（PID 50988、12/28 14:32:13 開始）");
        c.WriteLine("  node.exe（PID 7912、12/28 14:32:13 開始）");
        c.WriteLine("続けるにはパスワードを入れてください。");
    }

    private const string Ack = "検知 1：囮に触ったプロセスが分かっていない（フリーズの対象にしたプロセス 3 件。フリーズを確かめられなかったプロセスも含む）";

    [Fact]
    public void The_scenes_of_the_confirmation_window_are_drawn()
    {
        Draw("confirm_menu", [], c =>
        {
            c.WriteLine("検知の後の片付けをどうしますか（フリーズの対象にしたプロセスと、承知が要る検知）。");
            c.WriteLine("  1 = 終了する");
            return c.ReadFreshLine(new FreshQuestion(FreshKind.Menu, "番号（ほかのキーでやめる）: ")) is null ? 1 : 0;
        });
        Draw("confirm_unfreeze_password", ["解凍"], c =>
        {
            Shown(c, "次のプロセスのフリーズを解除します");
            return c.ReadSecret("パスワード: ", "フリーズを解除する") is null ? 1 : 0;
        });
        Draw("confirm_terminate_password", ["終了"], c =>
        {
            Shown(c, "次のプロセスを終了します");
            return c.ReadSecret("パスワード: ", "終了する") is null ? 1 : 0;
        });
        Draw("confirm_nothing_left", ["終了"], c => { c.WriteLine(ConfirmFlow.NothingWords); return ConfirmFlow.NothingExitCode; });
        Draw("confirm_acknowledge_question", ["終了"], c =>
        {
            Shown(c, "次のプロセスを終了します");
            c.ReadSecret("パスワード: ", "終了する");
            c.WriteLine("置き直しに進む前に、承知が要る検知があります。");
            c.WriteLine("承知が要る検知は 1 件です。");
            c.WriteLine("  " + Ack);
            return c.ReadFreshLine(new FreshQuestion(FreshKind.YesNo, "検知 1 を承知して進めますか", "（y・yes・はい = 承知する / ほかのキー = 承知しない）: ")) is null ? 1 : 0;
        }, 1);
        Draw("confirm_unstoppable_question", ["終了"], c =>
        {
            c.WriteLine(ConfirmFlow.UnstoppableHead + "（全部で 2 件）。");
            c.WriteLine("  python.exe（PID 7856、開始 12/25 12:41:03）");
            c.WriteLine("  node.exe（PID 7912、開始 12/25 12:41:05）");
            c.WriteLine(ConfirmFlow.UnstoppableTail);
            return c.ReadFreshLine(new FreshQuestion(FreshKind.YesNo, "このプロセスをフリーズしないまま進めますか", "（y・yes・はい = 進める / ほかのキー = 進めない）: ")) is null ? 1 : 0;
        });
        Draw("confirm_terminate_done", ["終了"], c =>
        {
            Shown(c, "次のプロセスを終了します");
            c.ReadSecret("パスワード: ", "終了する");
            c.WriteLine("  powershell.exe（PID 42232、12/28 14:07:13 開始）を終了しました");
            c.WriteLine("  codex-windows-sandbox-setup.exe（PID 50988、12/28 14:32:13 開始）を終了しました");
            c.WriteLine("  node.exe（PID 7912、12/28 14:32:13 開始）は、もう居ませんでした");
            c.WriteLine("3 件のプロセスが済みました（終了を確かめたプロセスと、すでにいなくなっていたプロセスを含みます）。守る場所 1 か所を点検し直しました");
            return 0;
        }, 1);
        Draw("confirm_unfreeze_wrong", ["解凍"], c =>
        {
            Shown(c, "次のプロセスのフリーズを解除します");
            c.WriteLine("パスワードが違います");
            return 1;
        });
        Draw("confirm_gave_up", ["解凍"], c =>
        {
            Shown(c, "次のプロセスのフリーズを解除します");
            return c.ReadSecret("パスワード: ") is null ? 1 : 0;
        }, giveUp: true);
        Draw("confirm_add_place_password", ["場所を足す", @"C:\Projects"], c =>
        {
            c.WriteLine(@"守る場所に足します: C:\Projects（囮を置いて見張りを始めます）。続けるにはパスワードを入れてください。");
            return c.ReadSecret("パスワード: ") is null ? 1 : 0;
        });
        Draw("confirm_not_connected", ["場所を外す", @"C:\Projects"], c =>
        {
            c.WriteLine("CC Canary のサービスに繋がりません（止まっているか、このウィンドウに権限がありません）。");
            return 2;
        });
        Ui.Sta(() =>
        {
            var shell = new CanaryShell();
            NotElevatedView.Fill(shell, () => { });
            Save(shell, "not_elevated");
        });
    }
}
