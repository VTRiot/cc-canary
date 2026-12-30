using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class PlaceConfirmTests
{
    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Said = new();
        public readonly List<string> Prompts = new();
        private readonly Queue<string?> _secrets;
        public FakeConsole(IEnumerable<string?>? secrets = null) => _secrets = new Queue<string?>(secrets ?? []);
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) { Prompts.Add(prompt); return null; }
        public string? ReadSecret(string prompt) { Prompts.Add(prompt); return _secrets.Count > 0 ? _secrets.Dequeue() : null; }
    }

    [Theory]
    [InlineData("場所を足す", ConfirmMode.AddPlace)]
    [InlineData("add-place", ConfirmMode.AddPlace)]
    [InlineData("場所を外す", ConfirmMode.RemovePlace)]
    [InlineData("REMOVE-PLACE", ConfirmMode.RemovePlace)]
    public void The_word_is_followed_by_the_folder(string word, ConfirmMode expected)
    {
        var o = ConfirmFlow.Parse([word, @"C:\Data\My Folder", "--pipe-name", "p1"]);
        Assert.Null(o.Error);
        Assert.Equal(expected, o.Mode);
        Assert.Equal(@"C:\Data\My Folder", o.Place);
        Assert.Equal("p1", o.PipeName);
    }

    [Theory]
    [InlineData("場所を足す")]
    [InlineData("場所を外す")]
    public void A_place_word_without_a_folder_is_not_understood(string word)
    {
        Assert.NotNull(ConfirmFlow.Parse([word]).Error);
        Assert.NotNull(ConfirmFlow.Parse([word, "--pipe-name", "p"]).Error);
    }

    [Fact]
    public void A_folder_alone_or_a_second_word_is_not_understood()
    {
        Assert.NotNull(ConfirmFlow.Parse([@"C:\Data"]).Error);
        Assert.NotNull(ConfirmFlow.Parse(["場所を足す", @"C:\Data", "終了"]).Error);
        Assert.NotNull(ConfirmFlow.Parse(["終了", "場所を足す", @"C:\Data"]).Error);
    }

    private static string UniqueName() => "CcCanaryConfirmPlaceTest." + Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(ConfirmMode.AddPlace, "場所を足す", AdminProtocol.AddPlaceKind)]
    [InlineData(ConfirmMode.RemovePlace, "場所を外す", AdminProtocol.RemovePlaceKind)]
    public async Task The_folder_and_the_typed_password_go_to_the_service_and_the_password_is_not_said(ConfirmMode mode, string word, string kind)
    {
        var name = UniqueName();
        AdminRequest? seen = null;
        await using var server = new AdminPipeServer(name, r => { seen = r; return new AdminResponse(AdminResult.Done, "ok message", 0); }, false);
        server.Start();
        var c = new FakeConsole(["typed-secret-for-place-test"]);
        var parsed = ConfirmFlow.Parse([word, @"C:\Data\Mine", "--pipe-name", name]);
        Assert.Equal(mode, parsed.Mode);
        int code = await ConfirmFlow.RunAsync(parsed, c);
        Assert.Equal(0, code);
        Assert.Equal(kind, seen!.Kind);
        Assert.Equal(@"C:\Data\Mine", seen.Place);
        Assert.Equal("typed-secret-for-place-test", seen.Password);
        Assert.Contains("ok message", c.Said);
        Assert.DoesNotContain(c.Said.Concat(c.Prompts), s => s.Contains("typed-secret-for-place-test"));
        Assert.Contains(c.Said, s => s.Contains(@"C:\Data\Mine"));   // the person sees which folder is meant
    }

    [Fact]
    public async Task A_refusal_from_the_service_is_shown_and_ends_with_1_and_an_empty_password_sends_nothing()
    {
        var name = UniqueName();
        int calls = 0;
        await using var server = new AdminPipeServer(name, r => { calls++; return new AdminResponse(AdminResult.Refused, "ドライブの根は守る場所にできません"); }, false);
        server.Start();
        var c = new FakeConsole(["pw-for-test"]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["場所を足す", @"C:\", "--pipe-name", name]), c));
        Assert.Contains("ドライブの根は守る場所にできません", c.Said);
        Assert.Equal(1, calls);
        var empty = new FakeConsole([""]);
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["場所を外す", @"C:\Data", "--pipe-name", name]), empty));
        Assert.Equal(1, calls);   // nothing was sent
    }

    [Fact]
    public void The_trays_command_line_names_the_operation_and_the_folder_in_quotes_and_never_a_password()
    {
        Assert.Equal("場所を足す \"C:\\Data\\My Folder\"", ConfirmArgs.ForPlace(ConfirmMode.AddPlace, @"C:\Data\My Folder"));
        Assert.Equal("場所を外す \"C:\\Data\"", ConfirmArgs.ForPlace(ConfirmMode.RemovePlace, @"C:\Data\"));   // a trailing backslash would eat the closing quote
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForPlace(ConfirmMode.Terminate, @"C:\Data"));
        Assert.Throws<ArgumentException>(() => ConfirmArgs.ForPlace(ConfirmMode.AddPlace, "C:\\Da\"ta"));
    }

    [Fact]
    public void The_tray_s_command_line_is_read_back_by_the_exe_as_the_same_folder()
    {
        // what Windows hands the exe: split like the C runtime does (quotes group, a backslash before a quote escapes it)
        string cmd = ConfirmArgs.ForPlace(ConfirmMode.AddPlace, @"C:\Data\My Folder\");
        var args = SplitLikeWindows(cmd);
        var o = ConfirmFlow.Parse(args.ToArray());
        Assert.Null(o.Error);
        Assert.Equal(@"C:\Data\My Folder", o.Place);
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static string[] SplitByWindows(string arguments)
    {
        var list = CommandLineToArgvW("x.exe " + arguments, out int n);
        Assert.NotEqual(IntPtr.Zero, list);
        try { return [.. Enumerable.Range(1, n - 1).Select(i => System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(list, i * IntPtr.Size))!)]; }
        finally { LocalFree(list); }
    }

    // Q: is a drive this test only writes about: the words are built and read back, the disk is never asked.
    [Theory]
    [InlineData(@"Q:\", @"Q:\")]
    [InlineData(@"q:\", @"q:\")]
    [InlineData(@"Q:\\\", @"Q:\")]
    [InlineData(@"\\?\Q:\", @"\\?\Q:\")]
    [InlineData(@"Q:\Data\", @"Q:\Data")]
    [InlineData(@"Q:\My Folder\Sub", @"Q:\My Folder\Sub")]
    public void A_drive_root_keeps_its_backslash_through_the_command_line(string chosen, string received)
    {
        foreach (var mode in new[] { ConfirmMode.AddPlace, ConfirmMode.RemovePlace })
        {
            string line = ConfirmArgs.ForPlace(mode, chosen);
            foreach (var args in new[] { SplitByWindows(line), SplitLikeWindows(line).ToArray() })
            {
                Assert.Equal(2, args.Length);
                var o = ConfirmFlow.Parse(args);
                Assert.Null(o.Error);
                Assert.Equal(mode, o.Mode);
                Assert.Equal(received, o.Place);
            }
        }
    }

    private static List<string> SplitLikeWindows(string s)
    {
        var res = new List<string>(); var cur = new System.Text.StringBuilder(); bool inQ = false, any = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '\\')
            {
                int n = 0; while (i < s.Length && s[i] == '\\') { n++; i++; }
                if (i < s.Length && s[i] == '"') { cur.Append('\\', n / 2); if (n % 2 == 1) { cur.Append('"'); any = true; continue; } i--; continue; }
                cur.Append('\\', n); any = true; i--; continue;
            }
            if (ch == '"') { inQ = !inQ; any = true; continue; }
            if (ch == ' ' && !inQ) { if (any) { res.Add(cur.ToString()); cur.Clear(); any = false; } continue; }
            cur.Append(ch); any = true;
        }
        if (any) res.Add(cur.ToString());
        return res;
    }
}
