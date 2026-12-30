using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Confirm;

// On the first time there is no present password: asking for it made a person type the new one there.
[Collection("PipeTiming")]
public class FirstPasswordTests
{
    private sealed class Typing : IConfirmConsole
    {
        public readonly List<string> Asked = new();
        public void WriteLine(string text) { }
        public string? ReadLine(string prompt) => throw new InvalidOperationException("asked");
        public string? ReadSecret(string prompt) { Asked.Add(prompt); return Asked.Count.ToString(); }   // never two alike: the flow ends before anything is sent
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(null, true)]
    public async Task The_present_password_is_asked_for_only_when_there_may_be_one(bool? set, bool asked)
    {
        var name = "CcCanaryFirstPw." + Guid.NewGuid().ToString("N");
        await using var server = new StatusPipeServer(name, () => new StatusResponse(default, ServiceCondition.Watching, default, [], "v", DateTimeOffset.UtcNow, PasswordSet: set), restrictToLogonUsers: false);
        server.Start();
        var c = new Typing();
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["パスワード"]), c, statusPipe: name));
        Assert.Equal(asked ? 3 : 2, c.Asked.Count);
        Assert.Equal(asked, c.Asked[0].Contains("今の"));
    }
}
