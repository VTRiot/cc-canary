using System.Globalization;
using System.Text;

namespace CcCanary.Core.Tray;

/// <summary>
/// 1.4: a path or a program name from a record, made safe to draw: what could break the line, turn the reading order or hide characters
/// (control and format characters, line and paragraph separators, a surrogate without its pair) is shown as "▯".
/// </summary>
public static class SafeText
{
    public const string Mark = "▯";

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var made = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            // false: a surrogate without its pair
            if (!Rune.TryGetRuneAt(text, i, out var rune)) { made.Append(Mark); i++; continue; }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) made.Append(Mark);
            else made.Append(text, i, rune.Utf16SequenceLength);
            i += rune.Utf16SequenceLength;
        }
        return made.ToString();
    }
}
