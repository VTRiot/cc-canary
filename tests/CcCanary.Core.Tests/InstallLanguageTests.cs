using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CcCanary.Core.Tests;

/// <summary>Japanese and English of the installer. The .iss is only read; the functions of the scripts run against stand-ins, or the script runs with -Rehearsal.</summary>
public class InstallLanguageTests
{
    private const string Japanese = @"[\p{IsCJKSymbolsandPunctuation}\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}\p{IsHalfwidthandFullwidthForms}]";

    private static string RepoRoot()
    {
        string? d = AppContext.BaseDirectory;
        while (d != null && !File.Exists(Path.Combine(d, "CcCanary.slnx"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("CcCanary.slnx not found above " + AppContext.BaseDirectory);
    }

    private static string Script(string name) => Path.Combine(RepoRoot(), "tools", "install", name);

    private static string[] IssLines() => File.ReadAllText(Script("CcCanary.iss")).Replace("\r", "").Split('\n');

    private static Dictionary<string, string> Entries(string section, string language)
    {
        var found = new Dictionary<string, string>();
        string current = "";
        foreach (string line in IssLines())
        {
            if (line.StartsWith('[') && line.EndsWith(']')) current = line;
            else if (current == section && line.StartsWith(language + ".", StringComparison.Ordinal))
                found.Add(line[(language.Length + 1)..line.IndexOf('=')], line[(line.IndexOf('=') + 1)..]);
        }
        return found;
    }

    private static string Marks(string text) => string.Join(" ", Regex.Matches(text, @"%[1-9]|\[name[^\]]*\]").Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal));

    [Theory]
    [InlineData("[Messages]")]
    [InlineData("[CustomMessages]")]
    public void Every_text_of_the_installer_is_there_in_both_languages_and_the_English_has_no_Japanese(string section)
    {
        var en = Entries(section, "english");
        var ja = Entries(section, "japanese");
        Assert.NotEmpty(en);
        Assert.Equal(ja.Keys.OrderBy(x => x, StringComparer.Ordinal), en.Keys.OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(en, p => Assert.DoesNotMatch(Japanese, p.Value));
        Assert.All(en, p => Assert.Equal(Marks(ja[p.Key]), Marks(p.Value)));
        // an entry without a language would be used for both
        string current = "";
        foreach (string line in IssLines())
        {
            if (line.StartsWith('[') && line.EndsWith(']')) current = line;
            else if (current == section && line.Length > 0 && !line.StartsWith(';'))
                Assert.Matches(@"^(english|japanese)\.\w+=.", line);
        }
    }

    [Fact]
    public void The_code_of_the_installer_takes_every_text_from_the_messages()
    {
        var keys = Entries("[CustomMessages]", "english").Keys.ToHashSet();
        string current = "";
        var used = new HashSet<string>();
        foreach (string line in IssLines())
        {
            if (line.StartsWith('[') && line.EndsWith(']')) { current = line; continue; }
            string t = line.Trim();
            if (t.StartsWith(';') || t.StartsWith("//", StringComparison.Ordinal) || current is "[Messages]" or "[CustomMessages]") continue;
            foreach (Match m in Regex.Matches(t, @"(?:CustomMessage|WithLog)\('(\w+)'\)")) used.Add(m.Groups[1].Value);
            // what is left in Japanese: the log, and the word of the tutorial window
            if (t.StartsWith("Log(", StringComparison.Ordinal)) continue;
            foreach (Match m in Regex.Matches(t, "'(?:[^']|'')*'"))
                if (m.Value != "'案内 --after-setup --lang '") Assert.False(Regex.IsMatch(m.Value, Japanese), t);
        }
        Assert.Equal(keys.OrderBy(x => x, StringComparer.Ordinal), used.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void The_installer_asks_for_the_language_and_hands_it_on()
    {
        string text = string.Join("\n", IssLines());
        Assert.Contains("\nShowLanguageDialog=yes\n", text);
        Assert.Contains("\nUsePreviousLanguage=yes\n", text);
        // the first one is used for every language that matches none
        Assert.True(text.IndexOf("Name: \"english\"", StringComparison.Ordinal) < text.IndexOf("Name: \"japanese\"", StringComparison.Ordinal));
        Assert.Contains("LicenseFile: \"{#SourceDir}-list\\terms-en.txt\"", text);
        Assert.Contains("LicenseFile: \"{#SourceDir}-list\\terms.txt\"", text);
        Assert.Contains("-Lang ' + UiLang()", text);
        Assert.Contains("'案内 --after-setup --lang ' + UiLang()", text);
        Assert.Contains("GuideArgs(), ExpandConstant('{app}')", text);
        // the tray keeps the choice; the language before is read before the installation writes over it (both forms)
        Assert.Contains("CcCanary.Tray.exe'), LanguageToKeep(), ExpandConstant('{app}')", text);
        Assert.Contains("'--keep-lang ' + UiLang()", text);
        Assert.Equal(2, Regex.Matches(text, @"\n  ReadLanguageBefore\(\);\n").Count);
        foreach (Match id in Regex.Matches(text, @"\nAppId=\{(\{[0-9A-F-]+\})\n")) Assert.Contains(@"\Uninstall\" + id.Groups[1].Value + "_is1', 'Inno Setup: Language'", text);
    }

    // Every Japanese string of the two scripts is the first argument of T, and its English stands beside it.
    private const string TextCheck =
        "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
        "$ja='" + Japanese + "';$bad=0;" +
        "$calls=@($a.FindAll({param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'T'},$true));" +
        "$first=@{}; foreach($c in $calls){ $x=$c.CommandElements; if($x.Count -ne 3){$bad++;continue}; $first[$x[1].Extent.StartOffset]=1;" +
        " if($x[2].Value -match $ja){$bad++};" +
        " $m={param($s) (@([regex]::Matches($s,'[{][0-9][}]') | ForEach-Object Value | Sort-Object) -join '')}; if((& $m $x[1].Value) -ne (& $m $x[2].Value)){$bad++} };" +
        "foreach($s in @($a.FindAll({param($n) $n -is [System.Management.Automation.Language.StringConstantExpressionAst] -or $n -is [System.Management.Automation.Language.ExpandableStringExpressionAst]},$true))){" +
        // the two that are no text for the person: the word the confirmation exe is called with, and the separator T chooses
        " if($s.Value -match $ja -and -not $first.ContainsKey($s.Extent.StartOffset) -and $s.Value -ne '状態'){$bad++; [Console]::Error.WriteLine($s.Extent.StartLineNumber)} };" +
        "'BAD=' + $bad + ' PAIRS=' + [int]($calls.Count -gt 10)";

    [Theory]
    [InlineData("installer-steps.ps1")]
    [InlineData("uninstall.ps1")]
    public void Every_Japanese_text_of_the_script_has_an_English_one_without_Japanese(string name)
    {
        var r = PowerShell(TextCheck, Script(name));
        Assert.True(r.Output.Trim() == "BAD=0 PAIRS=1", r.Output + r.Error);
    }

    private const string LoadFunctions =
        "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
        "$a.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst]},$true) | ForEach-Object { . ([ScriptBlock]::Create($_.Extent.Text)) };";

    // The stand-in for the confirmation exe. The old form (1.5.x) knows no --lang and answers 3 to it.
    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(true, 5, 5)]
    [InlineData(true, 2, 7)]
    [InlineData(true, 3, 7)]
    [InlineData(false, 0, 0)]
    [InlineData(false, 5, 5)]
    [InlineData(false, 2, 7)]
    public void The_check_judges_the_same_with_an_old_or_a_new_confirmation_exe_in_either_language(bool old, int answer, int expected)
    {
        using var t = new Decoys.TempDir();
        string folder = t.Sub("s"), calls = Path.Combine(folder, "calls.txt"), stand = Path.Combine(folder, "confirm.cmd");
        File.WriteAllText(stand, "@echo off\r\necho x>>\"" + calls + "\"\r\n" +
            (old ? "if \"%~2\"==\"--lang\" (\r\necho USAGE-OF-THE-OLD-EXE\r\nexit /b 3\r\n)\r\necho SAID\r\n" : "echo SAID%~2-%~3\r\n") +
            "exit /b " + answer + "\r\n");
        foreach (string lang in new[] { "", "ja", "en" })
        {
            File.Delete(calls);
            var r = PowerShell(LoadFunctions + (lang == "" ? "" : "$Lang='" + lang + "';") +
                "function Test-ConfirmOpen { $false }; $Rehearsal='Running'; $IgnoreUnknown=$false; $ConfirmExe='" + stand + "'; 'ANSWER=' + (Get-Blocker)",
                Script("installer-steps.ps1"));
            Assert.True(r.Output.Contains("ANSWER=" + expected), r.Output + r.Error);
            Assert.DoesNotContain("USAGE-OF-THE-OLD-EXE", r.Output);
            // asked again only after a 3 to the first question
            Assert.Equal(old || answer == 3 ? 2 : 1, File.ReadAllLines(calls).Length);
            if (!old && lang != "") Assert.Contains("SAID--lang-" + lang, r.Output);
        }
    }

    // The whole script in its rehearsal form (no service, process or permission is touched): the exit code does not depend on -Lang.
    [Theory]
    [InlineData("check", "Stopped", false, 0)]
    [InlineData("stop", "None", false, 0)]
    [InlineData("restart", "Stopped", false, 0)]
    [InlineData("register", "Stopped", true, 3)]
    public void A_step_ends_the_same_way_with_and_without_the_language(string step, string state, bool failRegister, int code)
    {
        using var t = new Decoys.TempDir();
        string install = t.Sub("app"), list = Path.Combine(t.Sub("s"), "files.txt");
        var lines = new List<string>();
        foreach (string n in new[] { "a", "b", "c" })
        {
            File.WriteAllText(Path.Combine(install, n), n);
            lines.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(n))) + " " + n);
        }
        File.WriteAllLines(list, lines);
        string[] args = ["-Step", step, "-InstallDir", install, "-DataDir", t.Sub("data"), "-FileList", list, "-Rehearsal", state];
        if (failRegister) args = [.. args, "-FailRegister"];
        var none = RunScript(Script("installer-steps.ps1"), args);
        var ja = RunScript(Script("installer-steps.ps1"), [.. args, "-Lang", "ja"]);
        var en = RunScript(Script("installer-steps.ps1"), [.. args, "-Lang", "en"]);
        // a confirmation window that is really open on this machine answers 6 to check and stop, for all three alike
        Assert.True(none.Code == code || (step is "check" or "stop" && none.Code == 6), none.Output);
        Assert.Equal(none.Code, ja.Code);
        Assert.Equal(none.Code, en.Code);
        Assert.Equal(none.Output, ja.Output);
        Assert.DoesNotMatch(Japanese, en.Output.Replace(install, ""));
    }

    // An update cut short leaves the new installer-steps.ps1 beside the old uninstall.ps1, which has no -Lang.
    [Theory]
    [InlineData("param([string]$InstallDir, [string]$DataDir, [string]$Lang = 'ja')\r\n'GOT=' + $Lang", "GOT=en")]
    [InlineData("param([string]$InstallDir, [string]$DataDir)\r\n'GOT=none-' + $args.Count", "GOT=none-0")]
    public void The_language_goes_only_to_an_uninstall_script_that_takes_it(string standIn, string said)
    {
        using var t = new Decoys.TempDir();
        string script = Path.Combine(t.Sub("CC Canary"), "un.ps1");   // the installed place has a space in its name
        File.WriteAllText(script, standIn);
        var r = RunScript(Script("installer-steps.ps1"), ["-Step", "uninstall", "-InstallDir", t.Sub("app"), "-DataDir", t.Sub("data"),
            "-Rehearsal", "Stopped", "-UninstallScript", script, "-Lang", "en"]);
        if (r.Code == 6) return;   // a confirmation window is really open on this machine
        Assert.True(r.Code == 0 && r.Output.Contains(said), r.Code + " " + r.Output);
    }

    // uninstall.ps1 is never run whole. Its clean-up function runs on a scratch folder, once in each language.
    [Fact]
    public void The_uninstall_clean_up_keeps_and_deletes_the_same_things_in_either_language()
    {
        var kept = new Dictionary<string, string>();
        var left = new Dictionary<string, string>();
        var said = new Dictionary<string, string>();
        foreach (string lang in new[] { "ja", "en" })
        {
            using var t = new Decoys.TempDir();
            string root = t.Sub("root");
            var placed = CcCanary.Core.Decoys.DecoyPlacer.Place(root);
            File.WriteAllText(Path.Combine(root, CcCanary.Core.Decoys.DecoyPlan.TailName, "not-mine.txt"), "mine");
            string ledger = Path.Combine(t.Sub("cfg"), "l.json");
            CcCanary.Core.Decoys.LedgerStore.Save(ledger, placed.Ledger);
            var r = PowerShell("[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false);" + LoadFunctions +
                "$Lang='" + lang + "'; $script:Failed=0; $k = Remove-LedgerDecoys '" + ledger + "'; 'KEPT=' + $k + ' FAILED=' + $script:Failed", Script("uninstall.ps1"));
            kept[lang] = r.Output.Split('\n').Select(x => x.Trim()).Single(x => x.StartsWith("KEPT=", StringComparison.Ordinal));
            left[lang] = string.Join("|", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal));
            said[lang] = r.Output.Replace(root, "").Replace(CcCanary.Core.Decoys.DecoyPlan.TailName, "");   // the decoy's own name has a full-width z
        }
        Assert.Equal("KEPT=1 FAILED=0", kept["ja"]);
        Assert.Equal(kept["ja"], kept["en"]);
        Assert.Equal(left["ja"], left["en"]);
        Assert.Matches(Japanese, said["ja"]);
        Assert.DoesNotMatch(Japanese, said["en"]);
    }

    // Nothing but T looks at the language: no decision of uninstall.ps1 can depend on it.
    [Fact]
    public void The_uninstall_script_reads_the_language_only_to_choose_a_text()
    {
        var r = PowerShell(
            "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
            "$reads=@($a.FindAll({param($n) $n -is [System.Management.Automation.Language.VariableExpressionAst] -and $n.VariablePath.UserPath -eq 'Lang' -and " +
            "-not ($n.Parent -is [System.Management.Automation.Language.ParameterAst])},$true)); 'READS=' + $reads.Count", Script("uninstall.ps1"));
        Assert.Equal("READS=0", r.Output.Trim());
    }

    private static (int Code, string Output, string Error) PowerShell(string command, string script) => Start(["-Command", command], script);

    private static (int Code, string Output, string Error) RunScript(string script, string[] args) => Start(["-File", script, .. args], script);

    private static (int Code, string Output, string Error) Start(string[] args, string script)
    {
        string ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo(ps)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (string a in (string[])["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", .. args]) psi.ArgumentList.Add(a);
        psi.Environment["CCC_SCRIPT"] = script;
        using var p = Process.Start(psi)!;
        Task<string> error = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, error.Result);
    }
}
