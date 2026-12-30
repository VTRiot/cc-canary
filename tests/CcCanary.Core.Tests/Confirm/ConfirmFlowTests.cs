using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class ConfirmFlowTests
{
    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Said = new();
        public readonly List<string> Prompts = new();
        private readonly Queue<string?> _lines, _secrets;
        public FakeConsole(IEnumerable<string?>? lines = null, IEnumerable<string?>? secrets = null)
        {
            _lines = new Queue<string?>(lines ?? []);
            _secrets = new Queue<string?>(secrets ?? []);
        }
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) { Prompts.Add(prompt); return _lines.Count > 0 ? _lines.Dequeue() : null; }
        public string? ReadSecret(string prompt) { Prompts.Add(prompt); return _secrets.Count > 0 ? _secrets.Dequeue() : null; }
    }

    private static string UniqueName() => "CcCanaryConfirmTest." + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("終了", ConfirmMode.Terminate)]
    [InlineData("terminate", ConfirmMode.Terminate)]
    [InlineData("解凍", ConfirmMode.Unfreeze)]
    [InlineData("UNFREEZE", ConfirmMode.Unfreeze)]
    [InlineData("パスワード", ConfirmMode.SetPassword)]
    [InlineData("set-password", ConfirmMode.SetPassword)]
    public void The_command_line_names_what_to_do(string word, ConfirmMode expected)
    {
        var o = ConfirmFlow.Parse([word, "--pipe-name", "p1"]);
        Assert.Null(o.Error);
        Assert.Equal(expected, o.Mode);
        Assert.Equal("p1", o.PipeName);
        Assert.False(o.SkipElevationCheck);
    }

    [Fact]
    public void No_word_means_the_person_chooses_and_the_default_pipe_is_used()
    {
        var o = ConfirmFlow.Parse([]);
        Assert.Null(o.Error);
        Assert.Null(o.Mode);
        Assert.Equal(AdminProtocol.DefaultPipeName, o.PipeName);
        Assert.True(ConfirmFlow.Parse(["--no-elevation-check"]).SkipElevationCheck);
    }

    [Theory]
    [InlineData("--password")]
    [InlineData("secret-in-args")]
    [InlineData("終了 解凍")]
    public void A_password_or_anything_else_on_the_command_line_is_not_understood(string arg)
    {
        Assert.NotNull(ConfirmFlow.Parse([arg]).Error);
    }

    [Fact]
    public void Two_words_are_not_understood()
    {
        Assert.NotNull(ConfirmFlow.Parse(["終了", "解凍"]).Error);
    }

    [Fact]
    public async Task A_bad_command_line_ends_with_3_and_sends_nothing()
    {
        var c = new FakeConsole();
        Assert.Equal(3, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["foo"]), c));
        Assert.Empty(c.Prompts);
    }

    [Fact]
    public async Task The_typed_password_goes_to_the_service_in_the_request_and_nowhere_in_what_is_said()
    {
        var name = UniqueName();
        AdminRequest? seen = null;
        await using var server = new AdminPipeServer(name, r => { seen = r; return new AdminResponse(AdminResult.Done, "2 件の相手を終了しました", 2); }, false);
        server.Start();
        var c = new FakeConsole(secrets: ["typed-secret-for-test"]);
        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", name]), c);
        Assert.Equal(0, code);
        Assert.Equal(AdminProtocol.TerminateKind, seen!.Kind);
        Assert.Equal("typed-secret-for-test", seen.Password);
        Assert.Contains("2 件の相手を終了しました", c.Said);
        Assert.DoesNotContain(c.Said.Concat(c.Prompts), s => s.Contains("typed-secret-for-test"));
    }

    [Fact]
    public async Task Choosing_by_number_works_and_any_other_answer_does_nothing()
    {
        var name = UniqueName();
        var kinds = new List<string>();
        await using var server = new AdminPipeServer(name, r => { kinds.Add(r.Kind); return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["--pipe-name", name]), new FakeConsole(["2"], ["pw-for-test"])));
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["--pipe-name", name]), new FakeConsole(["x"], ["pw-for-test"])));
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["--pipe-name", name]), new FakeConsole(["1"], ["pw-for-test"])));
        Assert.Equal([AdminProtocol.UnfreezeKind, AdminProtocol.TerminateKind], kinds);
    }

    [Fact]
    public async Task An_empty_password_is_not_sent()
    {
        var name = UniqueName();
        int calls = 0;
        await using var server = new AdminPipeServer(name, _ => { calls++; return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["解凍", "--pipe-name", name]), new FakeConsole(secrets: [""])));
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["解凍", "--pipe-name", name]), new FakeConsole(secrets: [null])));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(AdminResult.WrongPassword, 1)]
    [InlineData(AdminResult.Locked, 1)]
    [InlineData(AdminResult.Incomplete, 1)]
    [InlineData(AdminResult.PasswordNotSet, 1)]
    [InlineData(AdminResult.Done, 0)]
    public async Task Only_Done_is_exit_code_0_and_the_services_words_are_shown(AdminResult result, int expected)
    {
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, _ => new AdminResponse(result, "words-from-service"), false);
        server.Start();
        var c = new FakeConsole(secrets: ["pw-for-test"]);
        Assert.Equal(expected, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", name]), c));
        Assert.Contains("words-from-service", c.Said);
    }

    [Fact]
    public async Task No_service_is_exit_code_2()
    {
        var c = new FakeConsole(secrets: ["pw-for-test"]);
        Assert.Equal(2, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", UniqueName()]) , c, default));
    }

    [Fact]
    public async Task Setting_a_password_needs_the_new_one_twice_and_sends_the_old_one_only_when_given()
    {
        var name = UniqueName();
        var seen = new List<AdminRequest>();
        await using var server = new AdminPipeServer(name, r => { seen.Add(r); return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        var o = ConfirmFlow.Parse(["パスワード", "--pipe-name", name]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(o, new FakeConsole(secrets: ["", "new-pw-123", "new-pw-124"])));   // the two do not match
        Assert.Empty(seen);
        Assert.Equal(0, await ConfirmFlow.RunAsync(o, new FakeConsole(secrets: ["", "new-pw-123", "new-pw-123"])));
        Assert.Equal(0, await ConfirmFlow.RunAsync(o, new FakeConsole(secrets: ["old-pw-1234", "new-pw-123", "new-pw-123"])));
        Assert.Null(seen[0].Password);
        Assert.Equal("new-pw-123", seen[0].NewPassword);
        Assert.Equal("old-pw-1234", seen[1].Password);
    }

    [Fact]
    public void The_exe_is_found_next_to_the_tray_or_in_the_development_tree_and_not_elsewhere()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\app\tray\CcCanary.Window.exe",
            @"C:\dev\repo\CcCanary.slnx",
            @"C:\dev\repo\src\CcCanary.Window\bin\Debug\net10.0-windows\CcCanary.Window.exe",
        };
        Assert.Equal(@"C:\app\tray\CcCanary.Window.exe", ConfirmExeLocator.Find(@"C:\app\tray\", present.Contains));
        Assert.Equal(@"C:\dev\repo\src\CcCanary.Window\bin\Debug\net10.0-windows\CcCanary.Window.exe",
            ConfirmExeLocator.Find(@"C:\dev\repo\src\CcCanary.Tray\bin\Debug\net10.0-windows\", present.Contains));
        Assert.Null(ConfirmExeLocator.Find(@"C:\elsewhere\x\", present.Contains));
        present.Remove(@"C:\dev\repo\src\CcCanary.Window\bin\Debug\net10.0-windows\CcCanary.Window.exe");
        Assert.Null(ConfirmExeLocator.Find(@"C:\dev\repo\src\CcCanary.Tray\bin\Debug\net10.0-windows\", present.Contains));
    }
}
