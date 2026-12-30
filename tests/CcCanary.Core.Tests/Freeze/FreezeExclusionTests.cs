using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Freeze;

/// <summary>Pure decisions on made-up (name, path) pairs. No real process is looked at or touched.</summary>
public class FreezeExclusionTests
{
    private static FreezeExclusionPolicy Policy() => new(
        selfPid: 4242,
        selfDirectories: new[] { @"C:\Program Files\CC Canary" },
        systemRoot: @"C:\Windows",
        securityDirectories: new[] { @"C:\ProgramData\Microsoft\Windows Defender", @"C:\Program Files\Windows Defender" });

    private static FreezeCandidate C(int pid, string name, string? path) => new(pid, name, path);

    [Theory]
    [InlineData("csrss.exe", @"C:\Windows\System32\csrss.exe")]
    [InlineData("LSASS.EXE", @"c:\windows\system32\lsass.exe")]
    [InlineData("services.exe", @"C:\Windows\System32\services.exe")]
    [InlineData("wininit.exe", @"C:\Windows\System32\wininit.exe")]
    [InlineData("services.exe", null)]   // path unreadable: when in doubt, protected
    public void System_processes_are_protected(string name, string? path)
        => Assert.Equal(FreezeVerdict.ProtectedSystem, Policy().Evaluate(C(500, name, path), FreezeRole.Culprit));

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Pid_0_and_4_are_protected_whatever_they_say(int pid)
        => Assert.Equal(FreezeVerdict.ProtectedSystem, Policy().Evaluate(C(pid, "whatever.exe", @"C:\Users\x\whatever.exe"), FreezeRole.Culprit));

    [Fact]
    public void A_same_named_file_outside_system32_is_not_the_system_process_and_may_be_frozen()
        => Assert.Equal(FreezeVerdict.Freeze, Policy().Evaluate(C(900, "lsass.exe", @"C:\Users\x\AppData\Local\Temp\lsass.exe"), FreezeRole.Culprit));

    [Fact]
    public void Ordinary_tools_in_system32_may_be_frozen()
    {
        var p = Policy();
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(C(901, "robocopy.exe", @"C:\Windows\System32\robocopy.exe"), FreezeRole.Culprit));
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(C(902, "rm.exe", @"C:\Program Files\Git\usr\bin\rm.exe"), FreezeRole.Culprit));
        Assert.True(p.MayFreeze(C(903, "node.exe", @"C:\Program Files\nodejs\node.exe"), FreezeRole.Ancestor));
    }

    [Fact]
    public void CC_Canary_itself_is_protected_by_pid_and_by_folder()
    {
        var p = Policy();
        Assert.Equal(FreezeVerdict.ProtectedSelf, p.Evaluate(C(4242, "anything.exe", null), FreezeRole.Culprit));
        Assert.Equal(FreezeVerdict.ProtectedSelf, p.Evaluate(C(1, "CcCanary.Tray.exe", @"C:\Program Files\CC Canary\CcCanary.Tray.exe"), FreezeRole.Culprit));
        // a folder with the same start but another name is not ours
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(C(2, "x.exe", @"C:\Program Files\CC Canary Clone\x.exe"), FreezeRole.Culprit));
    }

    [Fact]
    public void Security_software_is_protected_only_where_it_really_lives()
    {
        var p = Policy();
        Assert.Equal(FreezeVerdict.ProtectedSecuritySoftware, p.Evaluate(C(10, "MsMpEng.exe", @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe"), FreezeRole.Culprit));
        Assert.Equal(FreezeVerdict.ProtectedSecuritySoftware, p.Evaluate(C(11, "MsMpEng.exe", null), FreezeRole.Culprit));
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(C(12, "MsMpEng.exe", @"C:\Users\x\Downloads\MsMpEng.exe"), FreezeRole.Culprit));
    }

    [Fact]
    public void Explorer_is_never_frozen_as_an_ancestor_and_goes_to_its_own_flow_as_the_culprit()
    {
        var p = Policy();
        var ex = C(20, "explorer.exe", @"C:\Windows\explorer.exe");
        Assert.Equal(FreezeVerdict.ProtectedExplorerAncestor, p.Evaluate(ex, FreezeRole.Ancestor));
        Assert.Equal(FreezeVerdict.ExplorerCulpritOwnFlow, p.Evaluate(ex, FreezeRole.Culprit));
        Assert.False(p.MayFreeze(ex, FreezeRole.Culprit));
        // a fake explorer elsewhere is an ordinary program
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(C(21, "explorer.exe", @"C:\Users\x\explorer.exe"), FreezeRole.Culprit));
    }

    [Fact]
    public void Terminals_and_editors_are_not_frozen_as_ancestors_only()
    {
        var p = Policy();
        var wt = C(30, "WindowsTerminal.exe", @"C:\Program Files\WindowsApps\x\WindowsTerminal.exe");
        Assert.Equal(FreezeVerdict.ProtectedHostWindow, p.Evaluate(wt, FreezeRole.Ancestor));
        Assert.Equal(FreezeVerdict.Freeze, p.Evaluate(wt, FreezeRole.Culprit));
    }
}
