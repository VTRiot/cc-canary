using System.Globalization;
using System.Reflection;

namespace CcCanary.Core.Language;

public enum UiLanguage { Japanese, English }

/// <summary>
/// The translation entry point (1.6.0). The Japanese sentence itself is the key; the English is in en.json (embedded).
/// Japanese until someone says otherwise. Never throws: with no English for a key, the Japanese is given back. How to use it: README.md in this folder.
/// </summary>
public static class Words
{
    // A request's language. Closed on dispose, so that work started inside the request (a task, a thread, a timer keeps a copy of the flow) does not keep its language.
    private sealed class Scope(UiLanguage language, EnglishTable? table, Scope? outer) : IDisposable
    {
        public UiLanguage Language { get; } = language;
        public EnglishTable? Table { get; } = table;
        public Scope? Outer { get; } = outer;
        public volatile bool Closed;

        public void Dispose()
        {
            Closed = true;
            if (ReferenceEquals(Scoped.Value, this)) Scoped.Value = Outer;
        }
    }

    private static readonly AsyncLocal<Scope?> Scoped = new();
    private static volatile UiLanguage _process = UiLanguage.Japanese;
    private static readonly Lazy<EnglishTable> Embedded = new(Load);

    public const string EnglishResource = "Language.en.json";

    /// <summary>The language sentences are made in now: the one of the surrounding Use, or else the process's.</summary>
    public static UiLanguage Current => Open()?.Language ?? _process;

    private static Scope? Open()
    {
        var s = Scoped.Value;
        while (s is { Closed: true }) s = s.Outer;
        return s;
    }

    /// <summary>The whole process's language (an exe at its start, or the person changing the setting). The service never calls this.</summary>
    public static void Set(UiLanguage language) => _process = language;

    /// <summary>This language for this flow only, until disposed (the service: one request). Other requests running at the same time are not touched.</summary>
    public static IDisposable Use(UiLanguage language) => Use(language, null);

    // The table is given by the tests only (plural and context without touching en.json); it goes with the scope, so it cannot reach other tests.
    internal static IDisposable Use(UiLanguage language, EnglishTable? table)
    {
        var scope = new Scope(language, table, Scoped.Value);
        Scoped.Value = scope;
        return scope;
    }

    /// <summary>"ja" / "en", as --lang, language.txt and a request carry it.</summary>
    public static string Code(UiLanguage language) => language == UiLanguage.English ? "en" : "ja";

    /// <summary>The sentence in the current language. {0}, {1}... take the arguments; with no argument the text is not a format.</summary>
    public static string T(string ja, params object?[] args) => Say(ja, ja, args);

    /// <summary>The same Japanese with another English: the key in en.json is "context|Japanese".</summary>
    public static string TC(string context, string ja, params object?[] args) => Say(context + "|" + ja, ja, args);

    private static string Say(string key, string ja, object?[]? args)
    {
        var scope = Open();
        if ((scope?.Language ?? _process) == UiLanguage.English && (scope?.Table ?? Embedded.Value).Find(key, IsOne(args)) is { } en)
        {
            try { return Fill(en, args, CultureInfo.InvariantCulture); }
            catch (FormatException) { }
        }
        try { return Fill(ja, args, CultureInfo.CurrentCulture); }
        catch (FormatException) { return ja; }
    }

    private static string Fill(string text, object?[]? args, CultureInfo culture) =>
        args is null || args.Length == 0 ? text : string.Format(culture, text, args);

    // The first number among the arguments chooses between "one" and "other".
    private static bool IsOne(object?[]? args)
    {
        foreach (object? a in args ?? [])
        {
            if (a is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
                return Convert.ToDecimal(a, CultureInfo.InvariantCulture) == 1m;
        }
        return false;
    }

    private static EnglishTable Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EnglishResource);
        return stream is null ? new EnglishTable() : EnglishTable.Read(stream);
    }
}
