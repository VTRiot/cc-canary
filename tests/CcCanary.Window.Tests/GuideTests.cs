using System.IO;
using System.Windows.Controls;
using CcCanary.Core.Ipc;
using CcCanary.Core.Password;
using CcCanary.Core.State;
using CcCanary.Core.Tray;
using CcCanary.Service;
using CcCanary.Ui;

namespace CcCanary.Setup.Tests;

// The service's own engine and command handler in a temporary folder, over admin pipes made for the test.
internal sealed class Resident : IDisposable
{
    public readonly TempDir T = new();
    public readonly WatchEngine Engine;
    public readonly PasswordStore Password;
    public readonly List<AdminRequest> Seen = [];
    private readonly AdminCommands _commands;
    private readonly AdminPipeServer _server;
    private readonly string _pipe = Names.Pipe();

    public Resident(string? password = null)
    {
        var options = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1));
        Engine = new WatchEngine(options);
        Engine.Load();
        Engine.RunStartupInspection();
        Password = new PasswordStore(options.PasswordFile, () => DateTimeOffset.Now, 1000);
        if (password is not null) Assert.Equal(PasswordSetResult.Set, Password.Set(password));
        _commands = new AdminCommands(Password, Engine);
        _server = new AdminPipeServer(_pipe, r => { lock (Seen) Seen.Add(r); return _commands.Handle(r); }, adminsOnly: false);
        _server.Start();
    }

    public Task<StatusResponse?> Status() => Task.FromResult<StatusResponse?>(_commands.WithPasswordState(Engine.BuildStatus("t", DateTimeOffset.Now)));

    public GuideModel Model() => new(Status, r => AdminPipeClient.SendAsync(_pipe, r, TimeSpan.FromSeconds(60)));

    // As the shipped exe sends: with the screen's language on every request.
    public GuideModel ModelAsShipped() => new(Status, GuideModel.SendTo(_pipe));

    public void Dispose()
    {
        _server.DisposeAsync().AsTask().Wait(5000);
        Engine.Dispose();
        T.Dispose();
    }
}

public class GuideTests
{
    private const string Pw = "guide-pw-2468";

    private static void Do(GuideModel m, Task work)
    {
        Ui.Until(() => work.IsCompleted, "the guide", 90);
        work.GetAwaiter().GetResult();
        Assert.False(m.Busy);
    }

    [Fact]
    public void The_guide_sets_the_first_password_adds_a_folder_and_shows_the_service_s_reason_for_one_it_cannot() => Ui.Sta(() =>
    {
        using var r = new Resident();
        var m = r.Model();
        var shell = new CanaryShell();
        var folder = r.T.Sub("guarded");
        var view = new GuideView(shell, m, () => folder, [], TimeSpan.Zero);

        Ui.Click(shell.Footer!, "はじめる");
        Ui.Until(() => m.Step == GuideStep.Password && !m.Busy, "the password step");
        Assert.False(m.AskCurrent);

        // the two fields say what is wrong while typing, and 次へ waits
        var next = Ui.Find(shell.Footer!, "次へ");
        view.First!.Password = "a";
        view.Second!.Password = "a";
        Assert.Contains("一致しました", Ui.Words(shell.Body!));
        Assert.True(next.IsEnabled);
        view.Second!.Password = "";
        view.First!.Password = "";
        Assert.False(next.IsEnabled);
        Assert.DoesNotContain("文字以上", Ui.Words(shell.Body!));
        view.First!.Password = Pw;
        view.Second!.Password = Pw + "x";
        Assert.Contains("一致していません", Ui.Words(shell.Body!));
        Assert.False(next.IsEnabled);
        view.Second!.Password = Pw;
        var first = view.First!;
        var second = view.Second!;
        Ui.Click(shell.Footer!, "次へ");
        Ui.Until(() => m.Step == GuideStep.Places && !m.Busy, "the places step");
        Assert.Equal("", first.Password);
        Assert.Equal("", second.Password);
        Assert.True(r.Password.IsSet);
        Assert.False(Ui.Find(shell.Footer!, "次へ").IsEnabled);
        Assert.NotNull(Ui.Find(shell.Footer!, "あとで足す"));

        Ui.Click(shell.Body!, "フォルダを足す");
        // while the decoys are placed nothing can be pressed twice
        Assert.True(m.Busy);
        Assert.All(Ui.All<Button>(shell.Body!).Concat(Ui.All<Button>(shell.Footer!)), b => Assert.False(b.IsEnabled));
        Assert.Contains("囮を置いています", Ui.Words(shell.Body!));
        var again = m.AddPlaceAsync(folder);
        Assert.True(again.IsCompleted);
        Ui.Until(() => !m.Busy, "placing", 90);
        Assert.Equal(folder, Assert.Single(m.Places).Path);
        Assert.Single(r.Seen, q => q.Kind == AdminProtocol.AddPlaceKind);
        Assert.Equal(2, Directory.GetDirectories(folder).Length);   // the owner's limit: at most two folders are added

        // a folder that is already listed: the service's own words
        Do(m, m.AddPlaceAsync(folder));
        Assert.True(m.Failed);
        Assert.Contains("もう守る場所に入っています", Ui.Words(shell.Body!));

        Ui.Click(shell.Footer!, "次へ");
        Ui.Until(() => m.Step == GuideStep.Done && !m.Busy, "the last step");
        Assert.False(m.HoldsPassword);
        var words = Ui.Words(shell);
        Assert.Contains("見張れている", words);
        Assert.Contains("右下のこの顔が CC Canary", words);
        Assert.Contains("AI を全部フリーズしようとします", words);
        Assert.DoesNotContain(Pw, words);
    });

    [Fact]
    public void The_drive_root_is_offered_first_with_what_it_catches_and_is_listed_by_name() => Ui.Sta(() =>
    {
        var usual = GuideView.UsualFolders();
        Assert.Equal(System.IO.Path.GetPathRoot(Environment.SystemDirectory), usual[0].Path);
        Assert.EndsWith("ドライブの直下", usual[0].Name);

        // Q: is not a drive of this PC, and the service is made here: nothing is placed anywhere.
        var places = new List<PlaceStatus>();
        var sent = new List<string>();
        var m = new GuideModel(
            () => Task.FromResult<StatusResponse?>(new StatusResponse(default, default, TrayIcon.Watching, [.. places], "t", DateTimeOffset.Now, PasswordSet: false)),
            q =>
            {
                if (q.Kind == AdminProtocol.AddPlaceKind)
                {
                    sent.Add(q.Place!);
                    places.Add(new PlaceStatus(q.Place!, PlaceState.P2Watching, 256, 256));
                }
                return Task.FromResult(new AdminCallResult(AdminCallKind.Ok, new(AdminResult.Done, "足しました"), ""));
            });
        var shell = new CanaryShell();
        _ = new GuideView(shell, m, () => null, [("Q ドライブの直下", @"Q:\")], TimeSpan.Zero);
        Do(m, m.BeginAsync());
        Do(m, m.SetPasswordAsync(Pw, Pw));
        var words = Ui.Words(shell.Body!);
        Assert.Contains(GuideView.Recommended, words);
        Assert.Contains("Q ドライブを丸ごと消そうとする動きに、先頭に置いた囮で気づきます。中のフォルダだけを狙った削除には気づきません", words);
        Assert.Contains(GuideView.RootPlacedWords, words);
        Assert.Contains(StatusViewModel.RenameNote, words);

        Ui.Click(shell.Body!, "Q ドライブの直下を足す");
        Ui.Until(() => !m.Busy, "the root");
        Assert.Equal([@"Q:\"], sent);
        Assert.Contains("Q ドライブの直下　Q:\\", Ui.Words(shell.Body!));
        Assert.False(Ui.Find(shell.Body!, "Q ドライブの直下を足す").IsEnabled);
    });

    [Fact]
    public void The_buttons_of_the_next_step_wait_a_moment_so_a_double_click_does_not_press_them() => Ui.Sta(() =>
    {
        var status = new StatusResponse(default, default, TrayIcon.Caution, [], "t", DateTimeOffset.Now, PasswordSet: false);
        var m = new GuideModel(() => Task.FromResult<StatusResponse?>(status), _ => throw new InvalidOperationException("nothing is sent"));
        var shell = new CanaryShell();
        _ = new GuideView(shell, m, () => null, [], TimeSpan.FromMilliseconds(300));
        Assert.True(Ui.Find(shell.Footer!, "はじめる").IsEnabled);
        Do(m, m.BeginAsync());
        Assert.Equal(GuideStep.Password, m.Step);
        Assert.False(Ui.Find(shell.Footer!, "戻る").IsEnabled);
        Ui.Until(() => Ui.Find(shell.Footer!, "戻る").IsEnabled, "the buttons");
    });

    [Fact]
    public void When_the_answer_to_the_first_password_is_lost_the_guide_asks_for_the_one_just_set() => Ui.Sta(() =>
    {
        bool set = false;
        var m = new GuideModel(
            () => Task.FromResult<StatusResponse?>(new StatusResponse(default, default, TrayIcon.Caution, [], "t", DateTimeOffset.Now, PasswordSet: set)),
            _ => { set = true; return Task.FromResult(new AdminCallResult(AdminCallKind.Timeout, null, "")); });
        Do(m, m.BeginAsync());
        Do(m, m.SetPasswordAsync(Pw, Pw));
        Assert.Equal(GuideStep.Password, m.Step);
        Assert.True(m.AskCurrent);
        Assert.Equal(GuideModel.MaybeSetWords, m.Message);
    });

    [Fact]
    public void A_list_that_cannot_be_read_again_is_not_shown_as_the_present_one() => Ui.Sta(() =>
    {
        var place = new PlaceStatus(@"C:\not\real", PlaceState.P2Watching, 256, 256);
        StatusResponse? status = new(default, default, TrayIcon.Watching, [place], "t", DateTimeOffset.Now, PasswordSet: true);
        var m = new GuideModel(() => Task.FromResult<StatusResponse?>(status), _ => throw new InvalidOperationException("nothing is sent"));
        var shell = new CanaryShell();
        _ = new GuideView(shell, m, () => null, [], TimeSpan.Zero);
        Do(m, m.BeginAsync());
        Assert.Single(m.Places);
        status = null;
        Do(m, m.FinishAsync());
        Assert.Empty(m.Places);
        Assert.Contains("今の一覧を読めませんでした", Ui.Words(shell));
        Assert.DoesNotContain("見張れている", Ui.Words(shell));
    });

    [Fact]
    public void The_window_sees_an_installer_that_is_open_and_the_names_are_the_installer_s()
    {
        var name = "ccc-test-" + Guid.NewGuid().ToString("N");
        Assert.False(SetupRunning.IsNow([name]));
        using (new Mutex(false, name)) Assert.True(SetupRunning.IsNow([name]));
        Assert.False(SetupRunning.IsNow([name]));
        Assert.Equal(["CcCanarySetupMutex", "CcCanaryUninstallMutex"], SetupRunning.Names);
    }

    [Theory]
    [InlineData(true, System.Windows.Input.Key.Enter, false, true)]
    [InlineData(true, System.Windows.Input.Key.Escape, false, true)]
    [InlineData(true, System.Windows.Input.Key.Space, true, true)]
    [InlineData(true, System.Windows.Input.Key.Space, false, false)]
    [InlineData(true, System.Windows.Input.Key.A, false, false)]
    [InlineData(false, System.Windows.Input.Key.Enter, false, false)]
    public void A_held_key_is_not_an_answer(bool repeat, System.Windows.Input.Key key, bool onButton, bool held) =>
        Assert.Equal(held, CanaryWindow.IsHeldAnswer(repeat, key, onButton));

    [Fact]
    public void The_shipped_exe_takes_no_test_options()
    {
        var o = StartOptions.Read(StartOptions.Shipped(["案内", "--no-elevation-check", "--pipe-name", "x", "--status-pipe-name", "y"]));
        Assert.True(o.Guide);
        Assert.True(o.NeedsElevation);
        Assert.Equal(AdminProtocol.DefaultPipeName, o.AdminPipe);
        Assert.Null(o.StatusPipe);
        Assert.Equal(["終了"], StartOptions.Shipped(["終了", "--pipe-name"]));
    }

    [Fact]
    public void With_a_password_already_set_the_present_one_is_asked_and_a_wrong_one_changes_nothing() => Ui.Sta(() =>
    {
        using var r = new Resident(Pw);
        var m = r.Model();
        Do(m, m.BeginAsync());
        Assert.True(m.AskCurrent);
        Do(m, m.EnterPasswordAsync("wrong-pw-0000"));
        Assert.Equal(GuideStep.Password, m.Step);
        Assert.Contains("違います", m.Message);
        Assert.False(m.HoldsPassword);
        Do(m, m.EnterPasswordAsync(Pw));
        Assert.Equal(GuideStep.Places, m.Step);
        Assert.Empty(m.Places);
        Assert.All(r.Seen, q => Assert.Equal(AdminProtocol.AcknowledgeKind, q.Kind));
        Assert.All(r.Seen, q => Assert.Null(q.DetectionId));
        Do(m, m.FinishAsync());   // "あとで足す"
        Assert.Equal(GuideStep.Done, m.Step);
        Assert.False(m.HoldsPassword);
    });

    [Fact]
    public void Closing_on_the_way_keeps_what_was_done_and_it_can_be_opened_again() => Ui.Sta(() =>
    {
        using var r = new Resident();
        var m = r.Model();
        var view = new GuideView(new CanaryShell(), m, () => null, [], TimeSpan.Zero);
        Do(m, m.BeginAsync());
        Do(m, m.SetPasswordAsync(Pw, Pw));
        view.Abandon();   // closed at the folders
        Assert.False(m.HoldsPassword);
        var reopened = r.Model();
        Do(reopened, reopened.BeginAsync());
        Assert.True(reopened.AskCurrent);
    });

    [Fact]
    public void Without_the_service_it_says_what_happened_and_the_next_thing_to_do() => Ui.Sta(() =>
    {
        var nothing = new GuideModel(() => Task.FromResult<StatusResponse?>(null), _ => throw new InvalidOperationException("nothing is sent"));
        var shell = new CanaryShell();
        var view = new GuideView(shell, nothing, () => null, [], TimeSpan.Zero);
        Do(nothing, nothing.BeginAsync());
        Assert.Equal(GuideStep.Welcome, nothing.Step);
        Assert.Equal(GuideModel.UnreachableWords, nothing.Message);
        Assert.Contains(GuideModel.UnreachableWords, Ui.Words(shell));

        // the status answers but the admin pipe does not
        var status = new StatusResponse(default, default, TrayIcon.Caution, [], "t", DateTimeOffset.Now, PasswordSet: false);
        var half = new GuideModel(() => Task.FromResult<StatusResponse?>(status), r => AdminPipeClient.SendAsync(Names.Pipe(), r, TimeSpan.FromSeconds(1)));
        Do(half, half.BeginAsync());
        Do(half, half.SetPasswordAsync(Pw, Pw));
        Assert.Equal(GuideStep.Password, half.Step);
        Assert.Contains("再起動", half.Message);
        Assert.DoesNotContain(Pw, half.Message);
        Assert.False(half.HoldsPassword);
    });

}
