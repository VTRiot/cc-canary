using CcCanary.Core.Decoys;
using CcCanary.Core.Places;

namespace CcCanary.Core.Watch;

public enum ChangeKind { Deleted, Renamed, Changed }

/// <summary>A change notice for a decoy. Rel is relative to the guarded folder (backslashes). For a rename OldRel is the name before, and Rel is whichever of the two names is a decoy's (the new one if both are). Timestamp is a Stopwatch tick count.</summary>
public sealed record DecoyChange(string Rel, string? OldRel, ChangeKind Kind, long Timestamp);

/// <summary>
/// Change notices (FileSystemWatcher) for the decoys of one guarded folder: deleted, renamed, written. Anything that is not a decoy in the ledger is ignored,
/// as is a "changed" notice for a decoy folder (the OS sends one whenever something inside changes; the inside item has its own notice).
/// When the OS could not keep up (buffer overflow) or the watch broke, Failed is raised: notices were lost, so the caller must treat it as "something may have happened".
/// A drive root is never watched as a whole tree: one watch per decoy folder, plus one watch of the root itself that is not recursive and hears folder names only
/// (the decoy folders being deleted, renamed or made). Nothing else in the drive is heard, and RealDeleted is never raised there.
/// </summary>
public sealed class ChangeWatcher : IDisposable
{
    private readonly FileSystemWatcher _fsw;   // the place; for a drive root: the root itself, direct child folder names only
    private readonly Dictionary<string, FileSystemWatcher> _folders = new(StringComparer.OrdinalIgnoreCase);   // a drive root: one per decoy folder that is there (guarded by itself)
    private readonly bool _atRoot;
    private readonly int _bufferBytes;
    private bool _on, _disposed;   // guarded by _folders
    private readonly string _root;
    private readonly Dictionary<string, bool> _isDir; // rel -> is a folder

    public event Action<DecoyChange>? Notified;
    public event Action<long, string>? Failed;

    /// <summary>
    /// A file or folder that is NOT a decoy was deleted. Raised only while GuardAll is on (the place is in P6: a decoy rang and the clean-up is not done; design 02 section 3 item 5).
    /// Only deletions: a rename or a write of an ordinary file is not a signal. A move out of the folder reaches us as a deletion. The service's own probe files are left out (IsOwnFile).
    /// Runs on the watcher's thread: the handler must only note the change down (a slow handler makes the OS buffer overflow).
    /// </summary>
    public event Action<DecoyChange>? RealDeleted;

    private volatile bool _guardAll;

    /// <summary>On = deletions of things that are not decoys are raised (RealDeleted). Off (the default) = only decoys count, as before.</summary>
    public bool GuardAll { get => _guardAll; set => _guardAll = value; }

    /// <summary>The write check of an inspection creates and removes a file of this name in the place: CC Canary's own, never a signal.</summary>
    public static bool IsOwnFile(string rel)
    {
        string n = Path.GetFileName(rel);
        return n.StartsWith("cccanary_probe_", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    public ChangeWatcher(string root, DecoyLedger ledger, int bufferBytes = 65536)
    {
        _root = PlaceStore.NormalizeKey(root);   // no separator at the end, except for a drive root ("C:\"): "C:" would watch the current folder of that drive
        _atRoot = PlacePaths.IsRootPlace(_root);
        _bufferBytes = bufferBytes;
        _isDir = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in ledger.Entries) _isDir[e.Rel] = e.IsDirectory;
        var targets = Targets(_root, ledger, _atRoot);
        _fsw = Make(targets[0].Path, targets[0].Recursive);
        if (!_atRoot) return;
        _fsw.NotifyFilter = NotifyFilters.DirectoryName;
        _fsw.Created += (_, e) => Follow(e.FullPath);
        _fsw.Renamed += (_, e) => Follow(e.FullPath);
        foreach (var t in targets.Skip(1))
            if (Directory.Exists(t.Path) && !PlacePaths.PassesALink(_root, RelOf(t.Path)!)) _folders[t.Path] = Make(t.Path, t.Recursive);   // a folder that is not there is a gap the inspection reports; the others are watched
    }

    /// <summary>The folders to watch (and whether with everything below): the place, or for a drive root the root alone and then each decoy folder of the record.</summary>
    internal static IReadOnlyList<(string Path, bool Recursive)> Targets(string root, DecoyLedger ledger, bool atRoot)
    {
        if (!atRoot) return new[] { (root, true) }; // decoy files are inside their folders
        var list = new List<(string, bool)> { (root, false) };
        list.AddRange(ledger.Entries.Where(e => e.IsDirectory && PlacePaths.IsRootScope(e.Rel, true)).Select(e => (PlacePaths.Under(root, e.Rel), true)));
        return list;
    }

    private int _made;
    internal int WatchesMadeForTest => Volatile.Read(ref _made);

    private FileSystemWatcher Make(string path, bool recursive)
    {
        Interlocked.Increment(ref _made);
        var w = new FileSystemWatcher(path)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
            InternalBufferSize = _bufferBytes,
        };
        w.Deleted += (_, e) => Raise(e.FullPath, null, ChangeKind.Deleted);
        w.Changed += (_, e) => Raise(e.FullPath, null, ChangeKind.Changed);
        w.Renamed += (_, e) => Raise(e.FullPath, e.OldFullPath, ChangeKind.Renamed);
        w.Error += (_, e) =>
        {
            // a decoy folder of a root that is gone takes its watch with it: the watch of the root reports the folder, and that is not a lost notice
            if (_atRoot && !string.Equals(path, _root, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path)) return;
            Failed?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp(), e.GetException().Message);
        };
        return w;
    }

    // a drive root: a decoy folder that came (back) under its name gets a new watch
    private void Follow(string full)
    {
        string? rel = RelOf(full);
        if (rel is null || !_isDir.TryGetValue(rel, out bool dir) || !dir) return;
        try
        {
            lock (_folders)
            {
                if (_disposed || !Directory.Exists(full) || PlacePaths.PassesALink(_root, rel)) return;
                var w = Make(full, true);
                w.EnableRaisingEvents = _on;
                if (_folders.TryGetValue(full, out var old)) Retire(old);
                _folders[full] = w;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Failed?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp(), e.Message);
        }
    }

    /// <summary>PROVISIONAL (仮置き): how long a replaced watch still delivers what it had already received.</summary>
    private const int RetireMs = 2000;
    private readonly List<FileSystemWatcher> _retired = new();

    // Disposing a watch drops the notices it has received but not delivered yet: a deletion right around the return of the folder would be lost. A notice told twice is one touch to the listener.
    private void Retire(FileSystemWatcher old)   // call under _folders
    {
        _retired.Add(old);
        _ = Task.Delay(RetireMs).ContinueWith(_ => { lock (_folders) { if (_retired.Remove(old)) old.Dispose(); } }, TaskScheduler.Default);
    }

    public void Start()
    {
        string? lost = null;
        _fsw.EnableRaisingEvents = true;
        lock (_folders)
        {
            _on = true;
            foreach (var (path, w) in _folders)
            {
                // the root is already listened to: a decoy folder that went away just now is a gap of its own, not a failed start (the other folder stays watched)
                try { w.EnableRaisingEvents = true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { lost = path + ": " + e.Message; }
            }
        }
        if (lost is not null) Failed?.Invoke(System.Diagnostics.Stopwatch.GetTimestamp(), lost);
    }

    private string? RelOf(string full)
    {
        string r = Path.GetRelativePath(_root, full);
        return r.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(r) ? null : r;
    }

    private void Raise(string full, string? oldFull, ChangeKind kind)
    {
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        string? rel = RelOf(full);
        string? old = oldFull is null ? null : RelOf(oldFull);
        bool relKnown = rel is not null && _isDir.ContainsKey(rel);
        bool oldKnown = old is not null && _isDir.ContainsKey(old);
        if (!relKnown && !oldKnown)
        {
            if (kind == ChangeKind.Deleted && _guardAll && !_atRoot && rel is not null && !IsOwnFile(rel)) RealDeleted?.Invoke(new DecoyChange(rel, null, kind, ts));
            return;
        }
        if (kind == ChangeKind.Changed && relKnown && _isDir[rel!]) return;
        Notified?.Invoke(new DecoyChange(relKnown ? rel! : old!, old, kind, ts));   // a decoy renamed away is told under the decoy's name
    }

    public void Dispose()
    {
        _fsw.Dispose();
        lock (_folders)
        {
            _disposed = true;
            foreach (var w in _folders.Values.Concat(_retired)) w.Dispose();
            _folders.Clear();
            _retired.Clear();
        }
    }
}