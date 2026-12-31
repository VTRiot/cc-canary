using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;

namespace CcCanary.Setup.Tests;

// 1.6.0 stage 1b: the window's side of the hand over.
public class LanguageHandOverTests
{
    private static Ask Put(FreshQuestion question)
    {
        Ask? got = null;
        var console = new DialogConsole(_ => { }, a => { got = a; a.Answer(""); });
        Assert.NotNull(console.ReadFreshLine(question));
        return got!;
    }

    // The five questions of the flow, with English words: the same kind of question in the window, no keys of the black window.
    [Theory]
    [InlineData(FreshKind.Menu, "Number (any other key to stop): ", "")]
    [InlineData(FreshKind.YesNo, "Continue with detection 1?", " (y = yes / any other key = no): ")]
    [InlineData(FreshKind.YesNo, "End all of these processes?", " (y = yes / any other key = no): ")]
    [InlineData(FreshKind.YesNo, "Unfreeze all of these processes?", " (y = yes / any other key = no): ")]
    [InlineData(FreshKind.YesNo, "Continue without freezing this process?", " (y = yes / any other key = no): ")]
    public void The_kind_of_a_question_does_not_depend_on_its_words(FreshKind kind, string text, string keys)
    {
        var ask = Put(new FreshQuestion(kind, text, keys));
        Assert.Equal(kind == FreshKind.Menu ? AskKind.Menu : AskKind.YesNo, ask.Kind);
        Assert.Equal(kind == FreshKind.Menu ? "どれを行いますか" : text, ask.Text);
    }

    [Theory]
    [InlineData(UiLanguage.Japanese, "ja")]
    [InlineData(UiLanguage.English, "en")]
    public async Task The_guide_sends_its_requests_with_the_screens_language(UiLanguage language, string code)
    {
        var name = "CcCanaryGuideLangTest." + Guid.NewGuid().ToString("N");
        var seen = new List<AdminRequest>();
        await using var server = new AdminPipeServer(name, r => { seen.Add(r); return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        var send = GuideModel.SendTo(name);
        using var _ = Words.Use(language);
        var result = await send(new AdminRequest(AdminProtocol.SetPasswordKind, null, "new-password-1234"));
        Assert.Equal(AdminCallKind.Ok, result.Kind);
        var got = Assert.Single(seen);
        Assert.Equal((code, AdminProtocol.SetPasswordKind, "new-password-1234"), (got.Lang, got.Kind, got.NewPassword));
    }

    public static TheoryData<string[]> CommandLines() => new()
    {
        new string[0],
        new[] { "案内" }, new[] { "案内", "--after-setup" }, new[] { "終了" }, new[] { "解凍" }, new[] { "パスワード" },
        new[] { "場所を足す", @"C:\My Data" }, new[] { "場所を外す", @"D:\" },
        new[] { "照合の幅を変える", "1000", "2000", "3000" }, new[] { "照合の幅を戻す" }, new[] { "残る危険を承知で進める" }, new[] { "状態" },
        new[] { "terminate", "--no-elevation-check", "--pipe-name", "x" }, new[] { "何かの語" },
    };

    // Both exes take --lang out first; what is left reads as it did.
    [Theory]
    [MemberData(nameof(CommandLines))]
    public void Every_word_reads_the_same_with_the_language_around_it(string[] words)
    {
        foreach (var args in new[] { (string[])["--lang", "en", .. words], [.. words, "--lang", "ja"] })
        {
            var (language, rest) = LanguageChoice.TakeArgument(args);
            Assert.NotNull(language);
            Assert.Equal(words, rest);
            Assert.Equal(ConfirmFlow.Parse(words), ConfirmFlow.Parse(rest));
            Assert.Equal(StartOptions.Read(StartOptions.Shipped(words)), StartOptions.Read(StartOptions.Shipped(rest)));
        }
    }
}
