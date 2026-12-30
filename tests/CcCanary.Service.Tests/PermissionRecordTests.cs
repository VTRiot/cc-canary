using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

/// <summary>B95: what needs no session of the source's part, and the engine's wiring.</summary>
public class PermissionRecordTests
{
    private const string V3 = @"\Device\HarddiskVolume3";

    private static EtwAttributionSource Source()
    {
        var s = new EtwAttributionSource(null, () => new VolumeReading([(V3, "C:")], [], [], true), TimeSpan.Zero, TimeSpan.FromHours(1));
        s.LoadVolumes();
        return s;
    }

    private static byte[] SetSecurity(ulong fileObject)
    {
        var data = new byte[40];
        BitConverter.TryWriteBytes(data.AsSpan(0), 0xAAAAUL);      // the request
        BitConverter.TryWriteBytes(data.AsSpan(8), fileObject);
        return data;
    }

    private static bool Ask(IPermissionCheck check, string path, long brokeAt)
    {
        var got = new TaskCompletionSource<bool>();
        check.Ask(path, brokeAt, b => got.SetResult(b));
        Assert.True(Wait.Until(() => got.Task.IsCompleted, 5000), "no answer");
        return got.Task.GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData("as measured", true)]
    [InlineData("another object", false)]
    [InlineData("closed meanwhile", false)]
    [InlineData("32 bit", false)]
    [InlineData("short", false)]
    public void A_set_security_event_on_an_opened_decoy_answers_the_break_of_that_decoy(string how, bool expected)
    {
        using var s = Source();
        s.Permissions.Open();
        s.OnOpenedObject(5, V3 + @"\u\1000c000\a.txt");
        if (how == "closed meanwhile") s.OnOpenedObject(5, V3 + @"\u\other.txt");
        var data = how == "short" ? new byte[12] : SetSecurity(how == "another object" ? 6UL : 5UL);
        bool Once()
        {
            long broke = Stopwatch.GetTimestamp();
            s.OnSetSecurity(data, how == "32 bit" ? 4 : 8, broke);
            return Ask(s.PermissionCheck!, @"C:\u\1000c000\a.txt", broke);
        }
        if (expected) Assert.True(Wait.Until(Once, 20000), "never answered yes");   // again, if the machine stood still for the half second between the two lines
        else Assert.False(Once());
    }

    [Fact]
    public void A_source_that_reads_nothing_answers_no_at_once()
    {
        using var s = Source();
        s.OnOpenedObject(5, V3 + @"\u\1000c000\a.txt");
        long broke = Stopwatch.GetTimestamp();
        s.OnSetSecurity(SetSecurity(5), 8, broke);
        bool? got = null;
        s.PermissionCheck!.Ask(@"C:\u\1000c000\a.txt", broke, b => got = b);
        Assert.False(got);   // answered already, on this thread
    }

    private sealed class Says(bool yes) : IPermissionCheck
    {
        public int Asked;
        public void Ask(string path, long brokeAt, Action<bool> answer) { Interlocked.Increment(ref Asked); answer(yes); }
    }

    [Theory]
    [InlineData(true, false, 1, 0)]    // recorded: no ring
    [InlineData(false, false, 1, 1)]   // not recorded: a ring
    [InlineData(true, true, 0, 1)]     // the source did not start: not asked, a ring
    public void The_engine_gives_its_watches_the_check_of_a_running_source(bool yes, bool sourceFails, int asked, int rings)
    {
        using var dir = new TempDir();
        var check = new Says(yes);
        var source = new FakeSource { PermissionCheck = check, ThrowOnStart = sourceFails };
        string place = dir.Sub("place");
        int rang = 0;
        var options = new EngineOptions(dir.Sub("cfg"), null, null, source,
            new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>()),
            AttributionWait: TimeSpan.FromMilliseconds(100), OnEpisode: _ => Interlocked.Increment(ref rang));
        var engine = new WatchEngine(options);
        engine.Load();
        Assert.Equal(AddPlaceResult.Added, engine.AddPlace(place));
        engine.RunStartupInspection();
        string decoy = Path.Combine(place, LedgerStore.Load(options.LedgerFileFor(place)).Ledger!.Entries.First(e => !e.IsDirectory).Rel);
        var other = Task.Factory.StartNew(() =>
        {
            var info = new FileInfo(decoy);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read, AccessControlType.Allow));
            info.SetAccessControl(acl);
        }, TaskCreationOptions.LongRunning);
        Assert.True(Wait.Until(() => other.IsCompleted, 20000), "the other side is still waiting");
        Thread.Sleep(700);
        Assert.True(Wait.Until(() => engine.QuietForTest(rearm: true), 20000), "the engine did not become quiet");
        Assert.Equal(asked, check.Asked);
        Assert.Equal(rings, rang);
        engine.Dispose();   // (not in a finally: a failed test leaves the engine, see TempDir)
    }
}

/// <summary>Runs only on request on a real machine (administrator, CCC_B95_ADMIN=1): the product's source and watch together. A session of its own name, decoys in a temp folder of its own.</summary>
public sealed class AdminFactAttribute : FactAttribute
{
    public AdminFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("CCC_B95_ADMIN") != "1" || !EtwAttributionSource.IsPrivileged())
            Skip = "real machine only: administrator and CCC_B95_ADMIN=1";
    }
}

public class PermissionRecordRealMachineTests
{
    [AdminFact]
    public void Inherited_permissions_on_all_decoys_ring_nothing_and_real_touches_ring()
    {
        using var dir = new TempDir();
        string place = dir.Sub("place");
        var ledger = DecoyPlacer.Place(place).Ledger;
        var files = ledger.Entries.Where(e => !e.IsDirectory).Select(e => e.Rel).ToList();
        using var source = new EtwAttributionSource { SessionNameInUse = "CcCanaryAttrTestB95" };
        source.Start();
        Thread.Sleep(2000);
        using var w = new DecoyWatch(place, ledger, TimeSpan.FromSeconds(4)) { PermissionCheck = source.PermissionCheck };
        var rings = new List<RingEpisode>();
        w.Rang += r => { lock (rings) rings.Add(r); };
        w.Start();

        var sw = Stopwatch.StartNew();
        var info = new DirectoryInfo(place);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null), FileSystemRights.Read,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
        sw.Stop();
        bool allBack = Wait.Until(() => w.MissingLockCount == 0, 30000);
        Console.WriteLine("files " + files.Count + ", permissions set in " + sw.ElapsedMilliseconds + " ms, let through " + w.PermissionBreakCount + ", rings " + rings.Count + ", all locks back " + allBack);
        Assert.Empty(rings);
        Assert.True(allBack, "missing locks: " + w.MissingLockCount);
        Assert.True(w.PermissionBreakCount > 0);
        RealTouchesRing(place, files, w, rings);
        Assert.True(source.EndedWhy is null, source.EndedWhy);   // the record was being read to the end: the rings above were judged with it
    }

    // The same steps without the record (no administrator): they must work before they are tried on a real machine.
    [Fact]
    public void Real_touches_ring_also_where_nothing_is_recorded()
    {
        using var dir = new TempDir();
        string place = dir.Sub("place");
        var ledger = DecoyPlacer.Place(place).Ledger;
        using var none = new PermissionWrites(() => { });
        none.Open();
        using var w = new DecoyWatch(place, ledger, TimeSpan.FromSeconds(4)) { PermissionCheck = none };
        var rings = new List<RingEpisode>();
        w.Rang += r => { lock (rings) rings.Add(r); };
        w.Start();
        RealTouchesRing(place, ledger.Entries.Where(e => !e.IsDirectory).Select(e => e.Rel).ToList(), w, rings);
    }

    private static void RealTouchesRing(string place, List<string> files, DecoyWatch w, List<RingEpisode> rings)
    {
        foreach (var (what, act) in new (string, Action<string>)[]
        {
            ("delete", p => File.Delete(p)),
            ("rename folder", p => { var f = Path.GetDirectoryName(p)!; Directory.Move(f, f + "_moved"); Directory.Move(f + "_moved", f); }),
            ("replace", p => { string mine = Path.Combine(place, "mine.txt"); File.WriteAllText(mine, "mine"); File.Move(mine, p, true); }),
        })
        {
            lock (rings) rings.Clear();
            w.Acknowledge();
            Assert.True(Wait.Until(() => { w.RetakeMissing(); return w.MissingLockCount == 0; }, 30000), "locks before " + what);
            string target = Path.Combine(place, files.First(f => File.Exists(Path.Combine(place, f)) && f.Contains('\\')));
            var t = Task.Factory.StartNew(() => act(target), TaskCreationOptions.LongRunning);
            Assert.True(Wait.Until(() => { lock (rings) return rings.Count > 0; }, 10000), "no ring for " + what);
            lock (rings) Assert.Equal(RingSource.Lock, rings[0].Source);   // the other side was held when it rang
            // a rename of the folder waits for the locks of all its files one after another: let them go, as the end of an answer does
            Assert.True(Wait.Until(() => { w.ReleaseAll(); return t.IsCompleted; }, 30000), what + " is still waiting");
            Console.WriteLine(what + ": rang");
        }
    }
}
