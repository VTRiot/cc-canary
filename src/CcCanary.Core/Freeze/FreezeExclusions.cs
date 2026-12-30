namespace CcCanary.Core.Freeze;

/// <summary>Why the process is being looked at: the one that is deleting (Culprit), or something found by walking up from it (Ancestor).</summary>
public enum FreezeRole { Culprit, Ancestor }

public enum FreezeVerdict
{
    /// <summary>Nothing here forbids freezing it.</summary>
    Freeze,
    /// <summary>System process (csrss, wininit, services, lsass, ...). Never frozen.</summary>
    ProtectedSystem,
    /// <summary>CC Canary itself.</summary>
    ProtectedSelf,
    /// <summary>Security software (Windows Defender and the like). Never frozen.</summary>
    ProtectedSecuritySoftware,
    /// <summary>A terminal or editor window above the culprit (only as an ancestor). Freezing it would stop the user's other work.</summary>
    ProtectedHostWindow,
    /// <summary>The user's Explorer reached by walking up. Never frozen as an ancestor.</summary>
    ProtectedExplorerAncestor,
    /// <summary>The user's Explorer is the culprit itself. Not frozen here: it has its own flow (design "エクスプローラーの手の削除").</summary>
    ExplorerCulpritOwnFlow,
}

/// <summary>What we know about a process we might freeze. ImagePath null = it could not be read.</summary>
public sealed record FreezeCandidate(int Pid, string Name, string? ImagePath);

/// <summary>
/// Decides which processes must not be frozen (design 「凍結の相手」and docs/03 §3 「凍結しない物」).
/// PROVISIONAL: a process is judged by name AND path (a same-named file outside the expected folder is not the protected thing and is not protected by this rule).
/// The signature of the file is NOT checked yet (a verify-trust call per process is heavy and wants the real-machine measurements first); see the report.
/// A protected name whose path could not be read is treated as protected (when in doubt, do not freeze a system part).
/// </summary>
public sealed class FreezeExclusionPolicy
{
    private static readonly HashSet<string> SystemNamesWithPath = new(StringComparer.OrdinalIgnoreCase)
        { "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "smss.exe", "winlogon.exe", "lsm.exe", "svchost.exe", "fontdrvhost.exe", "dwm.exe" };
    /// <summary>Kernel-side pseudo processes: they have no image file, so the name alone decides.</summary>
    private static readonly HashSet<string> SystemPseudoNames = new(StringComparer.OrdinalIgnoreCase)
        { "System", "Registry", "Memory Compression", "Secure System" };
    private static readonly HashSet<string> SecurityNames = new(StringComparer.OrdinalIgnoreCase)
        { "MsMpEng.exe", "NisSrv.exe", "MsSense.exe", "SecurityHealthService.exe", "SgrmBroker.exe", "MpDefenderCoreService.exe" };
    private static readonly HashSet<string> HostWindowNames = new(StringComparer.OrdinalIgnoreCase)
        { "WindowsTerminal.exe", "wt.exe", "OpenConsole.exe", "conhost.exe", "mintty.exe", "Code.exe", "CCPIT.exe" };

    private readonly int _selfPid;
    private readonly string[] _selfDirs;
    private readonly string _system32;
    private readonly string _explorer;
    private readonly string[] _securityDirs;

    /// <param name="selfPid">CC Canary's own PID.</param>
    /// <param name="selfDirectories">Folders CC Canary's programs run from (anything under them is us).</param>
    /// <param name="systemRoot">e.g. C:\Windows.</param>
    /// <param name="securityDirectories">Folders the security software runs from.</param>
    public FreezeExclusionPolicy(int selfPid, IEnumerable<string> selfDirectories, string systemRoot, IEnumerable<string> securityDirectories)
    {
        _selfPid = selfPid;
        _selfDirs = selfDirectories.Select(Norm).ToArray();
        string root = Norm(systemRoot);
        _system32 = root + "\\system32";
        _explorer = root + "\\explorer.exe";
        _securityDirs = securityDirectories.Select(Norm).ToArray();
    }

    /// <summary>The policy for this machine and this process.</summary>
    public static FreezeExclusionPolicy ForThisMachine()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, windows, new[]
        {
            Path.Combine(programData, "Microsoft", "Windows Defender"),
            Path.Combine(programFiles, "Windows Defender"),
            Path.Combine(programFiles, "Windows Defender Advanced Threat Protection"),
        });
    }

    public FreezeVerdict Evaluate(FreezeCandidate c, FreezeRole role)
    {
        if (c.Pid == 0 || c.Pid == 4) return FreezeVerdict.ProtectedSystem;
        if (IsSelf(c.Pid, c.ImagePath)) return FreezeVerdict.ProtectedSelf;
        string? path = c.ImagePath == null ? null : Norm(c.ImagePath);

        if (SystemPseudoNames.Contains(c.Name) && path == null) return FreezeVerdict.ProtectedSystem;
        if (SystemNamesWithPath.Contains(c.Name) && (path == null || IsUnder(path, _system32))) return FreezeVerdict.ProtectedSystem;
        if (SecurityNames.Contains(c.Name) && (path == null || _securityDirs.Any(d => IsUnder(path, d)))) return FreezeVerdict.ProtectedSecuritySoftware;
        if (string.Equals(c.Name, "explorer.exe", StringComparison.OrdinalIgnoreCase) && (path == null || path == _explorer))
            return role == FreezeRole.Ancestor ? FreezeVerdict.ProtectedExplorerAncestor : FreezeVerdict.ExplorerCulpritOwnFlow;
        if (role == FreezeRole.Ancestor && HostWindowNames.Contains(c.Name)) return FreezeVerdict.ProtectedHostWindow;
        return FreezeVerdict.Freeze;
    }

    /// <summary>CC Canary itself: its own PID, or a program that runs from one of its folders. Used both to never freeze it and to leave its own requests out of "who touched the decoy".</summary>
    public bool IsSelf(int pid, string? imagePath) =>
        pid == _selfPid || (imagePath != null && _selfDirs.Any(d => IsUnder(Norm(imagePath), d)));

    public bool MayFreeze(FreezeCandidate c, FreezeRole role) => Evaluate(c, role) == FreezeVerdict.Freeze;

    /// <summary>
    /// B63-1: the real conhost.exe of Windows (System32), judged by name AND the whole path, without regard to case. A path that could not be read is not it (when in doubt, not marked).
    /// System32 comes from the root this policy was made with (the OS's known folder for this machine), never from PATH or the working folder.
    /// </summary>
    public bool IsSystemConhost(string name, string? imagePath) =>
        string.Equals(name, "conhost.exe", StringComparison.OrdinalIgnoreCase) && imagePath != null && Norm(imagePath) == _system32 + "\\conhost.exe";

    private static string Norm(string p) => p.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
    private static bool IsUnder(string path, string dir) => path == dir || path.StartsWith(dir + "\\", StringComparison.Ordinal);
}
