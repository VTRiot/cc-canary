using System.Text;
using CcCanary.Core.Language;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Language;

// No test here but the last class sets the process language: the other tests run beside these and expect Japanese.
public sealed class WordsTests
{
    private static EnglishTable Table(string json) => EnglishTable.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    private static readonly EnglishTable Sample = Table("""
        {
          "検知 {0} 件": { "one": "{0} detection", "other": "{0} detections" },
          "{0} を {1} 件消しました": { "one": "Removed {1} file from {0}", "other": "Removed {1} files from {0}" },
          "開く": "Open",
          "状態|開く": "Opened",
          "壊れ {0}": "broken {1}",
          "{そのまま}": "{as is}"
        }
        """);

    [Fact]
    public void Japanese_is_the_start_and_reads_as_before()
    {
        Assert.Equal(UiLanguage.Japanese, Words.Current);
        Assert.Equal("見張り中", TrayWording.For(ServiceCondition.Watching));
        Assert.Equal("検知 2 件", Words.T("検知 {0} 件", 2));
        Assert.Equal($"時刻 {new DateTime(2026, 1, 2):g}", Words.T("時刻 {0:g}", new DateTime(2026, 1, 2)));
    }

    [Fact]
    public void English_comes_from_the_embedded_table()
    {
        using var _ = Words.Use(UiLanguage.English);
        Assert.Equal("Watching", TrayWording.For(ServiceCondition.Watching));
        Assert.Equal("CC Canary: Not running", TrayWording.TooltipFor(ServiceCondition.Disconnected));
        foreach (var c in Enum.GetValues<ServiceCondition>())
        {
            Assert.False(Guards.IsJapanese(TrayWording.For(c)), c.ToString());
            Assert.InRange(TrayWording.TooltipFor(c).Length, 1, 127);
        }
    }

    [Theory]
    [InlineData(0, "0 detections")]
    [InlineData(1, "1 detection")]
    [InlineData(2, "2 detections")]
    public void One_and_other(int n, string expected)
    {
        using var _ = Words.Use(UiLanguage.English, Sample);
        Assert.Equal(expected, Words.T("検知 {0} 件", n));
        Assert.Equal(expected, Words.T("検知 {0} 件", (long)n));
    }

    [Fact]
    public void The_first_number_chooses_even_after_a_text_and_the_order_may_change()
    {
        using var _ = Words.Use(UiLanguage.English, Sample);
        Assert.Equal("Removed 1 file from C:", Words.T("{0} を {1} 件消しました", "C:", 1));
        Assert.Equal("Removed 3 files from C:", Words.T("{0} を {1} 件消しました", "C:", 3));
    }

    [Fact]
    public void Context_gives_another_English_for_the_same_Japanese()
    {
        using (Words.Use(UiLanguage.English, Sample))
        {
            Assert.Equal("Open", Words.T("開く"));
            Assert.Equal("Opened", Words.TC("状態", "開く"));
        }
        Assert.Equal("開く", Words.TC("状態", "開く"));
    }

    [Fact]
    public void With_nothing_usable_in_English_the_Japanese_is_given_and_nothing_throws()
    {
        using var _ = Words.Use(UiLanguage.English, Sample);
        Assert.Equal("辞書に無い 5", Words.T("辞書に無い {0}", 5));
        Assert.Equal("壊れ 1", Words.T("壊れ {0}", 1));
        Assert.Equal("{as is}", Words.T("{そのまま}"));   // no argument: not a format
        Assert.Equal("括弧 { {0}", Words.T("括弧 { {0}", 1));   // a broken format in the Japanese itself
        foreach (string broken in new[] { "", "{", "[]", "{ \"開く\": 3 }" })
        {
            using var inner = Words.Use(UiLanguage.English, Table(broken));
            Assert.Equal("開く", Words.T("開く"));
        }
    }

    [Fact]
    public void Use_nests_and_gives_back_what_was_there()
    {
        using (Words.Use(UiLanguage.English))
        {
            using (Words.Use(UiLanguage.Japanese)) Assert.Equal(UiLanguage.Japanese, Words.Current);
            Assert.Equal(UiLanguage.English, Words.Current);
        }
        Assert.Equal(UiLanguage.Japanese, Words.Current);
    }

    [Fact]
    public async Task Requests_side_by_side_do_not_mix()
    {
        const int count = 64;
        int arrived = 0;
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Request(int i)
        {
            var language = i % 2 == 0 ? UiLanguage.English : UiLanguage.Japanese;
            string expected = i % 2 == 0 ? "Watching" : "見張り中";
            using var _ = Words.Use(language);
            if (Interlocked.Increment(ref arrived) == count) all.SetResult();
            await all.Task;   // every request is inside its own scope now
            bool ok = Words.T("見張り中") == expected;
            await Task.Yield();
            return ok && Words.T("見張り中") == expected && await Task.Run(() => Words.T("見張り中") == expected);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() => Request(i))));
        Assert.All(results, Assert.True);
        Assert.Equal(UiLanguage.Japanese, Words.Current);
    }

    [Fact]
    public async Task Work_that_outlives_its_request_does_not_keep_the_language()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<UiLanguage> later;
        using (Words.Use(UiLanguage.English))
        {
            later = Task.Run(async () => { await ended.Task; return Words.Current; });
        }
        ended.SetResult();
        Assert.Equal(UiLanguage.Japanese, await later);
    }
}

[CollectionDefinition(nameof(ProcessLanguageCollection), DisableParallelization = true)]
public sealed class ProcessLanguageCollection;

[Collection(nameof(ProcessLanguageCollection))]
public sealed class ProcessLanguageTests
{
    [Fact]
    public async Task Set_is_for_the_whole_process_and_Use_goes_over_it()
    {
        try
        {
            await Task.Run(() => Words.Set(UiLanguage.English));
            Assert.Equal("Watching", Words.T("見張り中"));
            using (Words.Use(UiLanguage.Japanese)) Assert.Equal("見張り中", Words.T("見張り中"));
        }
        finally { Words.Set(UiLanguage.Japanese); }
    }
}
