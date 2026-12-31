using System.Text.RegularExpressions;

namespace CcCanary.Core.Tests.Tray;

/// <summary>1.4.1: no words on a screen say 解凍 / 凍結. What still has them are values: arguments of the confirmation exe and what is written in answers and records.</summary>
public sealed class ScreenWordsTests
{
    private static readonly Regex Old = new("解凍|凍結");
    private static readonly Regex LiteralOrComment = new("\"(?:\\\\.|[^\"\\\\])*\"|//");

    // File name -> the literals with an old word that are values, as they stand in the source.
    private static readonly string[] Values =
    [
        "ConfirmArgs.cs|\"解凍\"",                  // the start argument
        "ConfirmFlow.cs|\"解凍\"",                  // the same, read
        "ConfirmFlow.cs|\"（終了 / 解凍 / ",         // names the arguments a person typed wrongly
        "IpcProtocol.cs|\"解凍した\"",              // in answers and records, also of older versions
    ];

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CcCanary.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static IEnumerable<string> Files(string folder, params string[] kinds) =>
        Directory.EnumerateFiles(Path.Combine(Root(), folder), "*", SearchOption.AllDirectories)
            .Where(f => kinds.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"));

    [Fact]
    public void No_literal_of_the_product_says_the_old_words_except_the_values()
    {
        var found = new List<string>();
        int read = 0;
        foreach (var file in Files("src", ".cs", ".xaml"))
        {
            read++;
            foreach (var line in File.ReadAllLines(file))
                foreach (Match m in LiteralOrComment.Matches(line))
                {
                    if (m.Value == "//") break;
                    if (Old.IsMatch(m.Value)) found.Add(Path.GetFileName(file) + "|" + m.Value);
                }
        }
        Assert.True(read > 50, "the scan reads the source: " + read);
        Assert.Contains(found, f => f.StartsWith("IpcProtocol.cs|", StringComparison.Ordinal));   // the scan sees literals
        Assert.DoesNotContain(found, f => !Values.Any(v => f.StartsWith(v, StringComparison.Ordinal)));
    }

    [Fact]
    public void Neither_the_installer_nor_the_guide_to_use_says_them()
    {
        var files = Files(Path.Combine("tools", "install"), ".iss", ".ps1").Append(Path.Combine(Root(), "docs", "使い方.md")).Where(File.Exists).ToList();   // the published copy has no guide
        Assert.True(files.Count >= 3, "files: " + files.Count);
        Assert.Empty(files.SelectMany(f => File.ReadAllLines(f).Where(l => Old.IsMatch(l)).Select(l => Path.GetFileName(f) + ": " + l.Trim())));
    }
}
