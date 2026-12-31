using CcCanary.Core.Confirm;
using CcCanary.Core.Elevation;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

// B57: the confirmation exe says the notice at the head of the password flow, and only there.
[Collection("PipeTiming")]
public class ElevationConfirmTests
{
    private sealed class Recorder : IConfirmConsole
    {
        public readonly List<string> Log = new();   // lines said and prompts, in order
        public void WriteLine(string text) => Log.Add(text);
        public string? ReadLine(string prompt) { Log.Add(prompt); return null; }
        public string? ReadSecret(string prompt) { Log.Add(prompt); return "pw-for-test"; }
    }

    private static string UniqueName() => "CcCanaryElevationTest." + Guid.NewGuid().ToString("N");

    private static async Task<List<string>> Run(string[] words, Func<ElevationVerdict>? read)
    {
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, _ => new AdminResponse(AdminResult.Done, "ok"), false);
        server.Start();
        var c = new Recorder();
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse([.. words, "--pipe-name", name]), c, readElevation: read));
        return c.Log;
    }

    public static TheoryData<ElevationVerdict, string, string> Notices => new()
    {
        { ElevationVerdict.NoPrompt, ElevationWording.NoPromptHeadline, ElevationWording.HowToFix },
        { ElevationVerdict.Unknown, ElevationWording.UnknownHeadline, ElevationWording.HowToFix },
    };

    [Theory]
    [MemberData(nameof(Notices))]
    public async Task The_password_flow_starts_with_the_notice(ElevationVerdict v, string head, string detail)
    {
        var log = await Run(["パスワード"], () => v);
        var plain = await Run(["パスワード"], null);
        Assert.Equal([head, detail, .. plain], log);
    }

    [Fact]
    public async Task A_prompting_setting_adds_nothing()
    {
        Assert.Equal(await Run(["パスワード"], null), await Run(["パスワード"], () => ElevationVerdict.Prompts));
    }

    [Theory]
    [InlineData("終了")]
    [InlineData("解凍")]
    [InlineData("照合の幅を戻す")]
    public async Task Other_operations_do_not_read_or_say_it(string word)
    {
        var reads = 0;
        var log = await Run([word], () => { reads++; return ElevationVerdict.NoPrompt; });
        Assert.Equal(0, reads);
        Assert.DoesNotContain(ElevationWording.NoPromptHeadline, log);
    }
}
