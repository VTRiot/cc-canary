using System.Text;
using System.Text.Json;

namespace CcCanary.Service;

/// <summary>
/// B72: one frozen process as it is kept on disk until a person has decided about it. StartFileTime is the OS's own (the identity that was put in the job);
/// RowStartFileTime is the start time of the row on the screen. Jobs are the names of every job that may hold it.
/// </summary>
internal sealed record StoppedRow(string Name, int Pid, long StartFileTime, long RowStartFileTime, string Role, bool Frozen, string? Note, bool IdentityUnconfirmed, IReadOnlyList<string>? Jobs);

/// <summary>OnGuard: the places that were on guard after a ring (P6) when the list was written: their own file may not have said so yet.</summary>
internal sealed record StoppedFileBody(int Format, IReadOnlyList<StoppedRow>? Rows, IReadOnlyList<string>? OnGuard);

internal enum StoppedLoadStatus { Ok, Missing, Corrupt, Unreadable }

/// <summary>The file of the frozen processes (in the settings folder, which only SYSTEM and administrators write).</summary>
internal static class StoppedStore
{
    private const int CurrentFormat = 1;

    /// <summary>Writes the list (a temporary file, then put in place, so a half-written list is never read). No rows = the file is removed.</summary>
    public static void Save(string path, IReadOnlyList<StoppedRow> rows, IReadOnlyList<string> onGuard)
    {
        if (rows.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new StoppedFileBody(CurrentFormat, rows, onGuard))));
                fs.Flush(true);
            }
            File.Move(temp, path, true);
        }
        catch
        {
            // only our own temporary file; the previous list was not touched
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static (StoppedLoadStatus Status, StoppedFileBody Body, string? Problem) Load(string path)
    {
        var none = new StoppedFileBody(CurrentFormat, Array.Empty<StoppedRow>(), null);
        try
        {
            var body = JsonSerializer.Deserialize<StoppedFileBody>(File.ReadAllBytes(path));
            if (body is not { Format: CurrentFormat, Rows: { } rows } || rows.Any(r => r is null || r.Name is null || r.Role is null || r.Pid <= 0 || !IsTime(r.StartFileTime) || !IsTime(r.RowStartFileTime) || r.Jobs?.Any(j => j is null) == true))
                return (StoppedLoadStatus.Corrupt, none, "not a list of this format");
            return (StoppedLoadStatus.Ok, body, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (StoppedLoadStatus.Missing, none, null); }
        catch (JsonException e) { return (StoppedLoadStatus.Corrupt, none, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (StoppedLoadStatus.Unreadable, none, e.Message); }
    }

    private static bool IsTime(long fileTime) => fileTime > 0 && fileTime < DateTime.MaxValue.ToFileTimeUtc() - TimeSpan.TicksPerDay;
}
