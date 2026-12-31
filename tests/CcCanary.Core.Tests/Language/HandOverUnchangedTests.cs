using System.Text;
using System.Text.Json;
using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Language;

// 1.6.0 stage 1b: what must not move while the language is handed over. Written and passed before the change.
public class HandOverUnchangedTests
{
    private static string Json(AdminRequest r) => Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(r, IpcProtocol.Json));

    [Fact]
    public void A_request_without_a_language_is_written_as_before()
    {
        const string head = "{\"Kind\":\"k\",\"Password\":\"p\",\"NewPassword\":null,\"Place\":null,\"WindowBeforeMs\":null,\"WindowAfterMs\":null,\"DeadlineMs\":null,\"DetectionId\":null,\"Mark\":null,\"GoOnMark\":null";
        Assert.Equal(head + "}", Json(new AdminRequest("k", "p")));
        Assert.Equal(head + ",\"Shown\":[{\"Pid\":7,\"StartedAt\":\"2026-12-31T01:02:03+00:00\"}]}",
            Json(new AdminRequest("k", "p", Shown: [new ShownParty(7, new DateTimeOffset(2026, 12, 31, 1, 2, 3, TimeSpan.Zero))])));
    }

    // Every mix of the four marks, with either separator: the words are those of 1.5.4.
    [Fact]
    public void The_words_of_the_acknowledgement_are_those_of_before()
    {
        const string owner = "囮に触ったプロセスが分かっていない", origin = "囮に触ったプロセスは分かっているが、その元が分かっていない", unseen = "見えていない通知がある";
        const string advice = "。フリーズできなかったプロセスは、動き続けているかもしれません。ファイルが消え続けるときは、使っている AI やターミナルを閉じるか、パソコンを再起動してください";
        for (int mix = 0; mix < 16; mix++)
            foreach (var separator in new[] { "、", "・" })
                foreach (int notStopped in new[] { 0, 3 })
                {
                    var marks = new[] { "主が分からない", "見えていない通知がある", "主が終わっていて元も分からない", "止めきれなかった相手が居る" }.Where((_, i) => (mix & (1 << i)) != 0);
                    var d = new DetectionAckInfo(4, "m", string.Join(separator, marks), 2, notStopped);
                    var parts = new List<string>();
                    if ((mix & 1) != 0) parts.Add(owner);
                    if ((mix & 4) != 0) parts.Add(origin);
                    if ((mix & 2) != 0) parts.Add(unseen);
                    string? others = parts.Count == 0 ? null : string.Join("か、", parts);
                    string? left = (mix & 8) == 0 ? null : "フリーズできなかったプロセスが少なくとも " + Math.Max(1, notStopped) + " 件居る";
                    string? joined = others is null ? left : left is null ? others : others + "うえ、" + left;
                    Assert.Equal((joined ?? owner) + "ため", AckWording.Because([d]));
                    Assert.Equal(joined ?? owner, AckWording.Reasons(d));
                    var line = "検知 4：" + (joined ?? owner) + "（フリーズの対象にしたプロセス 2 件。フリーズを確かめられなかったプロセスも含む）";
                    Assert.Equal(line, AckWording.Line(d, advice: false));
                    Assert.Equal(line + ((mix & 8) != 0 ? advice : ""), AckWording.Line(d));
                }
    }
}
