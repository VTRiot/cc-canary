using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CcCanary.Core.Tests;

/// <summary>The installer and uninstall scripts are only read and parsed here (never run: they change the machine and need an administrator).</summary>
public class InstallScriptTests
{
    private static string RepoRoot()
    {
        string? d = AppContext.BaseDirectory;
        while (d != null && !File.Exists(Path.Combine(d, "CcCanary.slnx"))) d = Path.GetDirectoryName(d);
        return d ?? throw new InvalidOperationException("CcCanary.slnx not found above " + AppContext.BaseDirectory);
    }

    [Theory]
    [InlineData("installer-steps.ps1")]
    [InlineData("uninstall.ps1")]
    [InlineData("build-installer.ps1")]
    [InlineData("publish.ps1")]
    public void The_script_parses_without_a_single_error_and_says_what_it_does_first(string name)
    {
        string path = Path.Combine(RepoRoot(), "tools", "install", name);
        Assert.True(File.Exists(path), path);
        string ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        // the path travels in an environment variable, so it needs no quoting in the command text
        var psi = new ProcessStartInfo(ps)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("$e=$null;$t=$null;[void][System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);'ERRORS=' + @($e).Count");
        psi.Environment["CCC_SCRIPT"] = path;
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd(); string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(o.Trim() == "ERRORS=0", o + err);
        // the first lines are the Japanese explanation the person reads before running it
        string head = string.Join("\n", File.ReadLines(path).Take(25));
        Assert.Contains("何をする", head);
        Assert.Contains("管理者", head);
    }

    [Fact]
    public void Every_install_script_is_ascii_or_utf8_with_a_bom()
    {
        // Windows PowerShell 5.1 reads a file without a BOM in the ANSI code page: Japanese text would be garbled
        string[] files = Directory.GetFiles(Path.Combine(RepoRoot(), "tools", "install"), "*.ps1");
        Assert.True(files.Length >= 4);
        foreach (string f in files)
        {
            byte[] b = File.ReadAllBytes(f);
            bool bom = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
            Assert.True(bom || b.All(x => x < 0x80), f);
        }
    }

    // Counts the calls that could delete more than the one named thing. The install scripts delete only with [IO.File]::Delete(file)
    // and [IO.Directory]::Delete(folder, $false): no delete command of the shell (which takes wildcards and a recurse switch) is used at all.
    private const string DeleteCheck =
        "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
        "$bad=@($a.FindAll({param($n) " +
        "if($n -is [System.Management.Automation.Language.CommandAst]){ return @('Remove-Item','ri','rm','rmdir','rd','del','erase','Clear-Content','cmd','cmd.exe','Invoke-Expression','iex') -contains [string]$n.GetCommandName() } " +
        "if($n -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and [string]$n.Member.Extent.Text -eq 'Delete'){ " +
        "$x=@($n.Arguments); $on=[string]$n.Expression.Extent.Text; " +
        "if($x.Count -eq 1 -and ($on -eq '[IO.File]' -or $on -eq '[IO.Directory]')){ return $false } " +
        "return -not ($x.Count -eq 2 -and $on -eq '[IO.Directory]' -and $x[1].Extent.Text -eq '$false') } " +
        "return $false },$true)); 'ERRORS=' + @($e).Count + ' BAD=' + $bad.Count";

    [Theory]
    [InlineData("installer-steps.ps1")]
    [InlineData("uninstall.ps1")]
    [InlineData("build-installer.ps1")]
    [InlineData("publish.ps1")]
    public void The_script_has_no_delete_that_could_take_more_than_the_named_thing(string name)
    {
        var r = PowerShell(DeleteCheck, Path.Combine(RepoRoot(), "tools", "install", name));
        Assert.True(r.Output.Trim() == "ERRORS=0 BAD=0", name + ": " + r.Output + r.Error);
    }

    [Theory]
    [InlineData("Remove-Item -LiteralPath $p", 1)]
    [InlineData("rm $p", 1)]
    [InlineData("[IO.Directory]::Delete($p, $flag)", 1)]
    [InlineData("$folder.Delete()", 1)]
    [InlineData("Remove-ItemProperty -LiteralPath $k -Name $n", 0)]
    [InlineData("Get-ChildItem -LiteralPath $p -Recurse -File", 0)]
    [InlineData("[IO.File]::Delete($p); [IO.Directory]::Delete($p, $false); [IO.Directory]::Delete($p)", 0)]
    public void The_delete_check_finds_what_it_should_and_nothing_else(string line, int expected)
    {
        // the sample is only parsed, never run
        string file = Path.Combine(Path.GetTempPath(), "ccc-parse-" + Guid.NewGuid().ToString("N") + ".ps1");
        File.WriteAllText(file, line);
        try
        {
            var r = PowerShell(DeleteCheck, file);
            Assert.True(r.Output.Trim() == "ERRORS=0 BAD=" + expected, r.Output + r.Error);
        }
        finally { File.Delete(file); }
    }

    // The .iss: nothing that deletes more than one named thing, nothing that waits for a restart to delete or replace,
    // and no Restart Manager (it would stop the service before the held opponents are asked about).
    private const string IssForbidden =
        @"filesandordirs|DelTree|restartreplace|uninsrestartdelete|uninsdeletekey\b|\[UninstallDelete\]|DeleteFile|RemoveDir|dirifempty|deleteafterinstall|CloseApplications\s*=\s*(yes|force)";

    // T78: the only deletes written in the script itself: the mark of the UAC notice and the chosen language, each by its full name, and its folder when nothing is left in it. The whole line must be the same.
    private static readonly string[] IssAllowed =
    {
        @"DeleteFile(ExpandConstant('{localappdata}\CC Canary\uac_notice_agreed.txt'));",
        @"DeleteFile(ExpandConstant('{localappdata}\CC Canary\language.txt'));",
        @"RemoveDir(ExpandConstant('{localappdata}\CC Canary'));",
    };

    private static List<string> IssProblems(string text)
    {
        var bad = new List<string>();
        string section = "";
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith(';') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) section = line;
            if (IssAllowed.Contains(line)) continue;
            if (Regex.IsMatch(line, IssForbidden, RegexOptions.IgnoreCase)) bad.Add(line);
            // [InstallDelete] may only name single files
            else if (section == "[InstallDelete]" && line.StartsWith("Type:", StringComparison.OrdinalIgnoreCase)
                && (!line.StartsWith("Type: files;", StringComparison.OrdinalIgnoreCase) || line.Contains('*') || line.Contains('?'))) bad.Add(line);
        }
        return bad;
    }

    private static string Iss() => Path.Combine(RepoRoot(), "tools", "install", "CcCanary.iss");

    [Fact]
    public void The_installer_script_has_no_dangerous_delete_and_keeps_its_fixed_settings()
    {
        byte[] b = File.ReadAllBytes(Iss());
        Assert.True(b.Length > 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF, "CcCanary.iss needs a BOM: the Japanese arguments are garbled without it");
        string text = File.ReadAllText(Iss());
        Assert.Empty(IssProblems(text));
        // the allowed deletes run only when the person said the records go too, and the removal went well
        Assert.Matches(@"if RemoveData and \(Code = 0\) then\s+begin\s+DeleteFile\(ExpandConstant\('\{localappdata\}\\CC Canary\\uac_notice_agreed\.txt'\)\);\s+DeleteFile\(ExpandConstant\('\{localappdata\}\\CC Canary\\language\.txt'\)\);\s+RemoveDir\(ExpandConstant\('\{localappdata\}\\CC Canary'\)\);\s+end;", text);
        foreach (string needed in new[] { "CloseApplications=no", "AllowCancelDuringInstall=no", "SetupMutex=CcCanarySetupMutex", "ArchitecturesInstallIn64BitMode=x64compatible", "PrivilegesRequired=admin" })
            Assert.Contains(needed, text);
    }

    [Fact]
    public void The_installer_says_where_and_how_much_before_it_installs_and_has_its_pictures()
    {
        string text = File.ReadAllText(Iss());
        // the place cannot be chosen (the service runs as SYSTEM: its exe must stay where only administrators write), so it has to be shown
        Assert.Contains("\nDisableDirPage=yes", text.Replace("\r", ""));
        Assert.DoesNotContain("DisableReadyPage", text);
        string memo = text[text.IndexOf("function UpdateReadyMemo", StringComparison.Ordinal)..text.IndexOf("procedure ShowDonePicture", StringComparison.Ordinal)];
        Assert.Contains("{app}", memo);
        Assert.Contains("{#InstalledBytes}", memo);
        Assert.Contains("DataDirPath()", memo);
        // every picture the script names is there
        string art = Path.Combine(RepoRoot(), "tools", "install");
        var named = Regex.Matches(text, @"art\\[\w.]+").Select(m => m.Value).Where(n => !n.EndsWith(".py", StringComparison.Ordinal)).Distinct().ToList();
        Assert.True(named.Count(n => n.Contains("done_")) == 5, string.Join(",", named));
        Assert.All(named, n => Assert.True(File.Exists(Path.Combine(art, n)), n));
    }

    [Fact]
    public void An_update_takes_away_what_1_5_2_put_there_and_is_not_handed_out_now()
    {
        string text = File.ReadAllText(Iss()).Replace("\r", "");
        foreach (string name in new[] { "CcCanary.Confirm.pdb", "CcCanary.Core.pdb", "CcCanary.Service.pdb", "CcCanary.Tray.pdb", "CcCanary.Ui.pdb", "CcCanary.Window.pdb",
            @"amd64\msdia140.dll", @"amd64\KernelTraceControl.dll" })
            Assert.Contains("\nType: files; Name: \"{app}\\" + name + "\"\n", text);
    }

    [Theory]
    [InlineData("[InstallDelete]\nType: filesandordirs; Name: \"{app}\"", 1)]
    [InlineData("[InstallDelete]\nType: files; Name: \"{app}\\*.dll\"", 1)]
    [InlineData("[Files]\nSource: a; DestDir: b; Flags: restartreplace", 1)]
    [InlineData("[Registry]\nRoot: HKLM; Flags: uninsdeletekey", 1)]
    [InlineData("CloseApplications=yes", 1)]
    [InlineData("  DelTree(x, True, True, True);", 1)]
    [InlineData("; DelTree is not used", 0)]
    [InlineData("DeleteFile(ExpandConstant('{localappdata}\\CC Canary\\uac_notice_agreed.txt'));", 0)]
    [InlineData("DeleteFile(ExpandConstant('{localappdata}\\CC Canary\\*'));", 1)]
    [InlineData("DeleteFile(ExpandConstant('{localappdata}\\CC Canary\\language.txt'));", 0)]
    [InlineData("RemoveDir(ExpandConstant('{localappdata}'));", 1)]
    [InlineData("RemoveDir(ExpandConstant('{localappdata}\\CC Canary')); DelTree(x, True, True, True);", 1)]
    [InlineData("[InstallDelete]\nType: files; Name: \"{app}\\a.json\"", 0)]
    [InlineData("[Registry]\nRoot: HKCU; Flags: uninsdeletevalue uninsdeletekeyifempty", 0)]
    public void The_installer_check_finds_what_it_should_and_nothing_else(string sample, int expected) =>
        Assert.Equal(expected, IssProblems(sample).Count);

    // Every file the service writes into its settings folder (the names come from EngineOptions and the savers: .new / .tmp while writing,
    // .corrupt when set aside). -RemoveData deletes by name only, so a name missing here stays behind.
    [Theory]
    [InlineData("password.json")]
    [InlineData("password.json.new")]
    [InlineData("places.json")]
    [InlineData("places.json.new")]
    [InlineData("places.json.corrupt")]
    [InlineData("attribution.json")]
    [InlineData("attribution.json.new")]
    [InlineData("attribution.json.corrupt")]
    [InlineData("stopped.json")]
    [InlineData("stopped.json.tmp")]
    [InlineData("stopped.json.corrupt")]
    [InlineData("rings.jsonl")]
    [InlineData("rings.1.jsonl")]
    public void RemoveData_names_every_file_the_service_writes(string name) =>
        Assert.Contains("'" + name + "'", File.ReadAllText(Path.Combine(RepoRoot(), "tools", "install", "uninstall.ps1")));

    // The clean-up of uninstall.ps1 itself is never run (it changes the machine). Its functions are taken out of the parsed script and run here on a record in a scratch folder
    // that stands for a drive root (Test-IsDriveRoot is replaced after they are defined).
    private const string CleanRoot =
        "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
        "$a.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst]},$true) | ForEach-Object { . ([ScriptBlock]::Create($_.Extent.Text)) };" +
        "function Test-IsDriveRoot([string]$path) { return $path.TrimEnd([char]92) -eq $env:CCC_FAKE_ROOT };" +
        "$script:Failed=0; $k = Remove-LedgerDecoys $env:CCC_LEDGER; 'KEPT=' + $k";

    [Fact]
    public void The_uninstall_clean_up_of_a_root_takes_only_the_recorded_decoys_in_the_two_folders()
    {
        using var t = new Decoys.TempDir();
        string root = t.Sub("root");
        File.WriteAllText(Path.Combine(root, "pagefile.txt"), "mine");
        using var asRoot = CcCanary.Core.Places.PlacePaths.TreatAsRootForTest(root);
        var placed = CcCanary.Core.Decoys.DecoyPlacer.Place(root);
        string unknown = Path.Combine(root, CcCanary.Core.Decoys.DecoyPlan.TailName, "not-mine.txt");
        File.WriteAllText(unknown, "mine");
        // the record also names the person's own file, with its true size and hash: it is kept all the same
        var own = new CcCanary.Core.Decoys.LedgerEntry("pagefile.txt", CcCanary.Core.Decoys.DecoyKind.TopFile, 4,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("mine"u8.ToArray())), DateTimeOffset.UtcNow);
        string ledger = Path.Combine(t.Sub("cfg"), "l.json");
        CcCanary.Core.Decoys.LedgerStore.Save(ledger, placed.Ledger with { Entries = placed.Ledger.Entries.Append(own).ToList() });
        var r = PowerShell("$env:CCC_FAKE_ROOT='" + root + "';$env:CCC_LEDGER='" + ledger + "';" + CleanRoot, Path.Combine(RepoRoot(), "tools", "install", "uninstall.ps1"));
        Assert.True(r.Output.Contains("KEPT=2"), r.Output + r.Error);   // the person's file, and the tail folder that holds an unknown file
        Assert.Equal(new[] { "pagefile.txt", CcCanary.Core.Decoys.DecoyPlan.TailName, Path.Combine(CcCanary.Core.Decoys.DecoyPlan.TailName, "not-mine.txt") }.OrderBy(x => x, StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p)).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(@"Q:\", "True")]
    [InlineData(@"Q:\Data", "False")]
    public void The_uninstall_script_builds_paths_on_a_root_with_the_separator(string path, string isRoot)
    {
        // strings only: drive Q: does not exist here
        var r = PowerShell(
            "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
            "$a.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst]},$true) | ForEach-Object { . ([ScriptBlock]::Create($_.Extent.Text)) };" +
            "$root=[IO.Path]::GetFullPath('" + path + "'); $at = Test-IsDriveRoot $root; [string]$at + '|' + $root + '|' + [IO.Path]::Combine($root,'1000c000\\x.txt')",
            Path.Combine(RepoRoot(), "tools", "install", "uninstall.ps1"));
        Assert.Equal(isRoot + "|" + path + "|" + path.TrimEnd('\\') + @"\1000c000\x.txt", r.Output.Trim());
    }

    // Takes the functions out of a parsed install script without running the script.
    private const string LoadFunctions =
        "$t=$null;$e=$null;$a=[System.Management.Automation.Language.Parser]::ParseFile($env:CCC_SCRIPT,[ref]$t,[ref]$e);" +
        "$a.FindAll({param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst]},$true) | ForEach-Object { . ([ScriptBlock]::Create($_.Extent.Text)) };";

    private const string RecordName = "20260101T000000000Z-0123456789abcdef0123456789abcdef.json";

    private static string Script(string name) => Path.Combine(RepoRoot(), "tools", "install", name);

    private static void Junction(string link, string target)
    {
        var r = PowerShell("[void](New-Item -ItemType Junction -Path '" + link + "' -Target '" + target + "')", Script("uninstall.ps1"));
        Assert.True(Directory.Exists(link), r.Output + r.Error);
    }

    // -RemoveData and the folder of the detection records: only files of the service's name form go; the folder goes when nothing else is in it.
    [Fact]
    public void RemoveData_takes_only_the_record_files_out_of_the_history_folder()
    {
        using var t = new Decoys.TempDir();
        string history = t.Sub("history");
        string[] ours = { RecordName, RecordName + ".tmp" };
        string[] others = { "mine.txt", RecordName + ".bak", "x" + RecordName, RecordName.Replace("0123456789abcdef", "FEDCBA9876543210") };
        foreach (string n in ours.Concat(others)) File.WriteAllText(Path.Combine(history, n), "x");
        string folderWithTheName = Path.Combine(history, RecordName.Replace("2026", "2025"));
        Directory.CreateDirectory(folderWithTheName);
        string command = LoadFunctions + "Remove-History '" + history + "'";

        // and -RemoveData calls exactly this
        Assert.Contains("Remove-History (Join-Path $DataDir 'history')", File.ReadAllText(Script("uninstall.ps1")));

        var r = PowerShell(command, Script("uninstall.ps1"));
        Assert.Equal(others.Append(Path.GetFileName(folderWithTheName)).OrderBy(x => x, StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(history).Select(p => Path.GetFileName(p)).OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(r.Error.Length == 0, r.Error);

        // with nothing else inside, the folder goes too
        foreach (string n in others) File.Delete(Path.Combine(history, n));
        Directory.Delete(folderWithTheName);
        File.WriteAllText(Path.Combine(history, RecordName), "x");
        r = PowerShell(command, Script("uninstall.ps1"));
        Assert.False(Directory.Exists(history), r.Output + r.Error);
    }

    [Fact]
    public void RemoveData_takes_the_watched_time_files_and_the_history_folder_is_then_empty_and_gone()
    {
        using var t = new Decoys.TempDir();
        string history = t.Sub("history");
        foreach (string n in new[] { "watched.json", "watched.1.json", "watched.json.tmp", RecordName }) File.WriteAllText(Path.Combine(history, n), "x");
        var r = PowerShell(LoadFunctions + "Remove-History '" + history + "'", Script("uninstall.ps1"));
        Assert.False(Directory.Exists(history), r.Output + r.Error);
    }

    [Fact]
    public void A_history_folder_that_is_a_link_is_left_alone_by_both_scripts()
    {
        using var t = new Decoys.TempDir();
        string data = t.Sub("data"), elsewhere = t.Sub("elsewhere");
        string outside = Path.Combine(elsewhere, RecordName);
        File.WriteAllText(outside, "x");
        string link = Path.Combine(data, "history");
        Junction(link, elsewhere);
        try
        {
            var r = PowerShell(LoadFunctions + "Remove-History '" + link + "'", Script("uninstall.ps1"));
            Assert.True(File.Exists(outside) && Directory.Exists(link), r.Output + r.Error);
            r = PowerShell(LoadFunctions + "Get-SettingsItems '" + data + "'", Script("installer-steps.ps1"));
            Assert.Equal(link, r.Output.Trim());
        }
        finally { Directory.Delete(link); }   // the link itself only
    }

    // The permissions of everything the service left are put back to those of the settings folder: the records too.
    [Fact]
    public void The_installer_resets_the_permissions_of_the_history_folder_as_well()
    {
        using var t = new Decoys.TempDir();
        string data = t.Sub("data");
        var expected = new List<string> { Path.Combine(data, "password.json") };
        File.WriteAllText(expected[0], "x");
        foreach (string folder in new[] { "ledgers", "history" })
        {
            string sub = Path.Combine(data, folder);
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "a.json"), "x");
            expected.Add(sub);
            expected.Add(Path.Combine(sub, "a.json"));
        }
        var r = PowerShell(LoadFunctions + "Get-SettingsItems '" + data + "'", Script("installer-steps.ps1"));
        Assert.Equal(expected.OrderBy(x => x, StringComparer.Ordinal),
            r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).OrderBy(x => x, StringComparer.Ordinal));
        // and the registration walks exactly this list
        Assert.Contains("foreach ($item in @(Get-SettingsItems $DataDir))", File.ReadAllText(Script("installer-steps.ps1")));
    }

    private static (int Code, string Output, string Error) PowerShell(string command, string script)
    {
        string ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo(ps)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command }) psi.ArgumentList.Add(a);
        psi.Environment["CCC_SCRIPT"] = script;
        using var p = Process.Start(psi)!;
        Task<string> error = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, error.Result);
    }
}
