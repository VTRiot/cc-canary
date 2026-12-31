using System.Text.Json;

namespace CcCanary.Core.Language;

/// <summary>
/// The English of en.json. An entry is a text, or {"one": "...", "other": "..."}. A broken table must not stop the product:
/// what cannot be read is left out, and the Japanese is shown (the tests check the file).
/// </summary>
internal sealed class EnglishTable
{
    private readonly Dictionary<string, (string Other, string? One)> _entries = new(StringComparer.Ordinal);

    public string? Find(string key, bool one) => _entries.TryGetValue(key, out var e) ? (one ? e.One ?? e.Other : e.Other) : null;

    public static EnglishTable Read(Stream json)
    {
        var table = new EnglishTable();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) table._entries[p.Name] = (p.Value.GetString()!, null);
                else if (p.Value.ValueKind == JsonValueKind.Object && Text(p.Value, "other") is { } other) table._entries[p.Name] = (other, Text(p.Value, "one"));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException) { }
        return table;
    }

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
