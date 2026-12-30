using System.Diagnostics;
using CcCanary.Core.Places;
using CcCanary.Core.Tests.Decoys;

namespace CcCanary.Core.Tests.Places;

public class PlaceRulesTests
{
    // Folders that are only ever written as strings here (Windows, Program Files, drive roots...) are refused before the disk is looked at.
    private static readonly PlaceRuleContext Real = PlaceRuleContext.ForThisMachine(@"C:\ProgramData\CC Canary");

    [Theory]
    [InlineData(@"C:\Windows", PlaceRefusal.SystemFolder)]
    [InlineData(@"C:\Windows\System32\drivers", PlaceRefusal.SystemFolder)]
    [InlineData(@"C:\Program Files", PlaceRefusal.SystemFolder)]
    [InlineData(@"C:\Program Files\Some App\data", PlaceRefusal.SystemFolder)]
    [InlineData(@"C:\Program Files (x86)", PlaceRefusal.SystemFolder)]
    [InlineData(@"C:\ProgramData", PlaceRefusal.SharedRoot)]
    [InlineData(@"C:\ProgramData\", PlaceRefusal.SharedRoot)]
    [InlineData(@"C:\Users", PlaceRefusal.UserProfileRoot)]
    [InlineData(@"C:\Users\someone", PlaceRefusal.UserProfileRoot)]
    [InlineData(@"C:\Users\someone\", PlaceRefusal.UserProfileRoot)]
    [InlineData(@"C:\ProgramData\CC Canary", PlaceRefusal.OwnFolder)]
    [InlineData(@"C:\ProgramData\CC Canary\ledgers", PlaceRefusal.OwnFolder)]
    [InlineData(@"C:\PROGRA~1\x", PlaceRefusal.SystemFolder)]   // .NET expands a real short name before the rules see it: Program Files is refused by its long name
    [InlineData(@"C:\ZZZZZZ~1\x", PlaceRefusal.ShortName)]      // a short-looking name that is not expanded is refused as it stands
    [InlineData("", PlaceRefusal.NotFullPath)]
    [InlineData("   ", PlaceRefusal.NotFullPath)]
    [InlineData(@"relative\folder", PlaceRefusal.NotFullPath)]
    [InlineData(@"C:folder", PlaceRefusal.NotFullPath)]
    [InlineData(@"\\server\share\folder", PlaceRefusal.NotFullPath)]
    [InlineData(@"\\?\C:\folder", PlaceRefusal.NotFullPath)]
    public void Folders_that_cannot_be_guarded_are_refused_by_their_name_alone(string path, PlaceRefusal expected)
    {
        Assert.Equal(expected, PlaceRules.Check(path, Real));
    }

    [Fact]
    public void A_null_path_is_refused()
    {
        Assert.Equal(PlaceRefusal.NotFullPath, PlaceRules.Check(null, Real));
    }

    [Fact]
    public void A_folder_inside_a_profile_or_inside_ProgramData_is_not_refused_by_name()
    {
        // not on disk, so the answer is NotFound (the name rules did not refuse it)
        string missing = Guid.NewGuid().ToString("N");
        Assert.Equal(PlaceRefusal.NotFound, PlaceRules.Check(@"C:\Users\someone\" + missing, Real));
        Assert.Equal(PlaceRefusal.NotFound, PlaceRules.Check(@"C:\ProgramData\" + missing, Real));
    }

    private static PlaceRuleContext Fake(TempDir t) => new(t.Sub("Win"), new[] { t.Sub("PF") }, t.Sub("PD"), t.Sub("Users"), t.Sub("Own"));

    [Fact]
    public void The_same_rules_hold_for_folders_that_exist()
    {
        using var t = new TempDir();
        var ctx = Fake(t);
        Directory.CreateDirectory(Path.Combine(ctx.UsersDir, "bob", "Documents"));
        Directory.CreateDirectory(Path.Combine(ctx.ProgramDataDir, "SomeApp"));
        Directory.CreateDirectory(Path.Combine(ctx.WindowsDir, "System32"));
        Assert.Equal(PlaceRefusal.SystemFolder, PlaceRules.Check(ctx.WindowsDir, ctx));
        Assert.Equal(PlaceRefusal.SystemFolder, PlaceRules.Check(Path.Combine(ctx.WindowsDir, "System32"), ctx));
        Assert.Equal(PlaceRefusal.SystemFolder, PlaceRules.Check(ctx.ProgramFilesDirs[0], ctx));
        Assert.Equal(PlaceRefusal.SharedRoot, PlaceRules.Check(ctx.ProgramDataDir, ctx));
        Assert.Equal(PlaceRefusal.UserProfileRoot, PlaceRules.Check(ctx.UsersDir, ctx));
        Assert.Equal(PlaceRefusal.UserProfileRoot, PlaceRules.Check(Path.Combine(ctx.UsersDir, "bob"), ctx));
        Assert.Equal(PlaceRefusal.OwnFolder, PlaceRules.Check(ctx.OwnDir, ctx));
        Assert.Equal(PlaceRefusal.None, PlaceRules.Check(Path.Combine(ctx.UsersDir, "bob", "Documents"), ctx));
        Assert.Equal(PlaceRefusal.None, PlaceRules.Check(Path.Combine(ctx.ProgramDataDir, "SomeApp"), ctx));
        Assert.Equal(PlaceRefusal.None, PlaceRules.Check(Path.Combine(ctx.ProgramDataDir, "SomeApp") + "\\", ctx));   // a trailing separator is the same folder
    }

    [Fact]
    public void A_missing_folder_a_file_and_a_link_are_refused()
    {
        using var t = new TempDir();
        var ctx = Fake(t);
        string work = t.Sub("work");
        Assert.Equal(PlaceRefusal.NotFound, PlaceRules.Check(Path.Combine(work, "nope"), ctx));
        string file = Path.Combine(work, "a.txt");
        File.WriteAllText(file, "x");
        Assert.Equal(PlaceRefusal.NotFound, PlaceRules.Check(file, ctx));

        string real = t.Sub("real");
        string link = Path.Combine(work, "link");
        var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + link + "\" \"" + real + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        try
        {
            Assert.True(Directory.Exists(link), "the test could not make a junction");
            Assert.Equal(PlaceRefusal.ReparsePoint, PlaceRules.Check(link, ctx));
            Assert.Equal(PlaceRefusal.None, PlaceRules.Check(real, ctx));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link, false);   // removes the link only (the test made it)
        }
    }

    [Fact]
    public void An_ordinary_folder_on_this_machines_NTFS_disk_passes_with_the_volume_check_on()
    {
        using var t = new TempDir();
        var ctx = Fake(t);
        Assert.True(ctx.CheckVolume);
        Assert.Equal(PlaceRefusal.None, PlaceRules.Check(t.Sub("ok"), ctx));
    }

    [Fact]
    public void Every_refusal_has_words_for_the_person()
    {
        foreach (var r in Enum.GetValues<PlaceRefusal>().Where(r => r != PlaceRefusal.None))
            Assert.False(string.IsNullOrWhiteSpace(PlaceRules.Words(r)), r.ToString());
    }
}
