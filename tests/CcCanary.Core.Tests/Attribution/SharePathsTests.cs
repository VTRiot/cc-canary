using System.Net;
using CcCanary.Core.Attribution;

namespace CcCanary.Core.Tests.Attribution;

// B60 R1: taking a share name apart, telling this PC, and the share -> folder table. Pure: nothing of the machine is read.
public class SharePathsTests
{
    // every way a share name is headed (the "{0}" is the host, then the share and the rest)
    private static readonly string[] Forms =
    {
        @"\Device\Mup\", @"\Device\Mup\;LanmanRedirector\", @"\Device\Mup\;Z:000000000001a2b3\", @"\Device\Mup\;LanmanRedirector\;Z:000000000001a2b3\",
        @"\device\MUP\;lanmanredirector\;z:0\", @"\Device\LanmanRedirector\", @"\Device\LanmanRedirector\;Z:000000000001a2b3\", @"\Device\LanmanRedirector\;LanmanRedirector\;Y:1\",
        @"\\?\UNC\", @"\??\UNC\", @"UNC\", @"\\?\unc\", @"\\", @"\\;LanmanRedirector\;Z:0\",
    };

    private static readonly string[] ThisPc =
    {
        "localhost", "LocalHost", "127.0.0.1", "127.1.2.3", "127.255.255.255", "::1", "[::1]", "0--1.ipv6-literal.net", "--1.IPV6-LITERAL.NET",
        "MYPC", "mypc", "mypc.example.local", "192.168.1.10", "fe80::1%12", "fe80--1s12.ipv6-literal.net",
    };

    private static readonly string[] OtherPc =
    {
        "otherpc", "MYPC2", "MYP", "localhost.", "localhost.example.com", "127.evil.example.com", "127.0.0", "127.0.0.1.5", "127.0.0.256", "127.0.0.x", "127..0.1", "128.0.0.1", "1127.0.0.1",
        "::2", "192.168.1.11", "mypc.example.com", "[fe80::1]", "fe80::1", "fe80--1.ipv6-literal.net",
    };

    private static ShareReading Reading(params (string, string)[] shares) =>
        new(shares, new[] { "MYPC", "mypc.example.local", "192.168.1.10" }.Concat(SharePaths.AddressForms(IPAddress.Parse("fe80::1%12"))).ToArray());

    private static readonly ShareTable Listed = ShareTable.From(Reading(("Data", @"D:\data"), ("C$", @"C:\"), ("Deep", @"C:\a\b\")), ShareTable.Empty);
    private static readonly ShareTable NotListed = ShareTable.From(Reading(("Else", @"D:\else")), ShareTable.Empty);

    private static (string? Path, bool Unknown)? Convert(ShareTable t, string nt)
    {
        if (!SharePaths.TryParse(nt, out var name)) return null;
        if (name is null) return (null, false);
        var path = t.Map(name, out bool unknown);
        return (path, unknown);
    }

    [Fact]
    public void Every_form_times_every_host_times_every_state_of_the_list()
    {
        // the states of the list: listed; not listed; listed before and the shares not read now (kept); listed before and gone now; nothing ever read
        var kept = ShareTable.From(new ShareReading(null, null, "failed"), Listed);
        var gone = ShareTable.From(Reading(("Else", @"D:\else")), Listed);
        foreach (var form in Forms)
            foreach (var (host, here) in ThisPc.Select(h => (h, true)).Concat(OtherPc.Select(h => (h, false))))
            {
                string nt = form + host + @"\data\x\y.txt";
                string at = nt + " ";
                var found = here ? (@"D:\data\x\y.txt", false) : ((string?)null, false);
                var missing = here ? ((string?)null, true) : (null, false);
                Assert.Equal((at, found), (at, Convert(Listed, nt)!.Value));
                Assert.Equal((at, found), (at, Convert(kept, nt)!.Value));
                Assert.Equal((at, missing), (at, Convert(NotListed, nt)!.Value));
                Assert.Equal((at, missing), (at, Convert(gone, nt)!.Value));
                // nothing read: only the names every PC has (the first 9 of ThisPc) are this PC, and no share is there
                Assert.Equal((at, ((string?)null, Array.IndexOf(ThisPc, host) is >= 0 and < 9)), (at, Convert(ShareTable.Empty, nt)!.Value));
            }
    }

    [Theory]
    [InlineData(@"\\localhost\Data", @"D:\data\")]                  // the root of the share
    [InlineData(@"\\localhost\Data\", @"D:\data\")]
    [InlineData(@"\\localhost\C$", @"C:\")]
    [InlineData(@"\\localhost\c$\Users\x", @"C:\Users\x")]
    [InlineData(@"\\localhost\Deep\f", @"C:\a\b\f")]                // the folder of the list ends in a separator already: one, not two
    [InlineData(@"\\localhost\Data\dir\", @"D:\data\dir\")]
    [InlineData(@"\\localhost\Data\;x\f", @"D:\data\;x\f")]         // ";" after the share is a name of a file
    [InlineData(@"\\localhost\Data\...\f", @"D:\data\...\f")]
    [InlineData(@"\\localhost\Data\File.TXT:stream", @"D:\data\File.TXT:stream")]
    public void The_folder_of_the_share_and_the_rest(string nt, string path) => Assert.Equal((path, false), Convert(Listed, nt)!.Value);

    [Theory]
    [InlineData(@"\Device\Mup")]
    [InlineData(@"\Device\Mup\")]
    [InlineData(@"\Device\LanmanRedirector")]
    [InlineData(@"\\")]
    [InlineData(@"\\localhost")]
    [InlineData(@"\\localhost\")]
    [InlineData(@"\\\Data\f")]                                       // no host
    [InlineData(@"\\localhost\\Data\f")]                             // no share
    [InlineData(@"\\localhost\Data\\f")]
    [InlineData(@"\\localhost\Data\\")]
    [InlineData(@"\\localhost\Data\a\\")]
    [InlineData(@"\\localhost\Data\a\\b")]
    [InlineData(@"\\localhost\Data\..\f")]
    [InlineData(@"\\localhost\Data\a\..")]
    [InlineData(@"\\localhost\Data\.\f")]
    [InlineData(@"\\localhost\..\f")]
    [InlineData(@"\\localhost\.\f")]
    [InlineData(@"\\..\Data\f")]
    [InlineData(@"\Device\Mup\;WebDavRedirector\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;Csc\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;LanmanRedirector\;hgfs\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;Z:0\;RdpDr\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;1:0\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;Z\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;LanmanRedirectorX\localhost\Data\f")]
    [InlineData(@"\Device\Mup\;LanmanRedirector")]
    [InlineData(@"\Device\Mup\;Z:0\localhost")]
    [InlineData(@"\\?\UNC\")]
    [InlineData(@"UNC\localhost")]
    public void A_share_name_that_is_not_converted_is_dropped_and_asks_for_nothing(string nt)
    {
        Assert.True(SharePaths.TryParse(nt, out var name));
        Assert.Null(name);
    }

    [Theory]
    [InlineData(@"\Device\MupX\localhost\Data\f")]
    [InlineData(@"\Device\LanmanRedirector2\localhost\Data\f")]
    [InlineData(@"\Device\HarddiskVolume3\UNC\localhost\Data\f")]
    [InlineData(@"\\?\C:\a")]
    [InlineData(@"\??\C:\a")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"\\.\UNC\localhost\Data\f")]
    [InlineData(@"\\?\Volume{1}\a")]
    [InlineData(@"\localhost\Data\f")]
    [InlineData(@"C:\UNC\localhost\Data\f")]
    [InlineData(@"UNCX\localhost\Data\f")]
    [InlineData(@"dir\f")]
    [InlineData("")]
    public void A_name_that_is_not_of_a_share_is_left_to_the_volumes(string nt) => Assert.False(SharePaths.TryParse(nt, out _));

    [Theory]
    [InlineData(@"\Device\Mup\;Z:0\other\Tools\bin\w.exe", @"\\other\Tools\bin\w.exe")]
    [InlineData(@"\Device\Mup\other\Tools", @"\\other\Tools")]
    public void The_name_is_written_back_as_a_person_writes_it(string nt, string unc)
    {
        Assert.True(SharePaths.TryParse(nt, out var name));
        Assert.Equal(unc, name!.Unc);
    }

    [Fact]
    public void A_part_that_could_not_be_read_keeps_the_one_before_and_loses_nothing_of_the_other()
    {
        var hostsOnly = ShareTable.From(new ShareReading(null, new[] { "NEWNAME" }, "x"), Listed);   // the shares failed
        Assert.Equal((@"D:\data\f", false), Convert(hostsOnly, @"\\NEWNAME\Data\f")!.Value);
        Assert.Equal(((string?)null, false), Convert(hostsOnly, @"\\MYPC\Data\f")!.Value);
        var sharesOnly = ShareTable.From(new ShareReading(new[] { ("New", @"E:\new") }, null, "x"), Listed);   // the hosts failed
        Assert.Equal((@"E:\new\f", false), Convert(sharesOnly, @"\\MYPC\New\f")!.Value);
        Assert.Equal(((string?)null, true), Convert(sharesOnly, @"\\MYPC\Data\f")!.Value);
    }

    [Fact]
    public void A_share_with_no_folder_is_not_in_the_table()
        => Assert.Equal(((string?)null, true), Convert(ShareTable.From(new ShareReading(new[] { ("Printer", "") }, new[] { "" }), ShareTable.Empty), @"\\localhost\Printer\srvsvc")!.Value);

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10")]
    [InlineData("2001:db8::5", "2001:db8::5|2001-db8--5.ipv6-literal.net")]
    [InlineData("fe80::1%12", "fe80::1%12|fe80--1s12.ipv6-literal.net")]
    [InlineData("fe80::1", "")]      // no scope: it does not say which link
    [InlineData("fec0::1", "")]
    public void The_forms_of_an_address(string address, string forms) => Assert.Equal(forms.Split('|', StringSplitOptions.RemoveEmptyEntries), SharePaths.AddressForms(IPAddress.Parse(address)));

    /// <summary>The channel for calls between programs is never a folder: it is dropped and nothing is read again for it.</summary>
    [Theory]
    [InlineData("IPC$", false)]
    [InlineData("ipc$", false)]
    [InlineData("IPC", true)]
    [InlineData("Data", true)]
    public void The_ipc_share_never_asks(string share, bool asks)
    {
        Assert.Null(ShareTable.Empty.Map(new ShareName("localhost", share, "srvsvc"), out bool again));
        Assert.Equal(asks, again);
    }

    /// <summary>every head times every broken rest: a share name that is dropped, with nothing asked. "/" is never a separator in a kernel name (the book would read it as one).</summary>
    [Fact]
    public void Every_form_times_every_broken_name_is_dropped()
    {
        foreach (var form in Forms)
            foreach (var body in new[] { "", "localhost", @"localhost\", @"\Data\f", @"localhost\\f", @"localhost\Data\\f", @"localhost\Data\f\\", @"localhost\Data\.\f", @"localhost\Data\..\f", @"localhost\..\f",
                         @"localhost\Data\a/b", @"localhost\Data/f", @"local/host\Data\f", @"localhost\Data\f/", @";Other\localhost\Data\f" })
                Assert.Equal((form + body, ((string?)null, false)), (form + body, Convert(Listed, form + body)!.Value));
    }
}
