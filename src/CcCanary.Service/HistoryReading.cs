using System.Text.Json;
using System.Text.RegularExpressions;
using CcCanary.Core.Ipc;

namespace CcCanary.Service;

// 1.4: reads the detection records for the history answer. It takes none of the engine's locks. One record that fails is that record only.
internal static class HistoryReading
{
    public const int MaxOpened = 200;                       // PROVISIONAL (仮置き)
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxPlaces = 2, MaxPlaceChars = 120, MaxVerdicts = 3, MaxNameChars = 60;   // PROVISIONAL (仮置き)
    private const int Margin = 256;                         // for the counts that grow after the measuring
    private static readonly JsonSerializerOptions FileJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex PidName = new(@"\Apid [0-9]+\z", RegexOptions.CultureInvariant);

    /// <param name="beforeOpen">Tests only: called with each file before it is looked at.</param>
    /// <param name="unwritten">The detections the writer could not put on the disk (it is not in the folder, so it is said by the caller).</param>
    public static HistoryResponse Read(string dir, WatchedSnapshot? watched, DateTimeOffset now, Action<string>? beforeOpen = null, int maxBytes = IpcProtocol.MaxMessageBytes, int unwritten = 0)
    {
        var answer = new HistoryResponse(HistoryResponse.CurrentFormat, true, Array.Empty<HistoryItem>(), 0, 0, watched?.From, watched?.Minutes, now, unwritten);
        string[] files;
        try
        {
            // Only "it is not there" is empty. Directory.Exists says the same for a folder that may not be looked at.
            var kind = File.GetAttributes(dir);
            if ((kind & FileAttributes.ReparsePoint) != 0 || (kind & FileAttributes.Directory) == 0) return answer with { Ok = false };
            files = Directory.GetFileSystemEntries(dir).Where(f => HistoryStore.IsRecordName(Path.GetFileName(f)))
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return answer; }
        catch (Exception e) when (e is not OutOfMemoryException) { return answer with { Ok = false }; }

        var read = new List<HistoryItem>();
        int unreadable = 0;
        foreach (string f in files.Take(MaxOpened))
        {
            try
            {
                beforeOpen?.Invoke(f);
                read.Add(ReadOne(f));
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }   // tidied away after the listing: counted nowhere
            catch (Exception e) when (e is not OutOfMemoryException) { unreadable++; }
        }

        int notShown = Math.Max(0, files.Length - MaxOpened);
        long used = Size(answer) + Margin;
        var items = new List<HistoryItem>();
        foreach (var item in read.OrderByDescending(x => x.At))
        {
            used += Size(item) + 1;
            if (used > maxBytes) break;   // what is shown is the newest ones without a gap
            items.Add(item);
        }
        return answer with { Items = items, NotShown = notShown + read.Count - items.Count, Unreadable = unreadable };
    }

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, IpcProtocol.HistoryJson).Length;

    private static HistoryItem ReadOne(string file)
    {
        if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) throw new InvalidDataException("not a plain file");
        HistoryBody body;
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length > MaxFileBytes) throw new InvalidDataException("too large");
            var bytes = new byte[(int)fs.Length];
            fs.ReadExactly(bytes);
            body = JsonSerializer.Deserialize<HistoryBody>(bytes, FileJson) ?? throw new InvalidDataException("empty");
        }
        return ItemOf(body);
    }

    private static HistoryItem ItemOf(HistoryBody b)
    {
        if (b.Format != 1) throw new InvalidDataException("format");
        DateTimeOffset at = b.StartedAt ?? b.ResumedAt ?? throw new InvalidDataException("no time");
        if (b.SavedAt == default) throw new InvalidDataException("no time of saving");
        var places = b.Places.Take(MaxPlaces).Select(p => Cut(p, MaxPlaceChars)).ToList();
        // every kind first, then the rest in the order of the record
        var chosen = b.Verdicts.Select((v, i) => (v, i)).GroupBy(x => KindOf(x.v.Kind)).Select(g => g.First().i).Take(MaxVerdicts).ToHashSet();
        for (int i = 0; i < b.Verdicts.Count && chosen.Count < MaxVerdicts; i++) chosen.Add(i);
        var verdicts = chosen.Order().Select(i => new HistoryVerdictInfo(KindOf(b.Verdicts[i].Kind), NameOf(b.Verdicts[i].Name))).ToList();

        int terminated = 0, unfrozen = 0, gone = 0, left = 0, frozen = 0, notFrozen = 0, other = Math.Max(0, b.Omitted);
        foreach (var p in b.Parties)
        {
            switch (p.Outcome)
            {
                case StoppedParty.ResolvedTerminated: terminated++; break;
                case StoppedParty.ResolvedUnfrozen: unfrozen++; break;
                case StoppedParty.ResolvedGone: gone++; break;
                case StoppedParty.ResolvedWithoutStopping: left++; break;
                case null: if (p.Frozen) frozen++; else notFrozen++; break;
                default: other++; break;
            }
        }
        return new HistoryItem(at, b.StartedAt is null, b.SavedAt, b.EndedAt, places, b.Places.Count, verdicts, b.Verdicts.Count,
            new HistoryOutcomes(terminated, unfrozen, gone, left, frozen, notFrozen, other), b.AwaitingAck, b.LastRungAt);
    }

    private static string KindOf(string kind) => kind is HistoryFacts.Ai or HistoryFacts.Script ? kind : HistoryFacts.Unknown;

    private static string? NameOf(string? name)
    {
        if (name is null) return null;
        name = name[(name.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
        return name.Length == 0 || PidName.IsMatch(name) ? null : Cut(name, MaxNameChars);
    }

    /// <summary>At most max chars, the middle replaced by "…"; a surrogate pair is not split.</summary>
    internal static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        int head = max / 2, tail = max - 1 - head;
        if (char.IsHighSurrogate(s[head - 1])) head--;
        int from = s.Length - tail;
        if (char.IsLowSurrogate(s[from])) from++;
        return string.Concat(s.AsSpan(0, head), "…", s.AsSpan(from));
    }
}

/// <summary>
/// The reading is one job of its own, not on the pipe's places: a caller waits for it for a short time; while it goes on nobody starts another; an answer made a moment ago is given again.
/// </summary>
internal sealed class HistoryReader
{
    internal static readonly TimeSpan WaitDefault = TimeSpan.FromSeconds(2), ReuseDefault = TimeSpan.FromSeconds(2);   // PROVISIONAL (仮置き)

    private readonly Func<HistoryResponse> _read;
    private readonly TimeSpan _wait, _reuse;
    private readonly Func<TimeSpan> _clock;
    private readonly object _gate = new();
    private Task<HistoryResponse>? _running;
    private HistoryResponse? _last;
    private TimeSpan _lastAt;

    public HistoryReader(Func<HistoryResponse> read, TimeSpan? wait = null, TimeSpan? reuse = null, Func<TimeSpan>? clock = null)
    {
        _read = read;
        _wait = wait ?? WaitDefault;
        _reuse = reuse ?? ReuseDefault;
        _clock = clock ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    public async Task<HistoryResponse> AnswerAsync()
    {
        Task<HistoryResponse> job;
        lock (_gate)
        {
            if (_running is null || _running.IsCompleted)
            {
                if (_last is not null && _clock() - _lastAt <= _reuse) return _last;
                _running = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            job = _running;
        }
        try { return await job.WaitAsync(_wait).ConfigureAwait(false); }
        catch (TimeoutException) { return HistoryResponse.Failed(DateTimeOffset.Now); }
    }

    private HistoryResponse Run()
    {
        HistoryResponse made;
        try { made = _read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { made = HistoryResponse.Failed(DateTimeOffset.Now); }
        lock (_gate) { _last = made; _lastAt = _clock(); }
        return made;
    }
}
