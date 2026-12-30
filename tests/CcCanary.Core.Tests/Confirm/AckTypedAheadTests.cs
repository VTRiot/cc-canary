using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Confirm;

// B68: the acknowledgement question takes only what is typed after it is shown.
[Collection("PipeTiming")]
public class AckTypedAheadTests
{
    // A "y" was typed before the question: an ordinary read would return it; a fresh read (typed-ahead input thrown away) returns what the person says now.
    private sealed class TypedAhead(string? fresh) : IConfirmConsole
    {
        public void WriteLine(string text) { }
        public string? ReadLine(string prompt) => "y";
        public string? ReadFreshLine(string prompt) => fresh;
        public string? ReadSecret(string prompt) => "typed-secret-for-typed-ahead-test";
    }

    [Theory]
    [InlineData(null, 0, 1)]   // the typed-ahead input could not be thrown away: no answer
    [InlineData("n", 0, 1)]
    [InlineData("y", 1, 0)]
    public async Task Only_an_answer_typed_after_the_question_acknowledges(string? fresh, int sent, int exit)
    {
        var waiting = new List<DetectionAckInfo> { new(1, "m1", "主が分からない", 1) };
        var acks = new List<AdminRequest>();
        var name = "CcCanaryTypedAheadTest." + Guid.NewGuid().ToString("N");
        await using var server = new AdminPipeServer(name, r =>
        {
            if (r.DetectionId is null) return new AdminResponse(AdminResult.BadRequest, "list", Detections: waiting.ToList());
            acks.Add(r);
            waiting.Clear();
            return new AdminResponse(AdminResult.Done, "done");
        }, false);
        server.Start();

        int code = await ConfirmFlow.RunAsync(ConfirmFlow.Parse([ConfirmFlow.AcknowledgeWord, "--pipe-name", name]), new TypedAhead(fresh));

        Assert.Equal((sent, exit), (acks.Count, code));
    }
}
