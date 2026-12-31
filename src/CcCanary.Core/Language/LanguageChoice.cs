using System.Globalization;
using System.Security;

namespace CcCanary.Core.Language;

/// <summary>
/// Which language an exe starts in: --lang, then what the person chose (language.txt), then Windows' display language.
/// The service decides nothing by this: it follows each request.
/// </summary>
public static class LanguageChoice
{
    public const string Argument = "--lang";
    /// <summary>What the installer starts the tray with, so that the language chosen in its first window becomes the app's setting.</summary>
    public const string KeepArgument = "--keep-lang";
    public const string FileName = "language.txt";

    // "ja" or "en" with a line break and some blanks around it. A longer file is not ours.
    private const int LongestFile = 16;

    /// <summary>"ja" / "en" (blanks around and letter case do not matter). Anything else counts as not given.</summary>
    public static UiLanguage? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ja" => UiLanguage.Japanese,
        "en" => UiLanguage.English,
        _ => null,
    };

    /// <param name="argument">The value given to --lang, or null.</param>
    /// <param name="fileContent">What language.txt holds (ReadFile), or null.</param>
    /// <param name="windowsUi">Windows' display language (CultureInfo.CurrentUICulture at the start of the exe).</param>
    public static UiLanguage Decide(string? argument, string? fileContent, CultureInfo windowsUi) =>
        Parse(argument) ?? Parse(fileContent) ?? (windowsUi.TwoLetterISOLanguageName == "ja" ? UiLanguage.Japanese : UiLanguage.English);

    /// <summary>%LOCALAPPDATA%\CC Canary\language.txt.</summary>
    public static string DefaultFilePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CC Canary", FileName);

    /// <summary>The file's text, or null when it is not there, cannot be read or is too long. Never throws.</summary>
    public static string? ReadFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[LongestFile + 1];
            int length = reader.ReadBlock(buffer, 0, buffer.Length);
            return length > LongestFile ? null : new string(buffer, 0, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    /// <summary>Keeps the person's choice. null ("as Windows") takes the file away. False: it could not be done. Never throws.</summary>
    public static bool Save(string path, UiLanguage? choice)
    {
        try
        {
            if (choice is { } language)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, Words.Code(language));
            }
            else File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException) when (choice is null) { return true; }   // no folder, so no file
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>Takes "--lang value" out of a command line, so that the rest can be read as before. The value is not checked here (Decide does).</summary>
    public static (string? Value, string[] Others) TakeArgument(IReadOnlyList<string> args) => Take(args, Argument);

    /// <summary>
    /// Takes "--keep-lang value" out of a command line and keeps the value in the file; the same language as Windows is kept as "as Windows" (no file).
    /// Returns the value (null: not given, or neither "ja" nor "en"; the file is then left alone), also when it could not be kept.
    /// </summary>
    public static (string? Value, string[] Others) TakeAndKeep(IReadOnlyList<string> args, string path, CultureInfo windowsUi)
    {
        var (value, rest) = Take(args, KeepArgument);
        if (Parse(value) is not { } chosen) return (null, rest);
        Save(path, chosen == Decide(null, null, windowsUi) ? null : chosen);
        return (Words.Code(chosen), rest);
    }

    private static (string? Value, string[] Others) Take(IReadOnlyList<string> args, string name)
    {
        string? value = null;
        var rest = new List<string>(args.Count);
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] != name) rest.Add(args[i]);
            else if (i + 1 < args.Count) value = args[++i];
        }
        return (value, rest.ToArray());
    }
}
