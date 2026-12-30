using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using CcCanary.Core.Attribution;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;

namespace CcCanary.Service.Tests;

// B62: the table of volumes (pure), the reading again (its own thread; the reader is given), and the source's file events through it. No ETW, no disk is attached.
[Collection("RealFreeze")]   // runs alone: several tests here time the reading against real windows of a few hundred ms
public class VolumeMapTests
{
    private const string V3 = @"\Device\HarddiskVolume3", V5 = @"\Device\HarddiskVolume5", V7 = @"\Device\HarddiskVolume7";
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private const string G3 = @"\\?\Volume{3}\", G5 = @"\\?\Volume{5}\", H = @"\\?\Volume{h}\";

    private static VolumeEntry Vol(string name, string? device, params string[] mounts) => new(name, device, mounts);
    private static VolumeEntry NoMounts(string name, string? device) => new(name, device, null);

    private static VolumeReading Reading((string, string)[]? letters = null, VolumeEntry[]? volumes = null, string[]? failedLetters = null, bool complete = true)
        => new(letters ?? [], failedLetters ?? [], volumes ?? [], complete);

    private static VolumeTable Table(VolumeReading r) => VolumeTable.From(r, VolumeTable.Empty);

    private static string[] Map(VolumeTable t, string nt) => t.Map(nt, out _).ToArray();

    private static bool Unknown(VolumeTable t, string nt) { t.Map(nt, out bool u); return u; }

    /// <summary>"V5 | V7" as the table answers for the file f, the paths of one device joined by ','.</summary>
    private static string Both(VolumeTable t) => string.Join(",", Map(t, V5 + @"\f")) + " | " + string.Join(",", Map(t, V7 + @"\f"));

    [Fact]
    public void A_volume_with_a_letter_only_gives_the_same_string_as_before()
    {
        // the listing of volumes says "C:\" for the letter too: it must not give a second path
        var t = Table(Reading(letters: [(V3, "C:")], volumes: [Vol(G3, V3, @"C:\")]));
        Assert.Equal(new[] { @"C:\Dir\File.TXT" }, Map(t, V3 + @"\Dir\File.TXT"));
        Assert.Equal(new[] { @"C:\" }, Map(t, V3 + @"\"));
        Assert.Equal(new[] { @"C:\x" }, Map(t, @"\DEVICE\harddiskvolume3\x"));
        Assert.Empty(Map(t, V3));
    }

    [Fact]
    public void A_volume_mounted_on_a_folder_only_is_mapped_under_the_folder()
    {
        var t = Table(Reading(volumes: [Vol(G5, V5, @"C:\CanaryTest\mnt\")]));
        Assert.Equal(new[] { @"C:\CanaryTest\mnt\a\b" }, Map(t, V5 + @"\a\b"));
        Assert.Equal(new[] { @"C:\CanaryTest\mnt\" }, Map(t, V5 + @"\"));
    }

    [Fact]
    public void Every_mount_point_gives_a_path_the_letters_first()
    {
        var t = Table(Reading(letters: [(V5, "F:"), (V5, "D:")], volumes: [Vol(G5, V5, @"C:\m1\", @"D:\", @"E:\m2\")]));
        Assert.Equal(new[] { @"D:\f", @"F:\f", @"C:\m1\f", @"E:\m2\f" }, Map(t, V5 + @"\f"));
    }

    [Theory]
    [InlineData(@"\\host\share\f")]
    [InlineData(@"\Device\Mup\host\share\f")]
    [InlineData(@"\Device\LanmanRedirector\;Z:000\host\share\f")]
    [InlineData(@"\Device\HarddiskVolume30\f")]      // not the volume 3 of the table
    [InlineData(@"dir\f")]
    [InlineData("C:")]
    public void A_name_with_no_place_gives_nothing(string nt) => Assert.Empty(Map(Table(Reading(letters: [(V3, "C:")])), nt));

    [Fact]
    public void A_name_that_already_has_a_letter_goes_through_unchanged()
        => Assert.Equal(new[] { @"Z:\a\b" }, Map(VolumeTable.Empty, @"Z:\a\b"));

    [Theory]
    [InlineData(@"\Device\HarddiskVolume5\f", true)]
    [InlineData(@"\Device\HarddiskVolume5", true)]
    [InlineData(@"\device\HARDDISKVOLUME12\f", true)]
    [InlineData(@"\Device\Volume{0f0f}\f", true)]
    [InlineData(@"\device\VOLUME{0f0f}", true)]
    [InlineData(@"\Device\Volume{0f0f\f", false)]
    [InlineData(@"\Device\VolumeMgrControl\f", false)]
    [InlineData(@"\Device\HarddiskVolume3\f", false)]                  // has a place
    [InlineData(@"\Device\HarddiskVolumeShadowCopy12\f", false)]
    [InlineData(@"\Device\HarddiskVolume\f", false)]
    [InlineData(@"\Device\NamedPipe\x", false)]
    [InlineData(@"\Device\Afd\x", false)]
    [InlineData(@"\Device\Mup\host\share\f", false)]
    [InlineData(@"\\host\share\f", false)]
    public void Only_a_disk_volume_with_no_place_is_unknown(string nt, bool unknown)
        => Assert.Equal(unknown, Unknown(Table(Reading(letters: [(V3, "C:")])), nt));

    [Fact]
    public void A_volume_listed_with_no_mount_point_stays_unknown()   // attached, the folder not yet given: it must be asked about again
        => Assert.True(Unknown(Table(Reading(volumes: [Vol(G5, V5)])), V5 + @"\f"));

    // ---- what a new table takes from the one before: every state of this reading x every state of the table before ----

    private static VolumeEntry[] Now(string now) => now switch
    {
        "both same" => [Vol(G5, V5, @"C:\new\")],
        "both other" => [Vol(G5, V7, @"C:\new\")],
        "device only same" => [NoMounts(G5, V5)],
        "device only other" => [NoMounts(G5, V7)],
        "mounts only" => [Vol(G5, null, @"C:\new\")],
        "neither" => [NoMounts(G5, null)],
        _ => [],   // not listed
    };

    private static VolumeTable Before(string before) => before switch
    {
        "none" => VolumeTable.Empty,
        "from a whole walk" => Table(Reading(volumes: [Vol(G5, V5, @"C:\old\")])),
        _ => Table(Reading(volumes: [Vol(G5, V5, @"C:\old\")], complete: false)),
    };

    [Theory]
    // this reading        walked     "V5 | V7" with nothing before    with a table before (whole or half walked: no difference)
    [InlineData("both same", true, @"C:\new\f | ", @"C:\new\f | ")]
    [InlineData("both same", false, @"C:\new\f | ", @"C:\new\f | ")]
    [InlineData("both other", true, @" | C:\new\f", @" | C:\new\f")]
    [InlineData("both other", false, @" | C:\new\f", @" | C:\new\f")]
    [InlineData("device only same", true, " | ", @"C:\old\f | ")]
    [InlineData("device only same", false, " | ", @"C:\old\f | ")]
    [InlineData("device only other", true, " | ", " | ")]
    [InlineData("device only other", false, " | ", " | ")]
    [InlineData("mounts only", true, " | ", @"C:\old\f | ")]
    [InlineData("mounts only", false, " | ", @"C:\old\f | ")]
    [InlineData("neither", true, " | ", @"C:\old\f | ")]
    [InlineData("neither", false, " | ", @"C:\old\f | ")]
    [InlineData("not listed", true, " | ", " | ")]
    [InlineData("not listed", false, " | ", @"C:\old\f | ")]
    public void Each_state_of_a_reading_against_each_state_before(string now, bool walked, string fromNothing, string fromATable)
    {
        foreach (var (before, expected) in new[] { ("none", fromNothing), ("from a whole walk", fromATable), ("from a half walk", fromATable) })
        {
            var first = VolumeTable.From(Reading(volumes: Now(now), complete: walked), Before(before));
            Assert.Equal((before, expected), (before, Both(first)));
            // what was kept is kept again by the same reading (and what was dropped does not come back)
            Assert.Equal((before, expected), (before, Both(VolumeTable.From(Reading(volumes: Now(now), complete: walked), first))));
        }
    }

    [Theory]
    // how the volume of before was read   what another volume (h) says now        "V5 | V7"
    [InlineData("device only same", "nothing", @"C:\old\f | ")]
    [InlineData("device only same", "full on its device", @"C:\h\f | ")]
    [InlineData("device only same", "device only on its device", " | ")]
    [InlineData("device only same", "full on its folder", @" | C:\old\f")]
    [InlineData("device only same", "mounts only on its folder", " | ")]
    [InlineData("mounts only", "nothing", @"C:\old\f | ")]
    [InlineData("mounts only", "full on its device", @"C:\h\f | ")]
    [InlineData("mounts only", "device only on its device", " | ")]
    [InlineData("mounts only", "full on its folder", @" | C:\old\f")]
    [InlineData("mounts only", "mounts only on its folder", " | ")]
    [InlineData("neither", "nothing", @"C:\old\f | ")]
    [InlineData("neither", "full on its device", @"C:\h\f | ")]
    [InlineData("neither", "device only on its device", " | ")]
    [InlineData("neither", "full on its folder", @" | C:\old\f")]
    [InlineData("neither", "mounts only on its folder", " | ")]
    [InlineData("not listed", "nothing", @"C:\old\f | ")]
    [InlineData("not listed", "full on its device", @"C:\h\f | ")]
    [InlineData("not listed", "device only on its device", " | ")]
    [InlineData("not listed", "full on its folder", @" | C:\old\f")]
    [InlineData("not listed", "mounts only on its folder", " | ")]
    public void A_value_from_before_loses_what_another_volume_names_now(string now, string other, string expected)
    {
        VolumeEntry[] h = other switch
        {
            "full on its device" => [Vol(H, V5, @"C:\h\")],
            "device only on its device" => [NoMounts(H, V5)],
            "full on its folder" => [Vol(H, V7, @"C:\OLD\")],
            "mounts only on its folder" => [Vol(H, null, @"C:\old\")],
            _ => [],
        };
        var after = VolumeTable.From(Reading(volumes: [.. Now(now), .. h], complete: false), Before("from a whole walk"));
        Assert.Equal(expected.ToUpperInvariant(), Both(after).ToUpperInvariant());
    }

    [Theory]
    // the letter D: now   mounts of the carried volume (V5: D:\ and C:\old\ before)   "V5 | V7"
    [InlineData("could not be asked", @"D:\f,C:\old\f | ")]
    [InlineData("none", @"C:\old\f | ")]
    [InlineData("the same device", @"D:\f,C:\old\f | ")]
    [InlineData("another device", @"C:\old\f | D:\f")]
    public void A_carried_volume_keeps_a_letter_only_while_the_letter_cannot_be_asked(string letter, string expected)
    {
        var before = Table(Reading(letters: [(V5, "D:")], volumes: [Vol(G5, V5, @"D:\", @"C:\old\")]));
        var now = Reading(
            letters: letter == "the same device" ? [(V5, "D:")] : letter == "another device" ? [(V7, "D:")] : [],
            failedLetters: letter == "could not be asked" ? ["D:"] : [],
            volumes: [NoMounts(G5, V5)]);
        Assert.Equal(expected, Both(VolumeTable.From(now, before)));
    }

    [Theory]
    // D: (not the letter of any listed volume before: a RAM disk, or the volume 5) x what the list says now      "V5 | V7"
    [InlineData("could not be asked", "nothing", @"D:\f | ")]
    [InlineData("could not be asked", "full on its device", @"C:\h\f | ")]
    [InlineData("could not be asked", "a newcomer, device only, on its device", " | ")]
    [InlineData("could not be asked", "full, holding D: on another device", @" | D:\f")]
    [InlineData("could not be asked", "mounts only, holding D:", " | ")]
    [InlineData("could not be asked", "the same volume, device only", @"D:\f | ")]
    [InlineData("could not be asked", "the same volume, read in full without D:", @"C:\h\f | ")]
    [InlineData("could not be asked", "the same volume, mounts only, holding D:", @"D:\f | ")]
    [InlineData("none", "nothing", " | ")]
    [InlineData("none", "full on its device", @"C:\h\f | ")]
    [InlineData("the same device", "nothing", @"D:\f | ")]
    [InlineData("another device", "nothing", @" | D:\f")]
    public void A_letter_from_before_stands_only_while_it_cannot_be_asked_and_nobody_else_has_it(string letter, string list, string expected)
    {
        bool same = list.StartsWith("the same volume");
        var before = Table(Reading(letters: [(V5, "D:")], volumes: same ? [Vol(G5, V5, @"D:\")] : []));
        VolumeEntry[] volumes = list switch
        {
            "full on its device" => [Vol(H, V5, @"C:\h\")],
            "a newcomer, device only, on its device" => [NoMounts(H, V5)],
            "full, holding D: on another device" => [Vol(H, V7, @"D:\")],
            "mounts only, holding D:" => [Vol(H, null, @"D:\")],
            "the same volume, device only" => [NoMounts(G5, V5)],
            "the same volume, read in full without D:" => [Vol(G5, V5, @"C:\h\")],
            "the same volume, mounts only, holding D:" => [Vol(G5, null, @"D:\")],
            _ => [],
        };
        var now = Reading(
            letters: letter == "the same device" ? [(V5, "D:")] : letter == "another device" ? [(V7, "D:")] : [],
            failedLetters: letter == "could not be asked" ? ["D:"] : [],
            volumes: volumes);
        Assert.Equal(expected, Both(VolumeTable.From(now, before)));
        Assert.Equal(" | ", Both(VolumeTable.From(Reading(failedLetters: ["D:"]), VolumeTable.Empty)));   // nothing before: nothing to keep
    }

    [Theory]
    [InlineData(10u, 0, @"\Device\HarddiskVolume3", @"\Device\HarddiskVolume3", false)]
    [InlineData(10u, 0, "\\Device\\HarddiskVolume3\0\\Device\\Other\0", @"\Device\HarddiskVolume3", false)]
    [InlineData(10u, 0, @"\??\C:\dir", null, false)]          // subst: an answer, not a device
    [InlineData(0u, 2, "", null, false)]                     // there is no such letter
    [InlineData(0u, 5, "", null, true)]
    [InlineData(0u, 122, "", null, true)]
    public void An_answer_about_a_name_is_told_from_a_failure_to_ask(uint length, int error, string target, string? device, bool failed)
        => Assert.Equal((device, failed), VolumeReader.Answer(length, error, target));

    [Theory]
    [InlineData(@"\??\C:\a", @"C:\a")]
    [InlineData(@"\??\UNC\host\share\a", @"UNC\host\share\a")]
    [InlineData(@"\SystemRoot\System32\x.dll", @"{win}\System32\x.dll")]
    [InlineData(@"\systemroot\a", @"{win}\a")]
    [InlineData(@"\Windows\a", @"{win}\a")]
    [InlineData(@"\Device\HarddiskVolume3\a", @"\Device\HarddiskVolume3\a")]
    [InlineData(@"\Device\Mup\host\share\a", @"\Device\Mup\host\share\a")]
    [InlineData(@"\Device\LanmanRedirector\host\share\a", @"\Device\LanmanRedirector\host\share\a")]
    [InlineData(@"\Device\HarddiskVolume7\backup\Files\Windows\a", @"\Device\HarddiskVolume7\backup\Files\Windows\a")]   // TraceEvent made this C:\Windows\a
    [InlineData(@"\Device\HarddiskVolume7\OS\Windows\a", @"\Device\HarddiskVolume7\OS\Windows\a")]
    [InlineData("cmd.exe", "cmd.exe")]
    [InlineData("", "")]
    public void A_kernel_name_is_left_as_it_is_but_for_the_forms_that_name_no_device(string name, string expected)
        => Assert.Equal(expected.Replace("{win}", Environment.GetEnvironmentVariable("SystemRoot")), KernelNames.Plain(name), ignoreCase: true);

    // The real setter of the referenced library on a real parser, over a source that was never opened (no session, no file): the library's own conversion is the one replaced.
    [Fact]
    public void The_library_converts_names_through_ours()
    {
        var source = (ETWTraceEventSource)RuntimeHelpers.GetUninitializedObject(typeof(ETWTraceEventSource));
        GC.SuppressFinalize(source);
        // the one thing the parser's constructor needs of its source: the place it keeps its state in (no constructor of the source has run)
        foreach (var f in typeof(TraceEventSource).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
            if (f.FieldType.IsAssignableFrom(typeof(Dictionary<string, object>)) && f.FieldType.IsInterface && f.FieldType.IsGenericType) f.SetValue(source, new Dictionary<string, object>());
        var parser = new KernelTraceEventParser(source, KernelTraceEventParser.ParserTrackingOptions.None);
        EtwAttributionSource.UseKernelNames(parser);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        object state = typeof(KernelTraceEventParser).GetProperty("State", any | BindingFlags.DeclaredOnly)!.GetValue(parser)!;
        var convert = state.GetType().GetMethod("KernelToUser", any)!;
        Assert.Equal(@"\Device\HarddiskVolume3\a", convert.Invoke(state, [@"\Device\HarddiskVolume3\a"]));
        Assert.Equal(@"C:\a", convert.Invoke(state, [@"\??\C:\a"]));
        Assert.Equal(@"\Device\Mup\host\a", convert.Invoke(state, [@"\Device\Mup\host\a"]));   // the library's own: \\host\a, whatever disks the machine has
    }

    // ---- reading again ----

    private sealed class Reader(VolumeReading first)
    {
        public volatile VolumeReading? Next = first;   // null = the read throws
        public int Calls;
        public ManualResetEventSlim Open = new(true);
        public VolumeReading Read()
        {
            Interlocked.Increment(ref Calls);
            var r = Next;                 // taken before the gate: a held read gives what was there when it began
            Open.Wait(TimeSpan.FromSeconds(30));
            return r ?? throw new InvalidOperationException("boom");
        }
    }

    private static bool Until(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done()) { if (sw.Elapsed > TimeSpan.FromSeconds(10)) return false; Thread.Sleep(10); }
        return true;
    }

    private static VolumeReading OnlyC => Reading(letters: [(V3, "C:")]);
    private static VolumeReading CAndFolder => Reading(letters: [(V3, "C:")], volumes: [Vol(G5, V5, @"C:\m\")]);

    [Fact]
    public void An_unknown_volume_is_read_on_another_thread_and_does_not_hold_the_caller()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, TimeSpan.Zero, Never, _ => { });
        map.Start();
        try
        {
            reader.Open.Reset(); reader.Next = CAndFolder;
            var sw = Stopwatch.StartNew();
            Assert.Empty(map.Map(V5 + @"\f"));
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 2));
            Assert.Equal(new[] { @"C:\f" }, map.Map(V3 + @"\f"));   // the old table answers while the read is held
            Assert.Empty(map.Map(V5 + @"\f"));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
            reader.Open.Set();
            Assert.True(Until(() => map.Map(V5 + @"\f").Count == 1));
            Assert.Equal(@"C:\m\f", map.Map(V5 + @"\f")[0]);
        }
        finally { reader.Open.Set(); map.Stop(); }
    }

    [Fact]
    public void An_ask_during_a_read_brings_one_more_read()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, TimeSpan.Zero, Never, _ => { });
        map.Start();
        try
        {
            reader.Open.Reset();
            map.Map(V5 + @"\f");
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 2));   // held; it began before the folder was there
            reader.Next = CAndFolder;
            map.Map(V5 + @"\f");
            reader.Open.Set();
            Assert.True(Until(() => map.Map(V5 + @"\f").Count == 1));
        }
        finally { reader.Open.Set(); map.Stop(); }
    }

    [Fact]
    public void Asks_are_served_at_most_once_per_cooldown_and_none_is_lost()
    {
        var cooldown = TimeSpan.FromMilliseconds(700);
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, cooldown, Never, _ => { });
        map.Start();
        try
        {
            var sw = Stopwatch.StartNew();
            map.Map(V5 + @"\f");                                             // the first ask: at once
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 2));
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(600));
            reader.Next = CAndFolder;
            for (int i = 0; i < 100; i++) map.Map(V5 + @"\f");               // inside the cooldown
            Thread.Sleep(200);
            Assert.Equal(2, Volatile.Read(ref reader.Calls));
            // Waited for by the count only: a Map while the read is under way would be one more ask.
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 3));   // served when the cooldown ends, with no further event needed
            Assert.True(sw.Elapsed >= cooldown - TimeSpan.FromMilliseconds(50));
            Thread.Sleep(900);
            Assert.Equal(3, Volatile.Read(ref reader.Calls));                // the hundred asks made one read
            Assert.Single(map.Map(V5 + @"\f"));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void The_table_is_read_again_every_period_with_no_ask()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, Never, TimeSpan.FromMilliseconds(50), _ => { });
        map.Start();
        try
        {
            reader.Next = Reading(letters: [(V3, "C:")], volumes: [Vol(G3, V3, @"C:\more\")]);   // a known volume gets a folder: no ask comes for it
            Assert.True(Until(() => map.Map(V3 + @"\f").Count == 2));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void A_read_that_fails_or_stops_half_way_keeps_the_table_and_says_so_once()
    {
        var reader = new Reader(CAndFolder);
        var said = new ConcurrentQueue<string>();
        var map = new VolumeMap(reader.Read, Never, TimeSpan.FromMilliseconds(20), said.Enqueue);
        map.Start();
        try
        {
            foreach (var bad in new VolumeReading?[] { null, Reading(complete: false) })
            {
                reader.Next = bad;
                int at = Volatile.Read(ref reader.Calls);
                Assert.True(Until(() => Volatile.Read(ref reader.Calls) >= at + 4));
                Assert.Equal(new[] { @"C:\m\f" }, map.Map(V5 + @"\f"));
            }
            Assert.Single(said);
            reader.Next = CAndFolder;
            int now = Volatile.Read(ref reader.Calls);
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) >= now + 2));
            reader.Next = null;
            Assert.True(Until(() => said.Count == 2));   // a new failure after a good read is said again
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void A_first_reading_that_is_half_way_is_still_used()   // the letters work as they did before
    {
        var map = new VolumeMap(new Reader(Reading(letters: [(V3, "C:")], complete: false)).Read, Never, Never, _ => { });
        map.Start();
        try { Assert.Equal(new[] { @"C:\f" }, map.Map(V3 + @"\f")); }
        finally { map.Stop(); }
    }

    [Fact]
    public void Stop_ends_the_thread_also_in_the_cooldown()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, Never, Never, _ => { });
        map.Start();
        map.Map(V5 + @"\f");
        Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 2));
        map.Map(V5 + @"\f");                     // waits out an hour's cooldown
        Thread.Sleep(100);
        var sw = Stopwatch.StartNew();
        map.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void A_second_start_and_a_start_after_stop_read_nothing()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, Never, Never, _ => { });
        map.Start();
        reader.Next = CAndFolder;
        map.Start();
        Assert.Equal(1, reader.Calls);
        map.Stop();
        map.Start();
        Assert.Equal(1, reader.Calls);
        var stopped = new Reader(OnlyC);
        var never = new VolumeMap(stopped.Read, Never, Never, _ => { });
        never.Stop();
        never.Start();
        Assert.Equal(0, stopped.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reading_that_ends_after_stop_gives_no_table_and_no_note(bool fails)
    {
        var reader = new Reader(fails ? Reading(complete: false) : CAndFolder);
        var said = new ConcurrentQueue<string>();
        var map = new VolumeMap(reader.Read, Never, Never, said.Enqueue);
        reader.Open.Reset();
        var start = new Thread(map.Start) { IsBackground = true };
        start.Start();
        Assert.True(Until(() => Volatile.Read(ref reader.Calls) == 1));
        var sw = Stopwatch.StartNew();
        map.Stop();                                  // does not wait for the reading of the caller of Start
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        reader.Open.Set();
        Assert.True(start.Join(TimeSpan.FromSeconds(10)));
        Assert.Empty(map.Map(V3 + @"\f"));
        Assert.Empty(said);
        map.Map(V7 + @"\f");
        Thread.Sleep(100);
        Assert.Equal(1, Volatile.Read(ref reader.Calls));   // no thread was started
    }

    [Fact]
    public void Asks_in_the_cooldown_do_not_put_off_the_periodic_reading()
    {
        var reader = new Reader(OnlyC);
        var map = new VolumeMap(reader.Read, Never, TimeSpan.FromMilliseconds(200), _ => { });
        map.Start();
        try
        {
            map.Map(V5 + @"\f");                         // served at once
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) >= 2));
            map.Map(V5 + @"\f");                         // waits for an hour's cooldown, which the period must cut short
            int at = Volatile.Read(ref reader.Calls);
            Assert.True(Until(() => Volatile.Read(ref reader.Calls) >= at + 3));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void The_period_counts_from_the_start_of_the_last_reading()
    {
        var began = new ConcurrentQueue<long>();
        var map = new VolumeMap(() => { began.Enqueue(Environment.TickCount64); Thread.Sleep(400); return OnlyC; }, Never, TimeSpan.FromMilliseconds(600), _ => { });
        map.Start();
        try { Assert.True(Until(() => began.Count >= 5)); }
        finally { map.Stop(); }
        var at = began.Take(5).ToArray();
        Assert.InRange((at[4] - at[0]) / 4.0, 560, 850);   // counted from the end of the reading it would be 1000
    }

    // ---- through the source ----

    [Fact]
    public void The_source_gives_one_event_per_mount_point_drops_share_names_and_reads_again()
    {
        var reader = new Reader(Reading(letters: [(V3, "C:")]));
        using var source = new EtwAttributionSource(null, reader.Read, TimeSpan.Zero, Never);
        var got = new ConcurrentQueue<FileOpen>();
        source.Opened += got.Enqueue;
        source.LoadVolumes();
        void Send(string nt) => source.OnFile(1234, nt, DateTime.UtcNow, 0, FileOpKind.Delete);

        Send(V3 + @"\a");
        Send(@"\\localhost\share\a");
        Assert.Equal(new[] { @"C:\a" }, got.Select(e => e.Path));

        got.Clear();
        reader.Next = Reading(letters: [(V3, "C:"), (V5, "D:")], volumes: [Vol(G5, V5, @"C:\m\")]);
        Send(V5 + @"\b");                                      // the event that shows the volume is not used
        Assert.Empty(got);
        Assert.True(Until(() => { got.Clear(); Send(V5 + @"\b"); return got.Count == 2; }));
        var two = got.ToArray();
        Assert.Equal(new[] { @"D:\b", @"C:\m\b" }, two.Select(e => e.Path));
        Assert.All(two, e => { Assert.Equal(1234, e.Pid); Assert.Equal(FileOpKind.Delete, e.Kind); });
    }

    /// <summary>Start is once only (without the rights the first call ends at the check for them; a second one never gets that far, nor to a session).</summary>
    [Fact]
    public void Start_is_once_only_and_never_after_stop()
    {
        if (EtwAttributionSource.IsPrivileged()) return;   // the first Start would make the real session
        var reader = new Reader(OnlyC);
        var source = new EtwAttributionSource(null, reader.Read, TimeSpan.Zero, Never);
        Assert.Contains("administrator", Assert.Throws<InvalidOperationException>(source.Start).Message);
        Assert.Contains("started already", Assert.Throws<InvalidOperationException>(source.Start).Message);
        var stopped = new EtwAttributionSource(null, reader.Read, TimeSpan.Zero, Never);
        stopped.Stop();
        Assert.Contains("stopped", Assert.Throws<InvalidOperationException>(stopped.Start).Message);
        Assert.Equal(0, reader.Calls);
    }

    /// <summary>the thread woke for an ask, and the stop came before the reading was begun: nothing is read.</summary>
    [Fact]
    public void A_stop_between_the_wait_and_the_reading_reads_nothing()
    {
        var reader = new Reader(OnlyC);
        VolumeMap? map = null;
        map = new VolumeMap(reader.Read, Never, Never, _ => { });
        map.Start();
        int before = reader.Calls;
        map.Stop();
        var inner = typeof(VolumeMap).GetField("_volumeReader", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(map)!;
        typeof(Rereader).GetMethod("Reload", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(inner, null);
        Assert.Equal(before, reader.Calls);
    }

    /// <summary>a letter that leads to the redirector itself does not let the names of shares through.</summary>
    [Theory]
    [InlineData(@"\Device\Mup")]
    [InlineData(@"\Device\LanmanRedirector")]
    public void A_share_is_dropped_also_when_a_letter_leads_to_the_redirector(string device)
    {
        var t = VolumeTable.From(new VolumeReading(new[] { (device, "Z:") }, Array.Empty<string>(), Array.Empty<VolumeEntry>(), true), VolumeTable.Empty);
        Assert.Empty(t.Map(device + @"\host\share\f", out bool again));
        Assert.False(again);
    }

    /// <summary>the image name the person sees stays a DOS path.</summary>
    [Fact]
    public void The_shown_image_name_is_a_dos_path()
    {
        var source = new EtwAttributionSource(null, new Reader(OnlyC).Read, TimeSpan.Zero, Never);
        source.LoadVolumes();
        Assert.Equal(@"C:\bin\w.exe", source.Shown(V3 + @"\bin\w.exe"));
        Assert.Equal("cmd.exe", source.Shown("cmd.exe"));
        Assert.Equal(@"\Device\Nobody\w.exe", source.Shown(@"\Device\Nobody\w.exe"));
        Assert.Null(source.Shown(null));
        source.Stop();
    }

    /// <summary>a name that comes as a drive path reaches the other places of the volume too.</summary>
    [Fact]
    public void A_drive_path_goes_to_every_place_of_its_volume()
    {
        const string D7 = @"\Device\HarddiskVolume7";
        var both = VolumeTable.From(new VolumeReading(new[] { (D7, "D:"), (@"\Device\HarddiskVolume3", "C:") }, Array.Empty<string>(),
            new[] { new VolumeEntry("v7", D7, new[] { @"D:\", @"C:\mnt\" }) }, true), VolumeTable.Empty);
        Assert.Equal(new[] { @"D:\a\b", @"C:\mnt\a\b" }, both.Map(@"D:\a\b", out _));
        Assert.Equal(new[] { @"d:\a", @"C:\mnt\a" }, both.Map(@"d:\a", out _));
        Assert.Equal(new[] { @"C:\a" }, both.Map(@"C:\a", out _));           // one place only: as it is
        Assert.Equal(new[] { @"D:relative" }, both.Map(@"D:relative", out _));
        Assert.Equal(new[] { @"Q:\a" }, both.Map(@"Q:\a", out bool again)); // a letter the table does not know: as it is
        Assert.False(again);
        Assert.Empty(both.Map("D:", out _));
    }

    [Fact]
    public void The_source_reads_once_and_not_after_stop()
    {
        var reader = new Reader(OnlyC);
        var source = new EtwAttributionSource(null, reader.Read, TimeSpan.Zero, Never);
        source.LoadVolumes();
        source.LoadVolumes();
        Assert.Equal(1, reader.Calls);
        source.Stop();
        source.LoadVolumes();
        Assert.Equal(1, reader.Calls);
        var other = new Reader(OnlyC);
        var stopped = new EtwAttributionSource(null, other.Read, TimeSpan.Zero, Never);
        stopped.Stop();
        stopped.LoadVolumes();
        Assert.Equal(0, other.Calls);
    }

    // Reads this machine's volumes (read-only calls). It only looks that nothing throws, and that every letter the old reading mapped is still mapped to the same string.
    [Fact]
    public void Reading_this_machine_does_not_throw_and_keeps_every_letter()
    {
        var r = VolumeReader.Read();
        var t = Table(r);
        // The old reading looked a name up by "\Device\<one part>": a letter whose target is longer (a mapped or redirected drive) was never found by a kernel name, and still is not.
        foreach (var (device, letter) in r.Letters)
            if (device.IndexOf('\\', @"\Device\".Length) < 0)
                Assert.Contains(letter + @"\x", t.Map(device + @"\x", out _));
    }
}
