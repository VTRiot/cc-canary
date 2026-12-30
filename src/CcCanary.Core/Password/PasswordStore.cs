using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace CcCanary.Core.Password;

public enum PasswordCheck
{
    /// <summary>The password matches.</summary>
    Ok,
    /// <summary>It does not match.</summary>
    Wrong,
    /// <summary>Too many wrong tries in a row: nothing is checked until the wait ends (a right password is refused too).</summary>
    Locked,
    /// <summary>No password has been set yet.</summary>
    NotSet,
}

/// <param name="WaitSeconds">For Locked: seconds left to wait. For the Wrong that starts a wait: the wait that now begins. Otherwise 0.</param>
public readonly record struct PasswordVerdict(PasswordCheck Check, int WaitSeconds = 0);

public enum PasswordSetResult { Set, TooShort, TooLong, WriteFailed }

/// <summary>
/// The password of CC Canary (design doc "パスワード"). Only a salted slow hash (PBKDF2-SHA256) is kept in a file; the password itself is never written.
/// Wrong tries are counted here (the checking is done only by the service): <see cref="MaxWrongInARow"/> wrong tries in a row make every try
/// wait <see cref="LockSeconds"/> (PROVISIONAL numbers from the design doc). The count lives in memory: a restart of the service resets it
/// (a restart needs administrator rights, which can set the password again anyway: design doc "限界").
/// </summary>
public sealed class PasswordStore
{
    public const int MaxWrongInARow = 5;     // PROVISIONAL (design doc)
    public const int LockSeconds = 60;       // PROVISIONAL (design doc)
    public const int MinLength = 1;          // the owner asked for no minimum (2026-12-25); empty stays refused because it means "not set yet"
    public const int MaxLength = 256;
    /// <summary>OWASP's figure for PBKDF2-HMAC-SHA256. Tests pass a small number to stay fast.</summary>
    public const int DefaultIterations = 600_000;
    private const int SaltBytes = 16, HashBytes = 32, MinIterations = 1, MaxIterations = 50_000_000;
    private const string Algorithm = "PBKDF2-SHA256";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record Saved(int Format, string Algorithm, int Iterations, string Salt, string Hash);

    private readonly string _file;
    // B52: the wait is measured on a clock that only moves forward (the wall clock can be set back or forward by a time sync or a person: a wait measured on it could last longer, or end at once)
    private readonly Func<TimeSpan> _elapsed;
    private readonly int _iterations;
    private readonly bool _adminsOnly;
    private readonly object _gate = new();
    private int _wrong;
    private TimeSpan? _lockedUntil;
    private string? _unusableReason;

    /// <param name="file">Where the hash is kept (inside the service's own settings folder).</param>
    /// <param name="adminsOnly">true (the service): the file is given an access list for SYSTEM, Administrators and the running account only, with no inherited rights.</param>
    /// <param name="now">For tests: a clock that the test moves. The wait is measured as the time since the store was made on it. Null (the service): a monotonic clock (Stopwatch), never the wall clock.</param>
    /// <param name="elapsed">For tests: the time since the store was made, given directly (takes the place of <paramref name="now"/>).</param>
    public PasswordStore(string file, Func<DateTimeOffset>? now = null, int iterations = DefaultIterations, bool adminsOnly = false, Func<TimeSpan>? elapsed = null)
    {
        if (iterations < MinIterations || iterations > MaxIterations) throw new ArgumentOutOfRangeException(nameof(iterations));
        _file = file;
        if (elapsed is not null) _elapsed = elapsed;
        else if (now is not null) { var origin = now(); _elapsed = () => now() - origin; }
        else { long start = System.Diagnostics.Stopwatch.GetTimestamp(); _elapsed = () => System.Diagnostics.Stopwatch.GetElapsedTime(start); }
        _iterations = iterations;
        _adminsOnly = adminsOnly;
    }

    /// <summary>True when a usable password hash is on disk. A file that cannot be read counts as "not set" for the checks (nothing passes) and is described by <see cref="Problem"/>.</summary>
    public bool IsSet { get { lock (_gate) return TryLoad() is not null; } }

    /// <summary>Why the saved hash is unusable (a corrupt file), or null.</summary>
    public string? Problem { get { lock (_gate) { TryLoad(); return _unusableReason; } } }

    public PasswordVerdict Verify(string? password)
    {
        lock (_gate)
        {
            var now = _elapsed();
            if (_lockedUntil is TimeSpan until && now < until) return new PasswordVerdict(PasswordCheck.Locked, (int)Math.Ceiling((until - now).TotalSeconds));
            if (_lockedUntil is not null) { _lockedUntil = null; _wrong = 0; }   // the wait is over: count again from zero

            var saved = TryLoad();
            if (saved is null) return new PasswordVerdict(PasswordCheck.NotSet);

            bool ok = password is not null && password.Length <= MaxLength && Matches(saved, password);
            if (ok) { _wrong = 0; return new PasswordVerdict(PasswordCheck.Ok); }

            _wrong++;
            if (_wrong >= MaxWrongInARow)
            {
                _lockedUntil = _elapsed() + TimeSpan.FromSeconds(LockSeconds);   // the wait starts when the 5th wrong try is known (after the slow hash), not when the check began (B52)
                return new PasswordVerdict(PasswordCheck.Wrong, LockSeconds);
            }
            return new PasswordVerdict(PasswordCheck.Wrong);
        }
    }

    /// <summary>Saves a new password. The caller has already decided who may change it (first setting, or after a successful <see cref="Verify"/>).</summary>
    public PasswordSetResult Set(string newPassword)
    {
        if (newPassword is null || newPassword.Length < MinLength) return PasswordSetResult.TooShort;
        if (newPassword.Length > MaxLength) return PasswordSetResult.TooLong;
        lock (_gate)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = Rfc2898DeriveBytes.Pbkdf2(newPassword, salt, _iterations, HashAlgorithmName.SHA256, HashBytes);
            var saved = new Saved(1, Algorithm, _iterations, Convert.ToBase64String(salt), Convert.ToBase64String(hash));
            string temp = _file + ".new";
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(_file));
                if (dir is not null) Directory.CreateDirectory(dir);
                // The temp file gets its access list before any secret is put in it.
                if (_adminsOnly && File.Exists(temp)) File.Delete(temp);   // the access list is given only when a file is made
                using (var fs = _adminsOnly
                    ? new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, AdminsOnlySecurity())
                    : new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(saved, Json);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                File.Move(temp, _file, true);   // a move keeps the file's own access list
                _unusableReason = null;
                _wrong = 0; _lockedUntil = null;
                return PasswordSetResult.Set;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return PasswordSetResult.WriteFailed;
            }
        }
    }

    /// <summary>The access list the hash file gets in the service: SYSTEM, Administrators and the running account, nobody else, nothing inherited.</summary>
    public static FileSecurity AdminsOnlySecurity()
    {
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        var self = WindowsIdentity.GetCurrent().User;   // the account that runs the service (SYSTEM in the product), so it can replace the file later
        if (self != null) sec.AddAccessRule(new FileSystemAccessRule(self, FileSystemRights.FullControl, AccessControlType.Allow));
        return sec;
    }

    private Saved? TryLoad()
    {
        _unusableReason = null;
        if (!File.Exists(_file)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(_file), Json);
            if (s is null) { _unusableReason = "empty"; return null; }
            if (s.Format != 1 || s.Algorithm != Algorithm) { _unusableReason = "format"; return null; }
            if (s.Iterations < MinIterations || s.Iterations > MaxIterations) { _unusableReason = "iterations"; return null; }
            if (Convert.FromBase64String(s.Salt).Length < 8 || Convert.FromBase64String(s.Hash).Length != HashBytes) { _unusableReason = "values"; return null; }
            return s;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or NotSupportedException)
        {
            _unusableReason = e.GetType().Name;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _unusableReason = "unreadable";
            return null;
        }
    }

    private static bool Matches(Saved s, string password)
    {
        var salt = Convert.FromBase64String(s.Salt);
        var want = Convert.FromBase64String(s.Hash);
        var got = Rfc2898DeriveBytes.Pbkdf2(password, salt, s.Iterations, HashAlgorithmName.SHA256, want.Length);
        return CryptographicOperations.FixedTimeEquals(got, want);
    }
}
