using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Password;

namespace CcCanary.Service.Tests;

// 1.6.0 stage 1b: the service answers each request in its own language.
public class LanguagePerRequestTests
{
    // The password check is asked for the time: that is the inside of the handling of a request, where the answer is made.
    private static AdminCommands Watched(AdminHarness h, Action<UiLanguage> inside) => new(
        new PasswordStore(h.Opt.PasswordFile, iterations: 1000, elapsed: () => { inside(Words.Current); return TimeSpan.Zero; }), h.Engine);

    private static AdminRequest Wrong(string? lang) => new(AdminProtocol.ResetAttributionSettingsKind, "not-the-password", Lang: lang);

    [Fact]
    public async Task Requests_side_by_side_keep_their_own_language()
    {
        using var h = new AdminHarness();
        using var both = new Barrier(2);
        List<UiLanguage> Run(string lang)
        {
            var seen = new List<UiLanguage>();
            var commands = Watched(h, l =>
            {
                if (seen.Count == 0) Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(20)), "the other request did not come in");
                seen.Add(Words.Current);
            });
            Assert.Equal(AdminResult.WrongPassword, commands.Handle(Wrong(lang)).Result);
            return seen;
        }
        var ja = Task.Run(() => Run("ja"));
        var en = Task.Run(() => Run("en"));
        Assert.All(await ja, l => Assert.Equal(UiLanguage.Japanese, l));
        Assert.All(await en, l => Assert.Equal(UiLanguage.English, l));
        Assert.NotEmpty(await ja);
        Assert.NotEmpty(await en);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("fr")]
    public void A_request_without_a_language_is_answered_as_before(string? lang)
    {
        using var h = new AdminHarness();
        using var outside = Words.Use(UiLanguage.English);   // whatever is around: an older screen gets Japanese
        var seen = new List<UiLanguage>();
        var answer = Watched(h, seen.Add).Handle(Wrong(lang));
        Assert.Equal(new AdminResponse(AdminResult.WrongPassword, "パスワードが違います"), answer);
        Assert.NotEmpty(seen);
        Assert.All(seen, l => Assert.Equal(UiLanguage.Japanese, l));
        Assert.Equal(UiLanguage.English, Words.Current);   // nothing leaks out of the request
    }
}
