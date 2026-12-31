using System.Text;
using System.Text.Json;
using CcCanary.Core.Language;

namespace CcCanary.Core.Settings;

/// <summary>
/// The time values of the attribution rule (which file requests count as "who touched the decoy"): how long before the ring and how long after it (the two widths),
/// and the deadline (how long after the ring the response waits for the record to catch up before it gives up), in milliseconds.
/// They were fixed numbers; the person may now change them in the screen's detail settings (2026-12-11: 0.25 s is a magic number, make it calibratable;
/// 2026-12-12: after width default 0.1 s, and the deadline becomes a setting too, default 3 s).
/// The service owns them, keeps them across restarts and refuses values outside the ranges below.
/// DeadlineMs has a default so that an answer or a file written before it existed reads as "the default deadline" (not 0).
/// </summary>
public sealed record AttributionSettings(int WindowBeforeMs, int WindowAfterMs, int DeadlineMs = AttributionSettings.DefaultDeadlineMs)
{
    public const int DefaultBeforeMs = 2000, DefaultAfterMs = 100, DefaultDeadlineMs = 3000;

    /// <summary>
    /// PROVISIONAL (仮置き): how long after the deadline a broken decoy lock may still be held (the upper bound of a lock = the deadline + this). Basis: the answer waits the deadline for the record, then makes the freeze calls
    /// (a few tens of ms each); 1 s leaves room for them. The lock is normally let go earlier, right after the freeze call. Review when real rings record the time from the deadline to the freeze call.
    /// </summary>
    public const int LockHoldAfterDeadlineMs = 1000;
    /// <summary>
    /// Ranges. Before 100..10000: below 100 ms the opener of a slow tool can fall outside; above 10 s unrelated openers fill the window and every ring becomes "multiple", and the request record is only kept for AttributionBook.EventRetention (30 s).
    /// After 0..2000: the measuring tool's arrival limit is 2 s, so a wider window cannot be used.
    /// The deadline must not be shorter than the after width (the response would give up before the window has closed).
    /// Deadline 500..10000: below 0.5 s a late record (measured up to 2.9 s on a loaded machine) is nearly always missed; above 10 s the freeze comes too late to be worth it (it delays the freeze by up to this much).
    /// </summary>
    public const int MinBeforeMs = 100, MaxBeforeMs = 10000, MinAfterMs = 0, MaxAfterMs = 2000, MinDeadlineMs = 500, MaxDeadlineMs = 10000;

    public static AttributionSettings Default => new(DefaultBeforeMs, DefaultAfterMs);

    public bool IsDefault => WindowBeforeMs == DefaultBeforeMs && WindowAfterMs == DefaultAfterMs && DeadlineMs == DefaultDeadlineMs;

    /// <summary>Null when both values are acceptable, else the reason in words for the person.</summary>
    public static string? Problem(int? before, int? after, int? deadline)
    {
        if (before is not int b || after is not int a || deadline is not int d) return Words.T("前の幅と後の幅と期限の全部を指定してください");
        var bad = new List<string>();
        if (b < MinBeforeMs || b > MaxBeforeMs) bad.Add(Words.T("前の幅は {0}〜{1} ミリ秒（指定: {2}）", MinBeforeMs, MaxBeforeMs, b));
        if (a < MinAfterMs || a > MaxAfterMs) bad.Add(Words.T("後の幅は {0}〜{1} ミリ秒（指定: {2}）", MinAfterMs, MaxAfterMs, a));
        if (d < MinDeadlineMs || d > MaxDeadlineMs) bad.Add(Words.T("期限は {0}〜{1} ミリ秒（指定: {2}）", MinDeadlineMs, MaxDeadlineMs, d));
        if (bad.Count == 0 && d < a) return Words.T("期限は後の幅以上にしてください（後の幅 {0} ミリ秒、期限 {1} ミリ秒）", a, d);   // a deadline shorter than the after width gives up before the window has closed
        return bad.Count == 0 ? null : Words.T("{0} の整数で指定してください", string.Join(Words.TC("範囲の列挙", "、"), bad));
    }

    public string? Problem() => Problem(WindowBeforeMs, WindowAfterMs, DeadlineMs);
}

public enum AttributionSettingsLoadStatus { Ok, Missing, Corrupt }

public sealed record AttributionSettingsLoadResult(AttributionSettingsLoadStatus Status, AttributionSettings Settings, string? Problem);

/// <summary>
/// Keeps the two widths and the deadline in a file of the service's settings folder. Saved by writing a separate file next to it and replacing (the same way as the place list):
/// the old file or the new one is on disk whenever the process dies. A file that is missing, unreadable or out of range gives the defaults and says why.
/// </summary>
public static class AttributionSettingsStore
{
    public const int CurrentFormat = 1;
    // DeadlineMs is absent in a file saved before the deadline became a setting: that reads as the default (not as a corrupt file).
    private sealed record FileForm(int Format, int WindowBeforeMs, int WindowAfterMs, int? DeadlineMs = null);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string TempPathFor(string path) => path + ".new";

    public static void Save(string path, AttributionSettings s)
    {
        string? problem = s.Problem();
        if (problem is not null) throw new ArgumentException("Settings are not usable: " + problem, nameof(s));
        string full = Path.GetFullPath(path);
        string temp = TempPathFor(full);
        string? dir = Path.GetDirectoryName(full);
        if (dir is not null) Directory.CreateDirectory(dir);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new FileForm(CurrentFormat, s.WindowBeforeMs, s.WindowAfterMs, s.DeadlineMs), Options));
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(full)) File.Replace(temp, full, null);
            else File.Move(temp, full);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static AttributionSettingsLoadResult Load(string path)
    {
        var def = AttributionSettings.Default;
        if (!File.Exists(path)) return new(AttributionSettingsLoadStatus.Missing, def, null);
        FileForm? f;
        try { f = JsonSerializer.Deserialize<FileForm>(File.ReadAllBytes(path), Options); }
        catch (JsonException e) { return new(AttributionSettingsLoadStatus.Corrupt, def, e.Message); }
        catch (NotSupportedException e) { return new(AttributionSettingsLoadStatus.Corrupt, def, e.Message); }
        if (f is null) return new(AttributionSettingsLoadStatus.Corrupt, def, "empty");
        if (f.Format != CurrentFormat) return new(AttributionSettingsLoadStatus.Corrupt, def, "format " + f.Format);
        var s = new AttributionSettings(f.WindowBeforeMs, f.WindowAfterMs, f.DeadlineMs ?? AttributionSettings.DefaultDeadlineMs);
        return s.Problem() is { } p ? new(AttributionSettingsLoadStatus.Corrupt, def, p) : new(AttributionSettingsLoadStatus.Ok, s, null);
    }
}
