namespace CcCanary.Core.Tests.Language;

/// <summary>The four watch checks of the dictionary, on the product, and each on a broken input that it must catch.</summary>
public sealed class DictionaryGuardTests
{
    private const string Ok = """{ "見張り中": "Watching", "検知 {0} 件": { "one": "{0} detection", "other": "{0} detections" }, "履歴|件": "items" }""";

    private static Source Cs(string text, string path = "src/a.cs") => new(path, text);

    private static void None(List<string> problems) => Assert.True(problems.Count == 0, string.Join("\n", problems));

    [Fact]
    public void Every_key_of_the_product_is_in_en_json() => None(Guards.MissingKeys(Guards.ProductSources(), Guards.EnglishJson()));

    [Fact]
    public void The_placeholders_of_en_json_match() => None(Guards.Placeholders(Guards.EnglishJson()));

    [Fact]
    public void En_json_has_no_Japanese_in_the_English() => None(Guards.JapaneseInEnglish(Guards.EnglishJson()));

    [Fact]
    public void Japanese_outside_the_keys_is_only_where_allowed() =>
        None(Guards.StrayJapanese(Guards.ProductSources(), JapaneseAllowList.NotMovedYet, JapaneseAllowList.Marks));

    [Theory]
    [InlineData("""var a = Words.T("見張り中"); var b = Words.T("検知 {0} 件", n); var c = Words.TC("履歴", "件");""")]
    [InlineData("""var a = $"<{Words.T("見張り中")}>"; // Words.T("コメントの中") """)]
    public void Keys_that_are_there_pass(string code) => None(Guards.MissingKeys([Cs(code)], Ok));

    [Theory]
    [InlineData("""var a = Words.T("辞書に無い文");""")]
    [InlineData("""var a = Words.TC("別の文脈", "件");""")]
    [InlineData("""var a = $"x {Words.T("辞書に無い文")} y";""")]
    [InlineData("""var a = Words.T(someVariable);""")]
    [InlineData("""var a = Words.T("見張り" + "中");""")]
    [InlineData("""var a = Words.T($"検知 {n} 件");""")]
    [InlineData("""var a = list.Select(Words.T);""")]
    public void A_missing_or_unreadable_key_is_caught(string code) => Assert.NotEmpty(Guards.MissingKeys([Cs(code)], Ok));

    [Fact]
    public void Good_placeholders_pass() => None(Guards.Placeholders(Ok));

    [Theory]
    [InlineData("""{ "検知 {0} 件": "detections" }""")]
    [InlineData("""{ "{0} と {1}": "{0} and {0}" }""")]
    [InlineData("""{ "見張り中": "Watching {0}" }""")]
    [InlineData("""{ "検知 {0} 件": { "one": "one detection", "other": "{0} detections" } }""")]
    [InlineData("""{ "検知 {0} 件": { "other": "{0} detections" } }""")]
    [InlineData("""{ "見張り中": 1 }""")]
    [InlineData("""{ "見張り中": "Watching", "見張り中": "Watching" }""")]
    public void A_broken_entry_is_caught(string json) => Assert.NotEmpty(Guards.Placeholders(json));

    [Theory]
    [InlineData("""{ "見張り中": "見張り中" }""")]
    [InlineData("""{ "見張り中": "Watching。" }""")]
    [InlineData("""{ "検知 {0} 件": { "one": "{0} detection", "other": "{0} 件" } }""")]
    public void Japanese_in_the_English_is_caught(string json) => Assert.NotEmpty(Guards.JapaneseInEnglish(json));

    private const string Marked = """"
        // 注釈の日本語 "引用"
        /* ブロック "注釈" */
        #region 見出し
        const string Role = "主";
        bool b = x == "主" || y == Words.T("見張り中") || c == '"';
        string s = @"C:\a ""b""" + """ 'raw' """ + $"{n:N0} {(n > 1 ? "s" : "")} {{}}";
        """";

    [Fact]
    public void Listed_marks_pass_and_comments_do_not_count() => None(Guards.StrayJapanese([Cs(Marked)], [], [new("src/a.cs", "主", 2)]));

    [Theory]
    [InlineData("var t = \"直書き\";")]
    [InlineData("var t = $\"{n} 件\";")]
    [InlineData("var t = $\"{(n > 1 ? \"件\" : \"\")}\";")]
    [InlineData("var t = $\"{when:M月d日}\";")]
    [InlineData("var t = @\"C:\\a \"\"囮\"\"\";")]
    [InlineData("var t = \"\"\"\n    直書き\n    \"\"\";")]
    [InlineData("var t = '。';")]
    [InlineData("var t = \"\\xFF5A\";")]
    [InlineData("var u = \"//\"; var t = \"直書き\";")]
    [InlineData("var again = \"主\";")]
    public void One_more_Japanese_literal_is_caught(string added) =>
        Assert.Single(Guards.StrayJapanese([Cs(Marked + "\n" + added)], [], [new("src/a.cs", "主", 2)]));

    [Theory]
    [InlineData("var t = \"x;")]
    [InlineData("/* x")]
    [InlineData("var t = \"\"\"\n x")]
    [InlineData("var 名前 = 1;")]   // Japanese outside any literal: what a lost scanner would see
    public void A_source_the_scanner_cannot_read_is_a_problem(string code) => Assert.NotEmpty(Guards.StrayJapanese([Cs(code)], [], []));

    [Fact]
    public void Lists_that_are_no_longer_true_are_caught()
    {
        var clean = Cs("""var a = Words.T("見張り中");""");
        Assert.NotEmpty(Guards.StrayJapanese([clean], ["src/a.cs"], []));
        Assert.NotEmpty(Guards.StrayJapanese([clean], ["src/gone.cs"], []));
        Assert.NotEmpty(Guards.StrayJapanese([clean], [], [new("src/a.cs", "主")]));
        Assert.NotEmpty(Guards.StrayJapanese([clean], [], [new("src/gone.cs", "主")]));
        Assert.NotEmpty(Guards.StrayJapanese([Cs("var a = \"主\";")], ["src/a.cs"], [new("src/a.cs", "主")]));
    }
}
