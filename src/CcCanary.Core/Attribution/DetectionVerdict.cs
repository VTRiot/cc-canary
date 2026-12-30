using CcCanary.Core.Freeze;

namespace CcCanary.Core.Attribution;

/// <summary>1.4: a candidate as the answer read it: its record and the chain above it (nearest first), taken once. ViaWsl = it is WSL's file relay.</summary>
public sealed record Lineage(ProcessIdentity Id, ProcessRecord? Self, IReadOnlyList<ProcessRecord> Above, bool ViaWsl = false);

/// <summary>1.4: what a detection record says about who did it.</summary>
public enum VerdictKind { Ai, Script, Unknown }

/// <summary>1.4: the part a process plays, read from its command line. File and Inline are "a script"; Window = a person can type into it; Unreadable = not told.</summary>
public enum ScriptRole { File, Window, Inline, Unreadable }

/// <summary>
/// 1.4: the verdict of one answer and the reading of a command line. Pure: only what is passed in is looked at (no record table, no OS). Nothing of the command line is kept.
/// </summary>
public static class DetectionVerdict
{
    private static readonly HashSet<string> Roots = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe", "services.exe", "wininit.exe", "winlogon.exe", "userinit.exe" };

    /// <summary>The first row that holds wins (the table of the plan, section 4).</summary>
    public static VerdictKind Judge(AttributionKind kind, AckReason reasons, IReadOnlyList<Lineage>? lineages, AgentRegistry agents)
    {
        if (kind != AttributionKind.Unique || lineages is not { Count: 1 }) return VerdictKind.Unknown;
        if ((reasons & ~AckReason.LeftUnstopped) != AckReason.None) return VerdictKind.Unknown;   // B66: what was left running says nothing about who deleted
        var l = lineages[0];
        if (l.Self is not { } self || self.IdentityUnconfirmed || l.ViaWsl) return VerdictKind.Unknown;
        if (agents.Origin(self, l.Above) is not null) return VerdictKind.Ai;
        var top = l.Above.Count > 0 ? l.Above[^1] : self;
        if (l.Above.Count >= ProcessTable.MaxChainDepth) return VerdictKind.Unknown;
        if (top.ParentPid > 0 && (!Roots.Contains(top.DisplayName) || top.ParentPid == self.Pid || l.Above.Any(a => a.Pid == top.ParentPid))) return VerdictKind.Unknown;
        if (l.Above.Prepend(self).Any(r => Is(r.DisplayName, "node.exe") && string.IsNullOrWhiteSpace(r.CommandLine))) return VerdictKind.Unknown;
        return IsScript(self) || (l.Above.Count > 0 && IsScript(l.Above[0])) ? VerdictKind.Script : VerdictKind.Unknown;
    }

    /// <summary>1.4.1: the name of the one opponent, when it is decided to be one and known to be that very process (Judge may still not call it AI or a script). Null = not decided.</summary>
    public static string? KnownName(AttributionKind kind, AckReason reasons, IReadOnlyList<Lineage>? lineages) =>
        kind == AttributionKind.Unique && lineages is { Count: 1 } && (reasons & ~AckReason.LeftUnstopped) == AckReason.None
        && lineages[0] is { ViaWsl: false, Self: { IdentityUnconfirmed: false } self } && !string.IsNullOrWhiteSpace(self.DisplayName) ? self.DisplayName : null;

    private static bool IsScript(ProcessRecord r) => RoleOf(r.DisplayName, r.CommandLine) is ScriptRole.File or ScriptRole.Inline;

    /// <summary>"file" (a file is run), "inline" (the command is passed as text) or null (a window, not told, not in the table).</summary>
    public static string? Passing(ProcessRecord? r) => r is null ? null : RoleOf(r.DisplayName, r.CommandLine) switch
    {
        ScriptRole.File => "file",
        ScriptRole.Inline => "inline",
        _ => null,
    };

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Read from the left; the first thing that decides wins: a script file, then an interactive switch, then a command passed as text, then no argument / standard input.</summary>
    public static ScriptRole RoleOf(string imageName, string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return ScriptRole.Unreadable;
        string exe = imageName.ToLowerInvariant();
        if (exe.EndsWith(".exe", StringComparison.Ordinal)) exe = exe[..^4];
        var args = Arguments(commandLine, exe);
        return exe switch
        {
            "powershell" => PowerShell(args, false),
            "pwsh" => PowerShell(args, true),
            "cmd" => Cmd(args),
            "bash" or "sh" => Shell(args),
            "python" or "pythonw" or "py" => Python(args, exe == "py"),
            "node" => Node(args),
            "wscript" or "cscript" or "mshta" => Host(args),
            _ => ScriptRole.Unreadable,
        };
    }

    // The words after the program itself. A quoted part is one word (the quotes are taken off). An unquoted program path with spaces is skipped up to "<name>.exe".
    private static List<string> Arguments(string line, string exe)
    {
        string s = line.TrimStart();
        if (s.Length > 0 && s[0] != '"')
        {
            int at = s.IndexOf(exe + ".exe", StringComparison.OrdinalIgnoreCase);
            int end = at + exe.Length + 4;
            if (at >= 0 && (end == s.Length || char.IsWhiteSpace(s[end])) && (at == 0 || s[at - 1] == '\\' || s[at - 1] == '/')) s = exe + s[end..];
        }
        var words = new List<string>();
        var word = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        int slashes = 0;   // right before this character
        foreach (char c in s)
        {
            bool literal = slashes % 2 == 1 && exe != "cmd";   // \" is a character of the word, not a quote
            slashes = c == '\\' ? slashes + 1 : 0;
            if (c == '"' && literal) { word[^1] = c; continue; }
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (any) words.Add(word.ToString());
                word.Clear(); any = false;
                continue;
            }
            word.Append(c); any = true;
        }
        if (any) words.Add(word.ToString());
        if (words.Count > 0) words.RemoveAt(0);
        return words;
    }

    private static ScriptRole End(bool window, bool unknown) => window ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.Window;

    private static readonly string[] PsSwitches = { "noexit", "noprofile", "nologo", "noninteractive", "sta", "mta", "noprofileloadtime", "login" };
    private static readonly string[] PsValued = { "executionpolicy", "windowstyle", "version", "inputformat", "outputformat", "psconsolefile", "configurationname", "workingdirectory", "custompipename", "settingsfile" };
    private static readonly Dictionary<string, string> PsAliases = new(StringComparer.Ordinal)
    {
        ["f"] = "file", ["c"] = "command", ["e"] = "encodedcommand", ["ec"] = "encodedcommand", ["ex"] = "executionpolicy", ["ep"] = "executionpolicy",
        ["w"] = "windowstyle", ["v"] = "version", ["o"] = "outputformat", ["of"] = "outputformat", ["if"] = "inputformat", ["wd"] = "workingdirectory", ["nop"] = "noprofile", ["noni"] = "noninteractive",
    };

    // A full name, a documented short form, or a prefix that only one name starts with.
    private static string? PsName(string typed)
    {
        if (PsAliases.TryGetValue(typed, out var a)) return a;
        if (PsSwitches.Contains(typed) || PsValued.Contains(typed)) return typed;
        var hits = PsSwitches.Concat(PsValued).Concat(new[] { "file", "command", "encodedcommand" }).Where(n => n.StartsWith(typed, StringComparison.Ordinal)).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    private static ScriptRole PowerShell(List<string> a, bool core)
    {
        bool window = false, unknown = false;
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (w == "-") return ScriptRole.Window;
            if (w.Length > 1 && (w[0] == '-' || w[0] == '/'))
            {
                string? name = PsName(w.TrimStart('-', '/').ToLowerInvariant());
                string? next = i + 1 < a.Count ? a[i + 1] : null;
                if (name == "file") return next is null ? ScriptRole.Unreadable : next == "-" ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.File;
                if (name is "command" or "encodedcommand") return window || next == "-" ? ScriptRole.Window : next is null ? ScriptRole.Unreadable : ScriptRole.Inline;
                if (name == "noexit") window = true;
                else if (name is not null && PsValued.Contains(name)) i++;
                else if (name is null || !PsSwitches.Contains(name)) unknown = true;
                continue;
            }
            // a positional argument: a file for pwsh, a command for Windows PowerShell (a .ps1 is a file for both)
            if (unknown) return ScriptRole.Unreadable;
            if (core || w.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) return ScriptRole.File;
            return window ? ScriptRole.Window : ScriptRole.Inline;
        }
        return End(window, unknown);
    }

    private static ScriptRole Cmd(List<string> a)
    {
        bool unknown = false;
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i].ToLowerInvariant();
            if (w.StartsWith("/k", StringComparison.Ordinal)) return ScriptRole.Window;
            if (w.StartsWith("/c", StringComparison.Ordinal) || w.StartsWith("/r", StringComparison.Ordinal))
            {
                string first = w.Length > 2 ? a[i][2..] : i + 1 < a.Count ? a[i + 1] : "";
                if (first.Length == 0) return ScriptRole.Unreadable;
                return first.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || first.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ? ScriptRole.File : ScriptRole.Inline;
            }
            if (w is "/a" or "/u" or "/q" or "/d" or "/s" || w.StartsWith("/e:", StringComparison.Ordinal) || w.StartsWith("/f:", StringComparison.Ordinal) || w.StartsWith("/v:", StringComparison.Ordinal) || w.StartsWith("/t:", StringComparison.Ordinal)) continue;
            unknown = true;
        }
        return End(false, unknown);
    }

    private static ScriptRole Shell(List<string> a)
    {
        bool window = false, unknown = false, stdin = false;   // stdin: -s, the words after it are parameters, not a file
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (w == "-") return ScriptRole.Window;
            if (w == "--")
            {
                if (i + 1 >= a.Count) break;
                return stdin || a[i + 1] == "-" ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.File;
            }
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                if (w is "--rcfile" or "--init-file") i++;
                else if (w is not ("--login" or "--norc" or "--noprofile" or "--posix")) unknown = true;
                continue;
            }
            if (w.Length > 1 && (w[0] == '-' || w[0] == '+'))
            {
                string f = w[1..];
                if (f.Contains('i')) window = true;
                if (f.Contains('c')) return window ? ScriptRole.Window : i + 1 < a.Count ? ScriptRole.Inline : ScriptRole.Unreadable;
                if (f.Contains('s')) stdin = true;
                if (f[^1] is 'o' or 'O') i++;
                if (f.Any(c => !"ilexuvfhnoOrs".Contains(c))) unknown = true;
                continue;
            }
            return stdin ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.File;
        }
        return End(window || stdin, unknown);
    }

    private static ScriptRole Python(List<string> a, bool launcher)
    {
        bool window = false, unknown = false;
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (w == "-") return ScriptRole.Window;
            if (w == "--") return i + 1 >= a.Count ? End(window, unknown) : a[i + 1] == "-" ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.File;
            if (launcher && w.Length > 1 && w[0] == '-' && (char.IsDigit(w[1]) || w.StartsWith("-V:", StringComparison.Ordinal))) continue;
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                if (w == "--check-hash-based-pycs") i++; else unknown = true;
                continue;
            }
            if (w.Length > 1 && w[0] == '-')
            {
                for (int k = 1; k < w.Length; k++)
                {
                    char c = w[k];
                    if (c == 'i') window = true;
                    else if (c is 'c' or 'm') return window ? ScriptRole.Window : k + 1 < w.Length || i + 1 < a.Count ? ScriptRole.Inline : ScriptRole.Unreadable;
                    else if (c is 'W' or 'X') { if (k + 1 == w.Length) i++; break; }
                    else if (!"bBdEIOPqRsSuvVxh".Contains(c)) { unknown = true; break; }
                }
                continue;
            }
            return unknown ? ScriptRole.Unreadable : ScriptRole.File;
        }
        return End(window, unknown);
    }

    private static readonly HashSet<string> NodeSwitches = new(StringComparer.Ordinal)
    {
        "--no-warnings", "--no-deprecation", "--trace-warnings", "--enable-source-maps", "--expose-gc", "--inspect", "--inspect-brk", "--harmony", "--no-addons", "--preserve-symlinks",
    };

    private static ScriptRole Node(List<string> a)
    {
        bool window = false, unknown = false;
        for (int i = 0; i < a.Count; i++)
        {
            string w = a[i];
            if (w == "-") return ScriptRole.Window;
            if (w == "--")
            {
                if (i + 1 >= a.Count) break;
                return a[i + 1] == "-" ? ScriptRole.Window : unknown ? ScriptRole.Unreadable : ScriptRole.File;
            }
            if (w is "-e" or "-p" or "-pe" or "--eval" or "--print") return window ? ScriptRole.Window : i + 1 < a.Count ? ScriptRole.Inline : ScriptRole.Unreadable;
            if (w.StartsWith("--eval=", StringComparison.Ordinal) || w.StartsWith("--print=", StringComparison.Ordinal)) return window ? ScriptRole.Window : ScriptRole.Inline;
            if (w is "-i" or "--interactive") { window = true; continue; }
            if (w is "-r" or "--require" or "--import" or "--loader" or "--experimental-loader" or "--title" or "-C" or "--conditions" or "--env-file") { i++; continue; }
            if (w.Length > 1 && w[0] == '-')
            {
                if (!NodeSwitches.Contains(w) && !(w.StartsWith("--", StringComparison.Ordinal) && w.Contains('='))) unknown = true;
                continue;
            }
            return unknown ? ScriptRole.Unreadable : ScriptRole.File;
        }
        return End(window, unknown);
    }

    private static ScriptRole Host(List<string> a)
    {
        foreach (var w in a)
        {
            if (w.StartsWith("//", StringComparison.Ordinal)) continue;
            if (w.Length == 0 || w[0] == '/') return ScriptRole.Unreadable;   // a switch we do not know, not a file
            return w.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || w.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase) ? ScriptRole.Inline : ScriptRole.File;
        }
        return ScriptRole.Unreadable;
    }
}
