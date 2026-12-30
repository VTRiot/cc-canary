using System.Text.RegularExpressions;

namespace CcCanary.Core.Attribution;

/// <summary>
/// One registered AI agent: matched by the file name of its image, and (when any condition is given) by one of the conditions:
/// a piece of its command line (CommandLineContains), or a regular expression on the command line (CommandLinePart) or on the image's place (ImagePathPart).
/// The expressions see the text with every "\\" turned into "/" (npm's launchers write either), and are made so that a folder with a similar name does not match.
/// </summary>
public sealed record AgentPattern(string Name, string ImageFileName, string? CommandLineContains = null, string? CommandLinePart = null, string? ImagePathPart = null);

/// <summary>
/// The AI agents we walk up to (design: 遡る上限は登録された AI エージェント). Initial values: Claude Code, Codex, Gemini CLI, GitHub Copilot CLI, Cursor CLI, OpenCode, Qwen Code.
/// Adding is free; removing is a promotion (a later stage). Editors (Cursor.exe) are not here: a freeze would stop them with what is being written.
/// The real event source tells no image path; EtwEventMapper reads it from the OS at the birth, only for a name some pattern judges by place (NeedsPlace).
/// PROVISIONAL: matched by file name, command line and, for some patterns, the image's place. The design also names the file's signature; it is not checked yet (same cut as FreezeExclusionPolicy).
/// </summary>
public sealed class AgentRegistry
{
    private readonly IReadOnlyList<AgentPattern> _patterns;
    public AgentRegistry(IEnumerable<AgentPattern> patterns) { _patterns = patterns.ToList(); }

    // A part begins after the start, a "/", a space, a quote or "=", and ends before the end, a "/", a space, a quote or "@" (a version after a package name).
    private const string From = @"(?<![^/\s""'=])";
    private const string To = @"(?![^/\s""'@])";

    private static string Part(string text) => From + text + To;

    // The script node runs lies inside the package's folder (a "/" follows the name): a package only named as an argument (npm install, npx) is not the agent. What npx starts runs from such a folder too.
    private static string Package(string name) => From + name + "/";

    public static AgentRegistry Default() => new(new[]
    {
        new AgentPattern("Claude Code", "claude.exe"),
        new AgentPattern("Claude Code", "node.exe", "claude-code"),
        new AgentPattern("Codex", "codex.exe"),
        new AgentPattern("Codex", "node.exe", CommandLinePart: Package("@openai/codex")),
        new AgentPattern("Gemini CLI", "node.exe", CommandLinePart: Package("@google/gemini-cli")),
        new AgentPattern("GitHub Copilot CLI", "node.exe", CommandLinePart: Package("@github/copilot")),
        // copilot.exe is also the name of Windows' own Copilot app: only the CLI's own places count (npm's package and its platform package, winget's folder, the .msi's folder)
        new AgentPattern("GitHub Copilot CLI", "copilot.exe", ImagePathPart: Part(@"@github/copilot(-win32-(x64|arm64))?")),
        new AgentPattern("GitHub Copilot CLI", "copilot.exe", ImagePathPart: From + @"GitHub\.Copilot(\.Prerelease)?(?=_|/)"),
        new AgentPattern("GitHub Copilot CLI", "copilot.exe", ImagePathPart: From + "GitHubCopilotCLI/"),   // its .msi
        new AgentPattern("Cursor CLI", "node.exe", CommandLinePart: From + "cursor-agent/versions/", ImagePathPart: From + "cursor-agent/versions/"),
        new AgentPattern("OpenCode", "opencode.exe"),
        new AgentPattern("Qwen Code", "node.exe", CommandLinePart: Package("@qwen-code/qwen-code")),
    });

    private static readonly HashSet<string> ByPlace = Default()._patterns.Where(p => p.ImagePathPart is not null).Select(p => p.ImageFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether some pattern judges a process of this name by where its image is (copilot.exe, node.exe): the place has to be read while it runs.</summary>
    public static bool NeedsPlace(string? image) => image is not null && ByPlace.Contains(Path.GetFileName(image));

    public AgentPattern? Match(ProcessRecord r)
    {
        string file = r.DisplayName;
        foreach (var p in _patterns)
        {
            if (!string.Equals(p.ImageFileName, file, StringComparison.OrdinalIgnoreCase)) continue;
            if (p.CommandLineContains is null && p.CommandLinePart is null && p.ImagePathPart is null) return p;
            if (p.CommandLineContains is not null && r.CommandLine is not null && r.CommandLine.Contains(p.CommandLineContains, StringComparison.OrdinalIgnoreCase)) return p;
            if (Has(r.CommandLine, p.CommandLinePart) || Has(r.ImagePath, p.ImagePathPart)) return p;
        }
        return null;
    }

    private static bool Has(string? text, string? part) =>
        text is not null && part is not null && Regex.IsMatch(text.Replace('\\', '/'), part, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// B49-6 (design D3, line 85): the origin agent of a process is the process itself when it is a registered agent, otherwise the NEAREST registered agent among its ancestors
    /// (nearest first list in, the first match wins), or null when there is none. An agent that is started by another agent is the origin of what it runs: the agent above it, and what lies beside it, are not.
    /// (Before B49-6 this was the outermost one, which froze the top agent and everything under it.)
    /// </summary>
    public ProcessRecord? Origin(ProcessRecord? self, IReadOnlyList<ProcessRecord> ancestorsNearestFirst)
    {
        if (self is not null && Match(self) is not null) return self;
        foreach (var a in ancestorsNearestFirst) if (Match(a) is not null) return a;
        return null;
    }

    /// <summary>The nearest registered agent above a process whose own record is not at hand (the process itself is not looked at).</summary>
    public ProcessRecord? Origin(IReadOnlyList<ProcessRecord> ancestorsNearestFirst) => Origin(null, ancestorsNearestFirst);
}
