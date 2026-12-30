using System.Collections.Concurrent;
using System.Diagnostics;
using CcCanary.Core.Attribution;

namespace CcCanary.Service.Tests;

// B60: share names through the line that reads the tables again, and through the source. The readers are given; no share is made, joined or removed.
[Collection("RealFreeze")]   // runs alone: several tests here time the reading
public class ShareRouteTests
{
    private const string V3 = @"\Device\HarddiskVolume3", V5 = @"\Device\HarddiskVolume5";
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private sealed class Reader<T>(T first) where T : class
    {
        public volatile T? Next = first;   // null = the read throws
        public int Calls;
        public T Read()
        {
            Interlocked.Increment(ref Calls);
            return Next ?? throw new InvalidOperationException("boom");
        }
    }

    private static VolumeReading OnlyC => new(new[] { (V3, "C:") }, Array.Empty<string>(), Array.Empty<VolumeEntry>(), true);
    private static VolumeReading CAndD => new(new[] { (V3, "C:"), (V5, "D:") }, Array.Empty<string>(), Array.Empty<VolumeEntry>(), true);
    private static ShareReading Data => new(new[] { ("Data", @"C:\data") }, new[] { "MYPC" });
    private static ShareReading DataAndNew => new(new[] { ("Data", @"C:\data"), ("New", @"C:\new") }, new[] { "MYPC" });

    private static bool Until(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done()) { if (sw.Elapsed > TimeSpan.FromSeconds(10)) return false; Thread.Sleep(10); }
        return true;
    }

    [Fact]
    public void A_share_of_this_pc_that_is_not_listed_asks_for_a_reading_and_the_name_is_converted_after_it()
    {
        var volumes = new Reader<VolumeReading>(OnlyC);
        var shares = new Reader<ShareReading>(Data);
        var map = new VolumeMap(volumes.Read, TimeSpan.Zero, Never, _ => { }, shares.Read);
        map.Start();
        try
        {
            Assert.Equal(new[] { @"C:\data\f" }, map.Map(@"\Device\Mup\MYPC\Data\f"));
            shares.Next = DataAndNew;
            Assert.Empty(map.Map(@"\Device\Mup\MYPC\New\f"));   // the event that shows the share is not used
            Assert.True(Until(() => map.Map(@"\Device\Mup\MYPC\New\f").Count == 1));
            Assert.Equal(new[] { @"C:\new\f" }, map.Map(@"\\localhost\New\f"));
        }
        finally { map.Stop(); }
    }

    [Theory]
    [InlineData(@"\Device\Mup\MYPC\Data\f")]                              // listed
    [InlineData(@"\Device\Mup\otherpc\Nope\f")]                           // another PC
    [InlineData(@"\Device\Mup\;WebDavRedirector\MYPC\Nope\f")]            // not converted
    [InlineData(@"\\MYPC\Nope\..\f")]
    [InlineData(V3 + @"\f")]
    public void Nothing_else_asks(string nt)
    {
        var shares = new Reader<ShareReading>(Data);
        var map = new VolumeMap(new Reader<VolumeReading>(OnlyC).Read, TimeSpan.Zero, Never, _ => { }, shares.Read);
        map.Start();
        try
        {
            map.Map(nt);
            Thread.Sleep(150);
            Assert.Equal(1, Volatile.Read(ref shares.Calls));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void Asks_inside_the_cooldown_are_read_once_at_its_end()
    {
        var shares = new Reader<ShareReading>(Data);
        var map = new VolumeMap(new Reader<VolumeReading>(OnlyC).Read, TimeSpan.FromMilliseconds(400), Never, _ => { }, shares.Read);
        map.Start();
        try
        {
            map.Map(@"\\localhost\Nope\f");
            Assert.True(Until(() => Volatile.Read(ref shares.Calls) == 2));   // served at once
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 5; i++) map.Map(@"\\localhost\Nope\f");
            Assert.True(Until(() => Volatile.Read(ref shares.Calls) == 3));
            Assert.True(sw.ElapsedMilliseconds >= 250, sw.ElapsedMilliseconds + " ms");
            Thread.Sleep(500);
            Assert.Equal(3, Volatile.Read(ref shares.Calls));
        }
        finally { map.Stop(); }
    }

    [Theory]
    [InlineData(true)]    // the shares fail by a throw
    [InlineData(false)]   // the shares answer "could not be read"
    public void A_failed_reading_of_shares_keeps_them_says_so_once_and_the_volumes_are_still_read(bool throws)
    {
        var volumes = new Reader<VolumeReading>(OnlyC);
        var shares = new Reader<ShareReading>(Data);
        var said = new ConcurrentQueue<string>();
        var map = new VolumeMap(volumes.Read, Never, TimeSpan.FromMilliseconds(20), said.Enqueue, shares.Read);
        map.Start();
        try
        {
            shares.Next = throws ? null : new ShareReading(null, null, "denied");
            volumes.Next = CAndD;
            int at = Volatile.Read(ref shares.Calls);
            Assert.True(Until(() => Volatile.Read(ref shares.Calls) >= at + 4));
            Assert.Equal(new[] { @"D:\f" }, map.Map(V5 + @"\f"));
            Assert.Equal(new[] { @"C:\data\f" }, map.Map(@"\\MYPC\Data\f"));
            Assert.StartsWith("reading the shares failed: ", Assert.Single(said));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void A_failed_reading_of_volumes_loses_neither_table()
    {
        var volumes = new Reader<VolumeReading>(OnlyC);
        var shares = new Reader<ShareReading>(Data);
        var said = new ConcurrentQueue<string>();
        var map = new VolumeMap(volumes.Read, Never, TimeSpan.FromMilliseconds(20), said.Enqueue, shares.Read);
        map.Start();
        try
        {
            volumes.Next = null;
            shares.Next = DataAndNew;
            Assert.True(Until(() => map.Map(@"\\MYPC\New\f").Count == 1 && !said.IsEmpty));   // two threads: either may come first
            Assert.Equal(new[] { @"C:\f" }, map.Map(V3 + @"\f"));
            Assert.StartsWith("reading the volumes failed: ", Assert.Single(said));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void A_first_reading_of_shares_that_fails_drops_every_share_name()
    {
        var map = new VolumeMap(new Reader<VolumeReading>(OnlyC).Read, Never, Never, _ => { }, () => throw new InvalidOperationException("boom"));
        map.Start();
        try
        {
            Assert.Empty(map.Map(@"\\localhost\Data\f"));
            Assert.Equal(new[] { @"C:\f" }, map.Map(V3 + @"\f"));
        }
        finally { map.Stop(); }
    }

    /// <summary>a list of shares that hangs inside the OS holds back neither the start (for long) nor a later reading of the volumes; what it gives after the stop is not heard.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reading_of_shares_that_hangs_leaves_the_volumes_alone_and_is_not_heard_after_stop(bool fails)
    {
        using var go = new ManualResetEventSlim(false);
        using var done = new ManualResetEventSlim(false);
        var volumes = new Reader<VolumeReading>(OnlyC);
        var said = new ConcurrentQueue<string>();
        var map = new VolumeMap(volumes.Read, TimeSpan.Zero, Never, said.Enqueue, () =>
        {
            go.Wait();
            try { return fails ? throw new InvalidOperationException("late") : Data; }
            finally { done.Set(); }
        });
        var sw = Stopwatch.StartNew();
        map.Start();
        try
        {
            Assert.InRange(sw.ElapsedMilliseconds, 1000, 8000);
            volumes.Next = CAndD;
            Assert.True(Until(() => map.Map(V5 + @"\f").Count == 1));   // asks, and is served
            Assert.Empty(map.Map(@"\\localhost\Data\f"));
        }
        finally
        {
            var stop = new Thread(map.Stop);
            stop.Start();
            Thread.Sleep(200);   // the stop is given; the reading ends after it
            go.Set();
            stop.Join();
        }
        Assert.True(done.Wait(5000));
        Thread.Sleep(100);
        Assert.Empty(map.Map(@"\\localhost\Data\f"));
        Assert.Empty(said);
    }

    [Fact]
    public void Shares_are_not_read_after_stop()
    {
        var shares = new Reader<ShareReading>(Data);
        VolumeMap? map = null;
        // the stop comes while the volumes are being read
        map = new VolumeMap(() => { map!.Stop(); return OnlyC; }, Never, Never, _ => { }, shares.Read);
        map.Start();
        Assert.Equal(0, shares.Calls);
    }

    // The share way is taken only for share names: every other name answers as the table of volumes does.
    [Theory]
    [InlineData(V3 + @"\Dir\File.TXT")]
    [InlineData(V3 + @"\")]
    [InlineData(V3)]
    [InlineData(V5 + @"\f")]
    [InlineData(@"C:\a\b")]
    [InlineData(@"c:\")]
    [InlineData("C:")]
    [InlineData(@"dir\f")]
    [InlineData(@"\??\C:\a")]
    [InlineData(@"\Device\NamedPipe\x")]
    [InlineData(@"\Device\MupX\localhost\Data\f")]
    public void A_name_that_is_not_of_a_share_answers_as_before(string nt)
    {
        var map = new VolumeMap(() => OnlyC, Never, Never, _ => { }, () => Data);
        map.Start();
        try { Assert.Equal(VolumeTable.From(OnlyC, VolumeTable.Empty).Map(nt, out _), map.Map(nt)); }
        finally { map.Stop(); }
    }

    [Theory]
    [InlineData(@"\Device\Mup")]
    [InlineData(@"\Device\LanmanRedirector")]
    public void The_share_way_comes_first_also_when_a_letter_leads_to_the_redirector(string device)
    {
        var volumes = new VolumeReading(new[] { (device, "Z:") }, Array.Empty<string>(), Array.Empty<VolumeEntry>(), true);
        var map = new VolumeMap(() => volumes, Never, Never, _ => { }, () => Data);
        map.Start();
        try
        {
            Assert.Equal(new[] { @"C:\data\f" }, map.Map(device + @"\localhost\Data\f"));
            Assert.Empty(map.Map(device + @"\otherpc\Data\f"));
        }
        finally { map.Stop(); }
    }

    [Fact]
    public void A_converted_path_is_not_spread_over_the_other_places_of_its_volume()
    {
        var volumes = new VolumeReading(new[] { (V3, "C:") }, Array.Empty<string>(), new[] { new VolumeEntry("v3", V3, new[] { @"C:\", @"E:\mnt\" }) }, true);
        var map = new VolumeMap(() => volumes, Never, Never, _ => { }, () => Data);
        map.Start();
        try { Assert.Equal(new[] { @"C:\data\f" }, map.Map(@"\\localhost\Data\f")); }
        finally { map.Stop(); }
    }

    // The way a name takes from the library to the book: KernelNames (the library's converter) -> the source -> the book.
    [Theory]
    [InlineData(@"\Device\Mup\localhost\Data\a")]
    [InlineData(@"\Device\LanmanRedirector\;Z:000000000001a2b3\mypc\Data\a")]
    [InlineData(@"\??\UNC\localhost\Data\a")]
    [InlineData(@"\\?\UNC\localhost\Data\a")]
    [InlineData(@"\\127.0.0.1\Data\a")]
    public void The_source_gives_a_name_through_a_share_as_the_local_path(string name)
    {
        using var source = new EtwAttributionSource(null, () => OnlyC, TimeSpan.Zero, Never, () => Data);
        var book = new AttributionBook();
        var got = new ConcurrentQueue<FileOpen>();
        source.Opened += got.Enqueue;
        source.Opened += book.Add;
        source.LoadVolumes();

        source.OnFile(4, KernelNames.Plain(name), DateTime.UtcNow, 0, FileOpKind.Delete);
        source.OnFile(1234, KernelNames.Plain(name), DateTime.UtcNow, 0, FileOpKind.Delete);

        Assert.All(got, e => Assert.Equal(@"C:\data\a", e.Path));
        Assert.Equal(2, got.Count);
        var at = got.Last().Time;
        // only the request of 1234 is in the book: there is no record of it, so it says so (with System counted it would be two)
        var r = book.Attribute(@"C:\data\a", at);
        Assert.Equal((UnknownWhy.UnresolvedProcess, true), (r.Why, r.Reason.Contains("1234")));
        Assert.Empty(r.Candidates);
    }

    [Fact]
    public void The_shown_image_on_a_share_is_written_with_two_separators_and_asks_for_nothing()
    {
        var shares = new Reader<ShareReading>(Data);
        using var source = new EtwAttributionSource(null, () => OnlyC, TimeSpan.Zero, Never, shares.Read);
        source.LoadVolumes();
        Assert.Equal(@"\\otherpc\Tools\w.exe", source.Shown(@"\Device\Mup\;Z:0\otherpc\Tools\w.exe"));
        Assert.Equal(@"\\localhost\Nope\w.exe", source.Shown(@"\Device\LanmanRedirector\localhost\Nope\w.exe"));
        Assert.Equal(@"\Device\Mup\;WebDavRedirector\h\s\w.exe", source.Shown(@"\Device\Mup\;WebDavRedirector\h\s\w.exe"));
        Thread.Sleep(150);
        Assert.Equal(1, Volatile.Read(ref shares.Calls));
    }

    [Theory]
    [InlineData(0u, @"C:\x", true)]
    [InlineData(0x80000000u, @"C:\", true)]       // C$
    [InlineData(0x40000000u, @"C:\x", true)]
    [InlineData(1u, "printer", false)]
    [InlineData(3u, "", false)]
    [InlineData(0x80000003u, "", false)]          // IPC$
    [InlineData(2u, "COM1", false)]
    [InlineData(0u, "", false)]
    [InlineData(0u, null, false)]
    public void Only_a_share_of_a_folder_is_listed(uint type, string? path, bool listed) => Assert.Equal(listed, ShareReader.IsFolderShare(type, path));

    // Reads this machine's shares (read-only). It only looks that nothing throws; without rights the list of shares is "not read".
    [Fact]
    public void Reading_this_machine_does_not_throw()
    {
        var r = ShareReader.Read();
        ShareTable.From(r, ShareTable.Empty);
    }
}
