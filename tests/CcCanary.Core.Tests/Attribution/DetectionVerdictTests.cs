using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// 1.4 T9: the table of the verdict and the table of the command lines, every row.
public class DetectionVerdictTests
{
    [Theory]
    // powershell / pwsh
    [InlineData("powershell.exe", "powershell -File a.ps1", ScriptRole.File)]
    [InlineData("powershell.exe", "powershell -NoExit -File a.ps1", ScriptRole.File)]
    [InlineData("powershell.exe", "powershell -ExecutionPolicy Bypass -f a.ps1", ScriptRole.File)]
    [InlineData("powershell.exe", "powershell -File -", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell -Command Get-Date", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell -c Get-Date", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell -EncodedCommand AAAA", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell -enc AAAA", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell -e AAAA", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell -NoExit -Command Get-Date", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell Get-Date", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell a.ps1", ScriptRole.File)]
    [InlineData("pwsh.exe", "pwsh a.ps1", ScriptRole.File)]
    [InlineData("pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -nop -w hidden -c ls", ScriptRole.Inline)]
    [InlineData("powershell.exe", "powershell", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell -NoProfile", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell -NoExit", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell -Command -", ScriptRole.Window)]
    [InlineData("powershell.exe", "powershell -Strange", ScriptRole.Unreadable)]
    [InlineData("powershell.exe", "powershell -Strange value", ScriptRole.Unreadable)]
    // cmd
    [InlineData("cmd.exe", "C:\\Windows\\System32\\cmd.exe /c del x", ScriptRole.Inline)]
    [InlineData("cmd.exe", "cmd /d /s /c \"del x\"", ScriptRole.Inline)]
    [InlineData("cmd.exe", "cmd /r dir", ScriptRole.Inline)]
    [InlineData("cmd.exe", "cmd /c x.cmd", ScriptRole.File)]
    [InlineData("cmd.exe", "cmd /c \"C:\\a b\\x.bat\" arg", ScriptRole.File)]
    [InlineData("cmd.exe", "cmd", ScriptRole.Window)]
    [InlineData("cmd.exe", "cmd /k x.bat", ScriptRole.Window)]
    [InlineData("cmd.exe", "cmd /c", ScriptRole.Unreadable)]
    // bash / sh
    [InlineData("bash.exe", "bash -c \"rm x\"", ScriptRole.Inline)]
    [InlineData("bash.exe", "bash -lc \"rm x\"", ScriptRole.Inline)]
    [InlineData("bash.exe", "bash -ic \"rm x\"", ScriptRole.Window)]
    [InlineData("sh.exe", "sh a.sh", ScriptRole.File)]
    [InlineData("bash.exe", "bash -i a.sh", ScriptRole.File)]
    [InlineData("bash.exe", "bash", ScriptRole.Window)]
    [InlineData("bash.exe", "bash -i", ScriptRole.Window)]
    [InlineData("bash.exe", "bash --login -i", ScriptRole.Window)]
    [InlineData("bash.exe", "bash --strange x", ScriptRole.Unreadable)]
    // python
    [InlineData("python.exe", "python -c \"print(1)\"", ScriptRole.Inline)]
    [InlineData("python.exe", "python -c -i", ScriptRole.Inline)]
    [InlineData("pythonw.exe", "pythonw -m http.server", ScriptRole.Inline)]
    [InlineData("py.exe", "py -3.12 a.py", ScriptRole.File)]
    [InlineData("python.exe", "python -u -W ignore a.py", ScriptRole.File)]
    [InlineData("python.exe", "python -i a.py", ScriptRole.File)]
    [InlineData("python.exe", "python", ScriptRole.Window)]
    [InlineData("python.exe", "python -i", ScriptRole.Window)]
    [InlineData("python.exe", "python -", ScriptRole.Window)]
    [InlineData("python.exe", "python -- a.py", ScriptRole.File)]
    [InlineData("python.exe", "python -- -", ScriptRole.Window)]
    [InlineData("node.exe", "node -- -", ScriptRole.Window)]
    [InlineData("bash.exe", "bash -- -", ScriptRole.Window)]
    [InlineData("bash.exe", "bash -s -c \"rm x\"", ScriptRole.Inline)]
    [InlineData("bash.exe", "bash -s a.sh", ScriptRole.Window)]
    [InlineData("node.exe", "node --title \"a\\\"b\" -e \"0\"", ScriptRole.Inline)]
    [InlineData("python.exe", "python \"C:\\a b\\x.py\" -c", ScriptRole.File)]
    [InlineData("wscript.exe", "wscript /?", ScriptRole.Unreadable)]
    // node
    [InlineData("node.exe", "node -e \"1\"", ScriptRole.Inline)]
    [InlineData("node.exe", "node -p 1", ScriptRole.Inline)]
    [InlineData("node.exe", "node --eval=1", ScriptRole.Inline)]
    [InlineData("node.exe", "node --print 1", ScriptRole.Inline)]
    [InlineData("node.exe", "C:\\Program Files\\nodejs\\node.exe a.js", ScriptRole.File)]
    [InlineData("node.exe", "node -r hook a.js", ScriptRole.File)]
    [InlineData("node.exe", "node", ScriptRole.Window)]
    [InlineData("node.exe", "node -i", ScriptRole.Window)]
    [InlineData("node.exe", "node -", ScriptRole.Window)]
    [InlineData("node.exe", "node --strange value", ScriptRole.Unreadable)]
    // wscript / cscript / mshta
    [InlineData("wscript.exe", "wscript //B a.vbs", ScriptRole.File)]
    [InlineData("cscript.exe", "cscript a.js", ScriptRole.File)]
    [InlineData("mshta.exe", "mshta javascript:close()", ScriptRole.Inline)]
    [InlineData("cscript.exe", "cscript //nologo", ScriptRole.Unreadable)]
    // not in the table, no command line
    [InlineData("ping.exe", "ping -c x", ScriptRole.Unreadable)]
    [InlineData("python.exe", null, ScriptRole.Unreadable)]
    [InlineData("python.exe", "  ", ScriptRole.Unreadable)]
    public void The_command_line_table(string image, string? line, ScriptRole expected) => Assert.Equal(expected, DetectionVerdict.RoleOf(image, line));

    private static ProcessRecord R(int pid, int parent, string name, string? line = null, bool unconfirmed = false) => new(new ProcessIdentity(pid, pid), parent, name, null, line, null, null, unconfirmed);

    private static VerdictKind Judge(ProcessRecord? self, params ProcessRecord[] above) =>
        DetectionVerdict.Judge(AttributionKind.Unique, AckReason.None, new[] { new Lineage(new ProcessIdentity(9, 9), self, above) }, AgentRegistry.Default());

    [Fact]
    public void The_verdict_table()
    {
        var python = R(9, 5, "python.exe", "python a.py");
        var explorer = R(5, 4, "explorer.exe");
        var lineage = new[] { new Lineage(python.Identity, python, new[] { explorer }) };
        var agents = AgentRegistry.Default();
        Assert.Equal(VerdictKind.Script, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.None, lineage, agents));
        // row 1
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Multiple, AckReason.None, lineage, agents));
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Unknown, AckReason.None, lineage, agents));
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.None, null, agents));
        // row 2
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.UnseenTouches, lineage, agents));
        // B66: something left running says nothing about who deleted; beside another reason that one still holds
        Assert.Equal(VerdictKind.Script, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.LeftUnstopped, lineage, agents));
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.LeftUnstopped | AckReason.UnseenTouches, lineage, agents));
        // row 3
        Assert.Equal(VerdictKind.Unknown, Judge(null));
        Assert.Equal(VerdictKind.Unknown, Judge(R(9, 0, "python.exe", "python a.py", unconfirmed: true)));
        Assert.Equal(VerdictKind.Unknown, DetectionVerdict.Judge(AttributionKind.Unique, AckReason.None, new[] { lineage[0] with { ViaWsl = true } }, agents));
        // row 4: an agent anywhere in the chain, also when the chain above it is cut; before an agent is reached, a cut chain says nothing
        Assert.Equal(VerdictKind.Ai, Judge(R(9, 0, "claude.exe")));
        Assert.Equal(VerdictKind.Ai, Judge(python, R(5, 777, "claude.exe")));
        // row 5
        Assert.Equal(VerdictKind.Unknown, Judge(python));
        Assert.Equal(VerdictKind.Unknown, Judge(python, R(5, 777, "cmd.exe")));
        Assert.Equal(VerdictKind.Script, Judge(R(9, 0, "python.exe", "python a.py")));
        foreach (string root in new[] { "explorer.exe", "services.exe", "wininit.exe", "winlogon.exe", "userinit.exe" }) Assert.Equal(VerdictKind.Script, Judge(python, R(5, 4, root)));
        Assert.Equal(VerdictKind.Unknown, Judge(python, R(5, 9, "explorer.exe")));   // a loop
        Assert.Equal(VerdictKind.Unknown, Judge(python, Enumerable.Range(100, ProcessTable.MaxChainDepth).Select(i => R(i, 0, "x.exe")).ToArray()));
        // row 6
        Assert.Equal(VerdictKind.Unknown, Judge(python, R(5, 0, "node.exe")));
        Assert.Equal(VerdictKind.Unknown, Judge(R(9, 0, "node.exe")));
        // row 7: the owner or its direct parent only
        Assert.Equal(VerdictKind.Script, Judge(R(9, 5, "robocopy.exe"), R(5, 0, "cmd.exe", "cmd /c x")));
        Assert.Equal(VerdictKind.Unknown, Judge(R(9, 5, "robocopy.exe"), R(5, 4, "other.exe"), R(4, 0, "cmd.exe", "cmd /c x")));
        // row 8
        Assert.Equal(VerdictKind.Unknown, Judge(R(9, 0, "cmd.exe", "cmd")));
    }

    [Fact]
    public void Passing_says_how_the_command_was_given()
    {
        Assert.Equal("file", DetectionVerdict.Passing(R(1, 0, "python.exe", "python a.py")));
        Assert.Equal("inline", DetectionVerdict.Passing(R(1, 0, "cmd.exe", "cmd /c x")));
        Assert.Null(DetectionVerdict.Passing(R(1, 0, "cmd.exe", "cmd")));
        Assert.Null(DetectionVerdict.Passing(R(1, 0, "ping.exe", "ping x")));
        Assert.Null(DetectionVerdict.Passing(null));
    }
}
