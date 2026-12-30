using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CcCanary.Core.Watch;

/// <summary>
/// What the OS told us when someone else opened a locked decoy. Timestamp is a Stopwatch tick count taken when the notice was received
/// (use Stopwatch.GetElapsedTime to compare). AccessMode is the access the other side asked for, when the OS gave it.
/// </summary>
public sealed record LockBreak(string Path, long Timestamp, uint OriginalLevel, uint NewLevel, uint Flags, bool ModesProvided, uint? AccessMode, ushort? ShareMode, int Win32)
{
    // read data, read EA, execute, read attributes, read control, synchronize
    private const uint ReadOnlyMask = 0x1 | 0x8 | 0x20 | 0x80 | 0x20000 | 0x100000;

    /// <summary>
    /// True only when the OS gave the requested access and it holds nothing but reading (design: a read-only request is not a detection;
    /// the caller returns the lock and takes it again). No access given, access 0, or any other bit: false (that is a detection).
    /// </summary>
    public bool IsReadOnlyRequest => ModesProvided && AccessMode is uint a && a != 0 && (a & ~ReadOnlyMask) == 0;

    /// <summary>
    /// B95: the one shape a write of the permissions or the owner makes: read+handle cache (3) broken to read (1), acknowledgement required only, no requested access given. A rename of a folder above and a
    /// replacing rename make the same shape, so this alone decides nothing (see IPermissionCheck). Exact values: anything else is not this.
    /// </summary>
    public bool MayBePermissionWrite => OriginalLevel == 3 && NewLevel == 1 && Flags == 0x1 && !ModesProvided && Win32 == 0;

    // write data, append data, GENERIC_WRITE: the content can be written
    private const uint WriteDataMask = 0x2 | 0x4 | 0x40000000;
    // the above, reading (GENERIC_READ too), write EA, write attributes. A list of what is allowed: DELETE, GENERIC_ALL, MAXIMUM_ALLOWED, WRITE_DAC, WRITE_OWNER and anything unknown are not in it
    private const uint WriteOpenMask = ReadOnlyMask | WriteDataMask | 0x10 | 0x100 | 0x80000000;

    /// <summary>
    /// 1.4.1: true only when the OS gave the requested access, it writes the content and holds nothing that deletes, moves or renames. It tells about the one opener that broke the lock:
    /// what else happens to the decoy is told by the change notices.
    /// </summary>
    public bool IsWriteOpenOnly => ModesProvided && AccessMode is uint a && (a & WriteDataMask) != 0 && (a & ~WriteOpenMask) == 0;
}

public sealed record LockGrant(string Path, bool Granted, int Win32Error);

/// <summary>
/// A lock (RH oplock: cache read + handle, on a handle that shares reading only) on one decoy file. Reading it does not ring. When another process opens the file in a way that conflicts (delete, write, rename),
/// or opens it with no sharing at all, the OS makes it wait and tells us (Broken). The other side stays waiting until the lock is released (the handle is closed) -- by the owner,
/// or automatically after MaxHold (design I7: a lock is always released after an upper bound).
/// A broken lock is spent: take a new one with TryAcquire.
/// </summary>
public sealed class DecoyLock : IDisposable
{
    public static readonly TimeSpan DefaultMaxHold = TimeSpan.FromSeconds(3); // provisional (design: 3 s, 仮置き)

    // winioctl.h: OPLOCK_LEVEL_CACHE_READ = 1, OPLOCK_LEVEL_CACHE_HANDLE = 2 (4 is CACHE_WRITE: with it, a plain read broke the lock and was made to wait).
    private const uint LevelCacheRead = 1, LevelCacheHandle = 2;

    private SafeFileHandle? _h;
    private IntPtr _in, _out, _ovl;
    private ManualResetEvent? _evt;
    private RegisteredWaitHandle? _reg;
    private Timer? _timer;
    private readonly object _gate = new();
    private readonly TimeSpan _maxHold;
    private bool _released, _broken;
    private long _brokenAtTs;
    private Func<TimeSpan>? _maxHoldAtBreak;
    private long _releasedAtMs;
    private TimeSpan _holdAtBreak;          // the bound this break was given (what the question at the break answered)
    private bool _queued, _limitSet;        // _queued: the break came while another ring was being answered (see MarkQueued)

    public string Path { get; }

    private Action<DecoyLock, LockBreak>? _onBroken;
    private LockBreak? _undelivered;

    /// <summary>
    /// Raised on a thread-pool thread, once, when the OS reports that someone else wants the file. The lock is live before its taker can subscribe: a break that came
    /// before the first handler is kept and handed to it (also on a pool thread, with the time it really came), never dropped.
    /// </summary>
    public event Action<DecoyLock, LockBreak>? Broken
    {
        add
        {
            LockBreak? kept;
            lock (_gate) { _onBroken += value; kept = _undelivered; _undelivered = null; }
            if (kept is not null && value is not null) ThreadPool.QueueUserWorkItem(_ => value(this, kept));
        }
        remove { lock (_gate) _onBroken -= value; }
    }

    private DecoyLock(string path, TimeSpan maxHold) { Path = path; _maxHold = maxHold; }

    /// <summary>True once the handle is closed (the other side's open has gone on). A broken lock that is not released yet still holds the other side.</summary>
    public bool IsReleased { get { lock (_gate) return _released; } }

    /// <summary>How long ago the lock was let go, in ms. -1 while it has not been.</summary>
    public long ReleasedForMs { get { lock (_gate) return _released ? Environment.TickCount64 - _releasedAtMs : -1; } }

    /// <summary>Tests only: sets how long ago the lock was let go (a negative age says "let go in the future": always younger than any threshold), so a test does not depend on the time it takes to reach the check. No effect on a lock that was not let go.</summary>
    internal void SetReleasedAgeForTest(long ageMs) { lock (_gate) { if (_released) _releasedAtMs = Environment.TickCount64 - ageMs; } }

    /// <summary>True while the lock has been broken (someone else waits on it) and is not released yet.</summary>
    public bool IsBroken { get { lock (_gate) return _broken && !_released; } }

    /// <summary>
    /// Sets the upper bound of a lock that has broken, counted from the moment it broke (so the same value as the one read at the break gives the same time).
    /// For a lock marked queued (MarkQueued) it is counted from now instead, and never past the cap counted from the break (QueuedCap): its answer began late, after the one in progress.
    /// No effect on a lock that has not broken, was released, or has no bound (infinite). A bound already passed releases it at once.
    /// </summary>
    /// <summary>
    /// PROVISIONAL (仮置き): the longest a lock that broke while another ring was being answered is held, counted from its break = twice the bound it was given at its break + the look at the freeze (FreezeJob.ConfirmLimitMs).
    /// Basis: its own answer cannot begin before the answer in progress is over; that one takes at most its own bound (the deadline + 1 s, up to the freeze call) and then the look at the freeze (up to ConfirmLimitMs) before the next
    /// answer is taken, so its answer begins at most one bound + the look after its break, and then has its whole bound. Not measured on real rings. The cap keeps design I7 (a lock is always let go after an upper bound): at the default
    /// deadline 9 s, at the longest 23 s, and only for a lock that broke during another answer.
    /// </summary>
    public static TimeSpan QueuedCap(TimeSpan holdAtBreak) => holdAtBreak * 2 + TimeSpan.FromMilliseconds(Freeze.FreezeJob.ConfirmLimitMs);

    /// <summary>The bound of a queued lock when its answer begins: the whole bound given to the answer, counted from now, but never past the cap counted from the break. Not positive = the cap has been reached.</summary>
    internal static TimeSpan RemainingFromNow(TimeSpan total, TimeSpan cap, TimeSpan sinceBreak)
    {
        var left = cap - sinceBreak;
        return total < left ? total : left;
    }

    /// <summary>
    /// Says that this lock broke while another ring was being answered, so its own answer has to wait for that one: its bound becomes the cap (counted from its break) instead of the one it was given at the break,
    /// and the bound its answer sets later counts from that moment (SetHoldLimit), so the freeze call comes before the lock is let go. No effect on a lock that has not broken, was released, has no bound (infinite),
    /// was already given a bound by its answer, or was already marked.
    /// </summary>
    public void MarkQueued()
    {
        bool releaseNow = false;
        lock (_gate)
        {
            if (_released || !_broken || _timer is null || _queued || _limitSet) return;
            _queued = true;
            var remaining = QueuedCap(_holdAtBreak) - Stopwatch.GetElapsedTime(_brokenAtTs);
            if (remaining <= TimeSpan.Zero) releaseNow = true; else _timer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
        if (releaseNow) Release();
    }

    public void SetHoldLimit(TimeSpan total)
    {
        bool releaseNow = false;
        lock (_gate)
        {
            if (_released || !_broken || _timer is null) return;
            _limitSet = true;
            var since = Stopwatch.GetElapsedTime(_brokenAtTs);
            var remaining = _queued ? RemainingFromNow(total, QueuedCap(_holdAtBreak), since) : total - since;
            if (remaining <= TimeSpan.Zero) releaseNow = true; else _timer.Change(remaining, Timeout.InfiniteTimeSpan);
        }
        if (releaseNow) Release();
    }

    /// <summary>True while the lock is held and has not been broken or released.</summary>
    public bool IsHeld { get { lock (_gate) return !_released && !_broken; } }

    /// <summary>Takes the lock. Not granted (missing file, opened elsewhere without sharing, ...) is an explicit result, never an exception.</summary>
    /// <param name="maxHold">How long a broken lock keeps the other side waiting. Timeout.InfiniteTimeSpan = until released by the owner. Default 3 s.</param>
    /// <param name="maxHoldAtBreak">When given, asked at the moment the lock breaks (not when it is taken) for the upper bound of that break; it wins over maxHold. Used so that a changed setting applies from the next break.</param>
    public static (DecoyLock? Lock, LockGrant Grant) TryAcquire(string path, TimeSpan? maxHold = null, Func<TimeSpan>? maxHoldAtBreak = null)
    {
        // A pending oplock request is cancelled by Windows when the thread that issued it ends (the completion says win32 995, which looked like a break).
        // Callers run on pool threads that come and go, so every request is issued from one thread that lives as long as the process.
        if (Environment.CurrentManagedThreadId == Owner.ManagedThreadId) return AcquireOnThisThread(path, maxHold, maxHoldAtBreak);
        using var done = new ManualResetEventSlim(false);
        (DecoyLock? Lock, LockGrant Grant) result = default;
        Exception? failure = null;
        Jobs.Add(() =>
        {
            try { result = AcquireOnThisThread(path, maxHold, maxHoldAtBreak); }
            catch (Exception e) { failure = e; }
            finally { done.Set(); }
        });
        done.Wait();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result;
    }

    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Jobs = new();
    private static readonly Thread Owner = StartOwner();

    private static Thread StartOwner()
    {
        var t = new Thread(() => { foreach (var job in Jobs.GetConsumingEnumerable()) job(); })
        { IsBackground = true, Name = "CcCanary oplock owner" };
        t.Start();
        return t;
    }

    private static (DecoyLock? Lock, LockGrant Grant) AcquireOnThisThread(string path, TimeSpan? maxHold, Func<TimeSpan>? maxHoldAtBreak)
    {
        var l = new DecoyLock(path, maxHold ?? DefaultMaxHold) { _maxHoldAtBreak = maxHoldAtBreak };
        // Our own share is read only: that is what makes an open for delete / write conflict with this handle, so the handle cache breaks and the opener waits (with share 7 a delete did not ring at all).
        l._h = WatchNative.CreateFileW(path, WatchNative.FILE_READ_DATA | WatchNative.FILE_READ_ATTRIBUTES, WatchNative.FILE_SHARE_READ, IntPtr.Zero,
            WatchNative.OPEN_EXISTING, WatchNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (l._h.IsInvalid)
        {
            int e = Marshal.GetLastWin32Error();
            l._h.Dispose(); l._h = null;
            return (null, new LockGrant(path, false, e));
        }
        l._in = Marshal.AllocHGlobal(16); l._out = Marshal.AllocHGlobal(64); l._ovl = Marshal.AllocHGlobal(32);
        for (int i = 0; i < 16; i++) Marshal.WriteByte(l._in, i, 0);
        for (int i = 0; i < 64; i++) Marshal.WriteByte(l._out, i, 0);
        for (int i = 0; i < 32; i++) Marshal.WriteByte(l._ovl, i, 0);
        Marshal.WriteInt16(l._in, 0, 1);   // StructureVersion
        Marshal.WriteInt16(l._in, 2, 12);  // StructureLength
        Marshal.WriteInt32(l._in, 4, (int)(LevelCacheRead | LevelCacheHandle));
        Marshal.WriteInt32(l._in, 8, 1);   // REQUEST_OPLOCK_INPUT_FLAG_REQUEST
        l._evt = new ManualResetEvent(false);
        Marshal.WriteIntPtr(l._ovl, 24, l._evt.SafeWaitHandle.DangerousGetHandle());
        bool ok = WatchNative.DeviceIoControl(l._h, WatchNative.FSCTL_REQUEST_OPLOCK, l._in, 12, l._out, 64, IntPtr.Zero, l._ovl);
        int err = Marshal.GetLastWin32Error();
        if (ok || err != WatchNative.ERROR_IO_PENDING)
        {
            // Completed at once = not granted (or failed). Say so; do not pretend.
            int code = ok ? WatchNative.ERROR_OPLOCK_NOT_GRANTED : err;
            l.Dispose();
            return (null, new LockGrant(path, false, code));
        }
        l._reg = ThreadPool.RegisterWaitForSingleObject(l._evt, (_, _) => l.OnSignal(), null, -1, true);
        return (l, new LockGrant(path, true, 0));
    }

    private void OnSignal()
    {
        long ts = Stopwatch.GetTimestamp();
        LockBreak b;
        Action<DecoyLock, LockBreak>? handler;
        TimeSpan hold = _maxHold;
        if (_maxHoldAtBreak is { } ask) { try { hold = ask(); } catch (Exception e) when (e is not OutOfMemoryException) { } }   // asked now, so a changed setting applies from this break; a failing question keeps the fixed bound
        lock (_gate)
        {
            if (_released || _h is null) return;
            bool ok = WatchNative.GetOverlappedResult(_h, _ovl, out _, false);
            int err = ok ? 0 : Marshal.GetLastWin32Error();
            uint orig = (uint)Marshal.ReadInt32(_out, 4), nw = (uint)Marshal.ReadInt32(_out, 8), fl = (uint)Marshal.ReadInt32(_out, 12);
            bool modes = (fl & 2) != 0;
            b = new LockBreak(Path, ts, orig, nw, fl, modes, modes ? (uint)Marshal.ReadInt32(_out, 16) : null,
                modes ? (ushort)Marshal.ReadInt16(_out, 20) : null, err);
            _broken = true;
            _brokenAtTs = ts;
            _holdAtBreak = hold;
            // The upper bound starts before anyone else's code runs, so a slow handler cannot make the other side wait longer.
            if (hold != Timeout.InfiniteTimeSpan)
            {
                var left = hold - Stopwatch.GetElapsedTime(ts);   // the bound counts from the break, like SetHoldLimit
                _timer = new Timer(_ => Release(), null, left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
            handler = _onBroken;
            if (handler is null) _undelivered = b;
        }
        handler?.Invoke(this, b);
    }

    /// <summary>Closes the handle: the other side's open goes on. Safe to call more than once and from any thread.</summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_released) return;
            _released = true;
            _releasedAtMs = Environment.TickCount64;
            _timer?.Dispose(); _timer = null;
            _reg?.Unregister(null); _reg = null;
            _h?.Dispose(); _h = null; // completes the pending request and acknowledges any break
        }
        // The buffers stay allocated until Dispose: the kernel may still write the completion.
    }

    public void Dispose()
    {
        Release();
        ManualResetEvent? evt;
        lock (_gate) evt = _evt;
        // Closing the handle completes the request; free the buffers only after that. If it does not complete, keep them (a leak is safer than a stray write).
        bool completed = evt is null || _in == IntPtr.Zero || evt.WaitOne(2000);
        lock (_gate)
        {
            if (!completed) return;
            if (_in != IntPtr.Zero) Marshal.FreeHGlobal(_in);
            if (_out != IntPtr.Zero) Marshal.FreeHGlobal(_out);
            if (_ovl != IntPtr.Zero) Marshal.FreeHGlobal(_ovl);
            _in = _out = _ovl = IntPtr.Zero;
            _evt?.Dispose(); _evt = null;
        }
    }
}
