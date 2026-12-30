using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

public class NameOrderTests
{
    [Fact]
    public void ComparisonIgnoresCaseByUpperCasing()
    {
        Assert.Equal(0, NameOrder.Instance.Compare("abc", "ABC"));
        // Upper-casing puts "_" (0x5F) after letters; a lower-case ordinal comparison would put it before "a" (0x61).
        Assert.True(NameOrder.Instance.Compare("a", "_") < 0);
        Assert.True(NameOrder.Instance.Compare("1000c", "1000C000") < 0); // a prefix sorts first
    }

    // Fixed examples: does the name sort before (true) or after (false) the first decoy 1000c000?
    [Theory]
    [InlineData(".git", true)]
    [InlineData(".", true)]
    [InlineData("$Recycle.Bin", true)]
    [InlineData("#tmp", true)]
    [InlineData("-x", true)]
    [InlineData("0abc", true)]
    [InlineData("1", true)]
    [InlineData("1000", true)]
    [InlineData("1000c", true)]
    [InlineData("1000B999", true)]
    [InlineData("1000c000", false)]
    [InlineData("1000c000x", false)]
    [InlineData("1000d", false)]
    [InlineData("1abc", false)]
    [InlineData("2", false)]
    [InlineData("9", false)]
    [InlineData("Documents", false)]
    [InlineData("abc", false)]
    [InlineData("_x", false)]
    [InlineData("~x", false)]
    [InlineData("日本語", false)]
    public void WhereExistingNamesSortAgainstTheFirstDecoy(string name, bool before)
    {
        Assert.Equal(before, NameOrder.Instance.Compare(name, DecoyPlan.HeadName(0)) < 0);
        Assert.Equal(before, DecoyPlan.FindNamesBeforeFirstDecoy(new[] { name }).Count == 1);
    }

    [Fact]
    public void FindNamesBeforeFirstDecoyReturnsOnlyTheEarlyOnes()
    {
        var names = new[] { "Documents", ".git", "1000c", "$Recycle.Bin", "abc", "0x", "1000c001" };
        var early = DecoyPlan.FindNamesBeforeFirstDecoy(names);
        Assert.Equal(new[] { ".git", "1000c", "$Recycle.Bin", "0x" }.OrderBy(x => x), early.OrderBy(x => x));
        Assert.False(DecoyPlan.FirstDecoyPrecedes(names));
        Assert.True(DecoyPlan.FirstDecoyPrecedes(new[] { "Documents", "abc", "Pictures" }));
        Assert.True(DecoyPlan.FirstDecoyPrecedes(Array.Empty<string>()));
    }

    // Fixed examples for the tail decoy (full-width z + 1000c000): after letters, kana and kanji.
    [Theory]
    [InlineData("zebra", false)]
    [InlineData("ZZZ", false)]
    [InlineData("日本語", false)]
    [InlineData("あいう", false)]
    [InlineData("가나", false)]
    [InlineData("1000c255", false)]
    public void TheTailDecoySortsAfterOrdinaryNames(string name, bool after)
    {
        Assert.Equal(after, NameOrder.Instance.Compare(name, DecoyPlan.TailName) > 0);
        Assert.Equal(after, DecoyPlan.FindNamesAfterTail(new[] { name }).Count == 1);
    }

    [Fact]
    public void NamesAfterTailAreReported()
    {
        string later = DecoyPlan.FullWidthZ + "9999";
        var after = DecoyPlan.FindNamesAfterTail(new[] { "abc", later, "Documents" });
        Assert.Equal(new[] { later }, after);
    }

    [Fact]
    public void PlanNamesAreFixedAndAscending()
    {
        var plan = DecoyPlan.Create();
        // the names of the head decoys (also the names 1.1.0 gave its head folders)
        var heads = Enumerable.Range(0, DecoyPlan.HeadCount).Select(DecoyPlan.HeadName).ToList();
        Assert.Equal(256, heads.Count);
        Assert.Equal(new[] { "1000c000", DecoyPlan.TailName }, plan.Items.Where(i => i.Kind is DecoyKind.HeadDir or DecoyKind.TailDir).Select(i => i.Rel));
        Assert.Equal(new[] { "1000c000", "1000c000.txt", DecoyPlan.TailName }, plan.TopLevelNames.OrderBy(x => x, NameOrder.Instance));
        Assert.Equal("1000c000", heads[0]);
        Assert.Equal("1000c255", heads[255]);
        Assert.Equal(256, heads.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        for (int i = 1; i < heads.Count; i++) Assert.True(NameOrder.Instance.Compare(heads[i - 1], heads[i]) < 0);

        // the head file sits right after the head folder; the tail is after every head name
        Assert.True(NameOrder.Instance.Compare(heads[0], DecoyPlan.HeadTopFileName) < 0);
        Assert.True(NameOrder.Instance.Compare(DecoyPlan.HeadTopFileName, heads[1]) < 0);
        Assert.Equal("1000c000.txt", DecoyPlan.HeadTopFileName);
        Assert.True(NameOrder.Instance.Compare(heads[255], DecoyPlan.TailName) < 0);
        Assert.Equal(DecoyPlan.FullWidthZ + "1000c000", DecoyPlan.TailName);
    }

    [Fact]
    public void NoPlanNameStartsWithAForbiddenCharacter()
    {
        // docs/05: never start with $ # ! + ~ . or 0 4 c x; only the tail decoy starts with a non-ASCII character
        foreach (var name in DecoyPlan.Create().TopLevelNames)
        {
            char c = name[0];
            Assert.DoesNotContain(c, "$#!+~.04cx");
            Assert.True(c == '1' || c == DecoyPlan.FullWidthZ, name);
            foreach (char ch in name.Skip(1)) Assert.True(ch == '.' || char.IsAsciiLetterOrDigit(ch), name);
        }
    }

    [Fact]
    public void ExtensionsAreAssignedInOrderOverTwelveKinds()
    {
        var files = DecoyPlan.Create().Items.Where(i => i.Kind is DecoyKind.HeadFile or DecoyKind.TailFile).ToList();
        Assert.Equal(256 + 12, files.Count);
        for (int i = 0; i < 256; i++) Assert.Equal("1000c000\\" + DecoyPlan.HeadName(i) + "." + DecoyPlan.Extensions[i % 12], files[i].Rel);
        for (int i = 0; i < 12; i++) Assert.Equal(DecoyPlan.TailName + "\\" + DecoyPlan.TailFileName(i) + "." + DecoyPlan.Extensions[i], files[256 + i].Rel);
        Assert.Equal(12, DecoyPlan.Extensions.Distinct().Count());
        Assert.Equal(new[] { "docx", "xlsx", "pptx", "pdf", "txt", "md", "csv", "jpg", "png", "zip", "json", "sqlite" }, DecoyPlan.Extensions);
    }

    [Fact]
    public void FindConflictsMatchesIgnoringCase()
    {
        var plan = DecoyPlan.Create();
        Assert.Equal(new[] { "1000C000" }, plan.FindConflicts(new[] { "abc", "1000C000" }));
        Assert.Empty(plan.FindConflicts(new[] { "abc", "1000c", "1000c005", "1000c256" }));
    }
}
