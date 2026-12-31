using System.Text.Json;
using System.Text.RegularExpressions;

namespace CcCanary.Core.Tests.Language;

/// <summary>A source file, by its path from the repository root with "/".</summary>
internal sealed record Source(string Path, string Text);

/// <summary>A mark: Japanese that is sent, saved or compared, so it stays as written. Count = how many literals in the file say it.</summary>
internal sealed record Mark(string File, string Text, int Count = 1);

/// <summary>The four watch checks, each from its input to a list of problems (empty = passes).</summary>
internal static class Guards
{
    private sealed record Scanned(string Path, List<(string Key, int Line)> Keys, List<Token> Stray, List<string> BadCalls, List<string> Unread);

    // CJK punctuation and kana, the CJK ideographs, the full width and half width forms.
    public static bool IsJapanese(string text) => text.Any(c =>
        ((int)c) is >= 0x3000 and <= 0x30FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0xFF00 and <= 0xFFEF);

    // Splits a file into the keys of Words.T / Words.TC and the Japanese literals that are not one.
    private static Scanned Read(Source source)
    {
        var (t, lost) = SourceScanner.Scan(source.Text);
        var keys = new List<(string, int)>();
        var bad = new List<string>();
        // Fail closed: if the scanner loses its place, Japanese would slip through as code.
        var unread = new List<string>();
        if (lost) unread.Add($"{source.Path}: a literal or a comment does not end (the scanner lost its place)");
        unread.AddRange(t.Where(x => !x.IsLiteral && IsJapanese(x.Text)).Select(x => $"{source.Path}:{x.Line}: Japanese read as code: {x.Text}"));
        var isKey = new HashSet<int>();
        bool Code(int i, string text) => i < t.Count && !t[i].IsLiteral && t[i].Text == text;
        bool Plain(int i) => i < t.Count && t[i] is { IsLiteral: true, HasHoles: false, IsChar: false };
        for (int i = 0; i + 2 < t.Count; i++)
        {
            if (!(Code(i, "Words") && Code(i + 1, ".") && (Code(i + 2, "T") || Code(i + 2, "TC")))) continue;
            int parts = t[i + 2].Text == "TC" ? 2 : 1, first = i + 4, after = first + 2 * parts - 1;
            bool ok = Code(i + 3, "(") && Plain(first) && (parts == 1 || (Code(first + 1, ",") && Plain(first + 2))) && (Code(after, ",") || Code(after, ")"));
            if (!ok)
            {
                bad.Add($"{source.Path}:{t[i].Line}: the key of Words.{t[i + 2].Text} must be written there as one plain literal");
                continue;
            }
            keys.Add((parts == 1 ? t[first].Text : t[first].Text + "|" + t[first + 2].Text, t[first].Line));
            isKey.Add(first);
            if (parts == 2) isKey.Add(first + 2);
        }
        var stray = t.Where((x, i) => x.IsLiteral && !isKey.Contains(i) && IsJapanese(x.Text)).ToList();
        return new Scanned(source.Path, keys, stray, bad, unread);
    }

    private static List<(string Key, JsonElement Value)> Entries(string enJson)
    {
        using var doc = JsonDocument.Parse(enJson);
        return doc.RootElement.EnumerateObject().Select(p => (p.Name, p.Value.Clone())).ToList();
    }

    // The English texts of one entry, or null when the entry has no accepted shape.
    private static List<string>? Forms(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.String) return [v.GetString()!];
        if (v.ValueKind != JsonValueKind.Object) return null;
        var p = v.EnumerateObject().ToList();
        bool ok = p.Count == 2 && p.All(x => x.Name is "one" or "other" && x.Value.ValueKind == JsonValueKind.String) && p[0].Name != p[1].Name;
        return ok ? p.Select(x => x.Value.GetString()!).ToList() : null;
    }

    /// <summary>1. Every key written in the code is in en.json (and is written so that it can be checked).</summary>
    public static List<string> MissingKeys(IEnumerable<Source> sources, string enJson)
    {
        var have = Entries(enJson).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var f in sources.Select(Read))
        {
            problems.AddRange(f.BadCalls);
            problems.AddRange(f.Keys.Where(k => !have.Contains(k.Key)).Select(k => $"{f.Path}:{k.Line}: not in en.json: {k.Key}"));
        }
        return problems;
    }

    /// <summary>2. The {n} of each English are those of its Japanese. Also: no key twice, and only the two shapes.</summary>
    public static List<string> Placeholders(string enJson)
    {
        static string Set(string text) => string.Join(",", Regex.Matches(text.Replace("{{", "").Replace("}}", ""), @"\{(\d+)")
            .Select(m => int.Parse(m.Groups[1].Value)).Distinct().Order());
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in Entries(enJson))
        {
            if (!seen.Add(key)) problems.Add("twice in en.json: " + key);
            if (Forms(value) is not { } forms) { problems.Add("neither a text nor one/other: " + key); continue; }
            string ja = key[(key.IndexOf('|') + 1)..];
            problems.AddRange(forms.Where(f => Set(f) != Set(ja)).Select(f => $"the {{n}} differ: {key} -> {f}"));
        }
        return problems;
    }

    /// <summary>3. No Japanese in the English.</summary>
    public static List<string> JapaneseInEnglish(string enJson) => Entries(enJson)
        .Where(e => (Forms(e.Value) ?? []).Any(IsJapanese)).Select(e => "Japanese in the English of: " + e.Key).ToList();

    /// <summary>4. Japanese outside a key is only in a file not moved yet, or is a listed mark, as many times as listed. An entry that is no longer needed is a problem too.</summary>
    public static List<string> StrayJapanese(IEnumerable<Source> sources, IReadOnlyCollection<string> pending, IReadOnlyCollection<Mark> marks)
    {
        var problems = new List<string>();
        var files = sources.Select(Read).ToDictionary(f => f.Path);
        problems.AddRange(files.Values.SelectMany(f => f.Unread));
        foreach (string p in pending)
        {
            if (!files.TryGetValue(p, out var f) || f.Stray.Count == 0) problems.Add("take it off the not-yet-moved list: " + p);
            if (marks.Any(m => m.File == p)) problems.Add("both not yet moved and with listed marks: " + p);
        }
        foreach (var f in files.Values.Where(f => !pending.Contains(f.Path)))
        {
            var found = f.Stray.GroupBy(x => x.Text).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var (text, at) in found)
            {
                int allowed = marks.Where(m => m.File == f.Path && m.Text == text).Sum(m => m.Count);
                if (at.Count != allowed)
                    problems.Add($"{f.Path}:{string.Join(",", at.Select(x => x.Line))}: \"{text}\" is written {at.Count} time(s) outside Words.T, listed {allowed}");
            }
            problems.AddRange(marks.Where(m => m.File == f.Path && !found.ContainsKey(m.Text)).Select(m => $"listed mark is gone: {f.Path}: {m.Text}"));
        }
        problems.AddRange(marks.Where(m => !files.ContainsKey(m.File)).Select(m => "listed mark of a file that is not there: " + m.File));
        return problems;
    }

    public static string RepoRoot()
    {
        string? d = AppContext.BaseDirectory;
        while (d != null && !File.Exists(System.IO.Path.Combine(d, "CcCanary.slnx"))) d = System.IO.Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("CcCanary.slnx not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Every .cs under src, without the build's own folders.</summary>
    public static List<Source> ProductSources()
    {
        string root = RepoRoot();
        return Directory.EnumerateFiles(System.IO.Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(p => System.IO.Path.GetRelativePath(root, p).Replace('\\', '/'))
            .Where(p => !p.Split('/').Any(part => part is "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .Select(p => new Source(p, File.ReadAllText(System.IO.Path.Combine(root, p))))
            .ToList();
    }

    public static string EnglishJson() => File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "src", "CcCanary.Core", "Language", "en.json"));
}
