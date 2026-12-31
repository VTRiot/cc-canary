using System.Globalization;
using System.Text;
using CcCanary.Core.Language;

namespace CcCanary.Core.Tests.Language;

public sealed class LanguageChoiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ccc-lang-").FullName;

    public void Dispose()
    {
        foreach (string f in Directory.GetFiles(_dir)) File.Delete(f);
        Directory.Delete(_dir);
    }

    private string Written(string content, Encoding? encoding = null)
    {
        string path = Path.Combine(_dir, LanguageChoice.FileName);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(false));
        return path;
    }

    [Theory]
    [InlineData("en", "ja", "ja-JP", UiLanguage.English)]      // the argument first
    [InlineData("ja", "en", "en-US", UiLanguage.Japanese)]
    [InlineData(null, "en", "ja-JP", UiLanguage.English)]      // then the file
    [InlineData("fr", "ja", "en-US", UiLanguage.Japanese)]     // an argument that is neither counts as none
    [InlineData(null, null, "ja-JP", UiLanguage.Japanese)]     // then Windows
    [InlineData(null, null, "ja", UiLanguage.Japanese)]
    [InlineData(null, null, "en-US", UiLanguage.English)]
    [InlineData(null, null, "de-DE", UiLanguage.English)]
    [InlineData("", "francais", "ko-KR", UiLanguage.English)]
    [InlineData(null, " EN\r\n", "ja-JP", UiLanguage.English)]
    public void Argument_then_file_then_Windows(string? argument, string? content, string culture, UiLanguage expected) =>
        Assert.Equal(expected, LanguageChoice.Decide(argument, content, CultureInfo.GetCultureInfo(culture)));

    [Theory]
    [InlineData("en")]
    [InlineData("en\r\n")]
    public void A_good_file_is_read_with_or_without_a_mark_of_the_encoding(string content)
    {
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode })
            Assert.Equal(UiLanguage.English, LanguageChoice.Parse(LanguageChoice.ReadFile(Written(content, encoding))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("english")]
    [InlineData("en ja")]
    [InlineData("\0\0\0")]
    [InlineData("en                                                                ")]
    public void A_broken_file_counts_as_none(string content) => Assert.Null(LanguageChoice.Parse(LanguageChoice.ReadFile(Written(content))));

    [Fact]
    public void A_file_that_is_not_there_or_cannot_be_read_gives_null()
    {
        Assert.Null(LanguageChoice.ReadFile(Path.Combine(_dir, "none.txt")));
        Assert.Null(LanguageChoice.ReadFile(Path.Combine(_dir, "no-folder", "language.txt")));
        Assert.Null(LanguageChoice.ReadFile(_dir));   // a folder
        Assert.Null(LanguageChoice.ReadFile(""));
        Assert.Null(LanguageChoice.ReadFile("a\0b"));
        string path = Written("en");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Null(LanguageChoice.ReadFile(path));
    }

    [Fact]
    public void The_argument_is_taken_out_and_the_rest_stays()
    {
        static void Check(string[] args, string? value, params string[] others)
        {
            var taken = LanguageChoice.TakeArgument(args);
            Assert.Equal(value, taken.Value);
            Assert.Equal(others, taken.Others);
        }
        Check([], null);
        Check(["終了"], null, "終了");
        Check(["--lang", "en", "終了"], "en", "終了");
        Check(["場所を足す", @"C:\x", "--lang", "ja"], "ja", "場所を足す", @"C:\x");
        Check(["終了", "--lang"], null, "終了");
        Check(["--lang", "en", "--lang", "ja"], "ja");
    }

    [Fact]
    public void The_file_is_in_the_local_folder_of_the_product() =>
        Assert.EndsWith(Path.Combine("CC Canary", "language.txt"), LanguageChoice.DefaultFilePath());

    [Fact]
    public void The_choice_is_saved_as_its_code_and_as_Windows_takes_the_file_away()
    {
        string path = Path.Combine(_dir, LanguageChoice.FileName);
        Assert.True(LanguageChoice.Save(path, UiLanguage.English));
        Assert.Equal("en", File.ReadAllText(path));
        Assert.True(LanguageChoice.Save(path, UiLanguage.Japanese));
        Assert.Equal("ja", File.ReadAllText(path));
        Assert.True(LanguageChoice.Save(path, null));
        Assert.False(File.Exists(path));
        Assert.True(LanguageChoice.Save(path, null));
        Assert.True(LanguageChoice.Save(Path.Combine(_dir, "no-folder", "language.txt"), null));
    }

    [Fact]
    public void A_choice_that_cannot_be_saved_says_so_and_does_not_throw()
    {
        Assert.False(LanguageChoice.Save(_dir, UiLanguage.English));   // a folder stands there
        Assert.False(LanguageChoice.Save(_dir, null));
        Assert.False(LanguageChoice.Save("a\0b", UiLanguage.English));
    }
}
