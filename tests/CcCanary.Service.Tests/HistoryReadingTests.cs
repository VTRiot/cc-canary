using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CcCanary.Core.Ipc;

namespace CcCanary.Service.Tests;

// 1.4 stage A: what is read out of the records (plan section 8: T1, T2, T5). Every folder is a temporary one.
public class HistoryReadingTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions FileJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static HistoryBody Body(DateTimeOffset at, IReadOnlyList<string>? places = null, IReadOnlyList<HistoryVerdict>? verdicts = null,
        IReadOnlyList<HistoryParty>? parties = null, int omitted = 0, IReadOnlyList<IReadOnlyList<HistoryLink>>? chains = null, int format = 1) =>
        new(format, Guid.NewGuid().ToString("N"), at, null, at, null, places ?? new[] { @"D:\work" }, verdicts ?? new[] { new HistoryVerdict("Unknown", null) },
            chains ?? Array.Empty<IReadOnlyList<HistoryLink>>(), parties ?? Array.Empty<HistoryParty>(), omitted, false, false, false);

    private static string Put(string dir, DateTimeOffset at, HistoryBody body)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, HistoryStore.FileNameOf(at, body.Id));
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(body, FileJson));
        return path;
    }

    private static HistoryResponse Read(string dir, Action<string>? beforeOpen = null, WatchedSnapshot? watched = null) => HistoryReading.Read(dir, watched, Day.AddDays(1), beforeOpen);

    private static byte[] Wire(HistoryResponse r) => JsonSerializer.SerializeToUtf8Bytes(r, IpcProtocol.HistoryJson);

    [Fact]
    public void T1_a_thousand_long_records_fit_the_limit_and_the_counts_add_up()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        string longPlace = "D:\\" + new string('長', 300), longName = new string('名', 200) + ".exe";
        var files = Enumerable.Range(0, 1000).Select(i => Put(dir, Day.AddSeconds(i), Body(Day.AddSeconds(i), new[] { longPlace, longPlace + "2", "E:\\x" },
            new[] { new HistoryVerdict("AI", longName), new HistoryVerdict("Script", longName), new HistoryVerdict("Unknown", null) }))).ToList();
        var watched = new WatchedSnapshot(Day.AddDays(-35), Enumerable.Repeat((byte)15, 3360).ToArray());
        // one is tidied away after the listing
        var r = Read(dir, f => { if (f == files[^1]) File.Delete(f); }, watched);

        Assert.True(r.Ok);
        Assert.True(Wire(r).Length <= IpcProtocol.MaxMessageBytes, "bytes " + Wire(r).Length);
        Assert.NotEmpty(r.Items);
        Assert.Equal(999, r.Items.Count + r.NotShown + r.Unreadable);
        Assert.Equal(r.Items.Select(i => i.At).OrderByDescending(x => x), r.Items.Select(i => i.At));
        Assert.Equal(Day.AddSeconds(998), r.Items[0].At);
        Assert.Equal(3, r.Items[0].PlacesTotal);
        Assert.Equal(2, r.Items[0].Places.Count);
        Assert.Equal(120, r.Items[0].Places[0].Length);
        Assert.Contains("…", r.Items[0].Places[0]);
        Assert.Equal(60, r.Items[0].Verdicts[0].Name!.Length);
        Assert.Contains("長", Encoding.UTF8.GetString(Wire(r)));   // not written as escapes
    }

    [Fact]
    public void T9_the_order_is_that_of_the_time_in_the_record_not_of_the_name()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        Put(dir, Day.AddSeconds(5), Body(Day.AddSeconds(1)));
        Put(dir, Day.AddSeconds(1), Body(Day.AddSeconds(5)));
        Assert.Equal(new[] { Day.AddSeconds(5), Day.AddSeconds(1) }, Read(dir).Items.Select(i => i.At));
    }

    [Fact]
    public void T1_only_the_newest_200_are_opened()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        for (int i = 0; i < 210; i++)
        {
            string path = Put(dir, Day.AddSeconds(i), Body(Day.AddSeconds(i)));
            if (i >= 10) File.WriteAllText(path, "{broken");
        }
        var r = Read(dir);
        Assert.True(r.Ok);
        Assert.Empty(r.Items);
        Assert.Equal(200, r.Unreadable);
        Assert.Equal(10, r.NotShown);
    }

    private static readonly string[] ItemKeys = { "At", "Resumed", "SavedAt", "EndedAt", "Places", "PlacesTotal", "Verdicts", "VerdictsTotal", "Outcomes", "AwaitingAck", "LastRungAt" };

    [Fact]
    public void T2_the_answer_has_nothing_that_must_not_be_handed_over()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        var parties = new[] { new HistoryParty("SECRETPARTY.exe", 987654, Day.AddDays(-3), "SECRETROLE", true, true, null) };
        var chains = new IReadOnlyList<HistoryLink>[] { new[] { new HistoryLink("SECRETCHAIN --command-line", 876543, "SECRETPASSED") } };
        var body = Body(Day, parties: parties, chains: chains, verdicts: new[] { new HistoryVerdict("AI", "pid 765432"), new HistoryVerdict("Script", @"C:\SECRETDIR\py.exe") });
        string path = Put(dir, Day, body);
        var r = Read(dir);
        var item = Assert.Single(r.Items);
        Assert.Null(item.Verdicts[0].Name);
        Assert.Equal("py.exe", item.Verdicts[1].Name);
        string json = Encoding.UTF8.GetString(Wire(r));
        foreach (string no in new[] { "SECRET", "987654", "876543", "765432", body.Id, Path.GetFileName(path), Day.AddDays(-3).ToString("yyyy-MM-dd") })
            Assert.DoesNotContain(no, json);
        var one = JsonNode.Parse(json)!["Items"]![0]!.AsObject();
        Assert.Equal(ItemKeys.OrderBy(x => x), one.Select(p => p.Key).OrderBy(x => x));
        Assert.Equal(new[] { "Kind", "Name" }, one["Verdicts"]![0]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void T2_each_party_is_counted_once_and_every_kind_of_verdict_is_shown()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        HistoryParty P(string? outcome, bool frozen = false) => new("x.exe", 1, Day, "r", frozen, frozen, outcome);
        var parties = new[] { P("終了した"), P("解凍した"), P("解凍した"), P("もう居ない"), P("止めないまま承知した"), P(null, true), P(null), P("some new word") };
        var verdicts = new[] { new HistoryVerdict("AI", "a"), new HistoryVerdict("AI", "b"), new HistoryVerdict("AI", "c"), new HistoryVerdict("Script", "d"), new HistoryVerdict("Unknown", null) };
        Put(dir, Day, Body(Day, verdicts: verdicts, parties: parties, omitted: 4));
        var item = Assert.Single(Read(dir).Items);
        Assert.Equal(new HistoryOutcomes(1, 2, 1, 1, 1, 1, 5), item.Outcomes);
        Assert.Equal(new[] { "AI", "Script", "Unknown" }, item.Verdicts.Select(v => v.Kind));
        Assert.Equal(5, item.VerdictsTotal);
    }

    [Fact]
    public void T2_words_this_version_does_not_know_are_one_kind_and_do_not_push_out_another()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        Put(dir, Day, Body(Day, verdicts: new[] { new HistoryVerdict("X", null), new HistoryVerdict("Y", null), new HistoryVerdict("AI", "a"), new HistoryVerdict("Script", "d") }));
        Assert.Equal(new[] { "Unknown", "AI", "Script" }, Assert.Single(Read(dir).Items).Verdicts.Select(v => v.Kind));
    }

    [Fact]
    public void T5_a_folder_that_cannot_be_looked_at_is_not_called_empty()
    {
        using var t = new TempDir();
        string file = Path.Combine(t.Path, "history");
        File.WriteAllText(file, "a file of that name");
        Assert.False(Read(file).Ok);
        Assert.False(Read(Path.Combine(t.Path, "bad\0name")).Ok);   // the attributes cannot be asked for: Directory.Exists only says "no"
    }

    [Fact]
    public void T2_a_cut_does_not_split_a_surrogate_pair()
    {
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);   // a lone half of a pair throws
        for (int lead = 0; lead < 2; lead++)
        {
            string cut = HistoryReading.Cut(new string('a', lead) + string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F424), 100)), 20);
            Assert.True(cut.Length <= 20);
            Assert.NotEmpty(utf8.GetBytes(cut));
        }
    }

    [Fact]
    public void T5_one_bad_record_is_that_record_only()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        Put(dir, Day, Body(Day));
        File.WriteAllText(Put(dir, Day.AddSeconds(1), Body(Day)), "{broken");
        File.WriteAllBytes(Put(dir, Day.AddSeconds(2), Body(Day)), new byte[HistoryReading.MaxFileBytes + 1]);
        Put(dir, Day.AddSeconds(3), Body(Day, format: 2));
        Put(dir, Day.AddSeconds(4), Body(Day) with { StartedAt = null });
        File.WriteAllText(Put(dir, Day.AddSeconds(5), Body(Day)), "{\"format\":1}");
        Put(dir, Day.AddSeconds(5.5), Body(Day) with { SavedAt = default });
        string held = Put(dir, Day.AddSeconds(6), Body(Day));
        string gone = Put(dir, Day.AddSeconds(7), Body(Day));
        string junction = Path.Combine(dir, HistoryStore.FileNameOf(Day.AddSeconds(8), Guid.NewGuid().ToString("N")));
        Junction.Make(junction, t.Sub("elsewhere"));
        Put(dir, Day.AddSeconds(9), Body(Day.AddSeconds(9)));
        File.WriteAllText(Path.Combine(dir, "other.txt"), "x");
        File.WriteAllText(Path.Combine(dir, "watched.json"), "{broken");
        try
        {
            using var hold = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);
            var r = Read(dir, f => { if (f == gone) File.Delete(f); });
            Assert.True(r.Ok);
            Assert.Equal(new[] { Day.AddSeconds(9), Day }, r.Items.Select(i => i.At));
            Assert.Equal(8, r.Unreadable);   // broken, too large, format, no time, no lists, no time of saving, held, link
            Assert.Equal(0, r.NotShown);
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void T5_no_folder_is_empty_and_a_linked_folder_is_not_ok()
    {
        using var t = new TempDir();
        var none = Read(Path.Combine(t.Path, "history"));
        Assert.True(none.Ok);
        Assert.Empty(none.Items);

        string target = t.Sub("target"), link = Path.Combine(t.Path, "linked");
        Put(target, Day, Body(Day));
        Junction.Make(link, target);
        try
        {
            var r = Read(link);
            Assert.False(r.Ok);
            Assert.Empty(r.Items);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void T5_the_records_are_given_when_the_watched_time_cannot_be_read()
    {
        using var t = new TempDir();
        string dir = t.Sub("history");
        Put(dir, Day, Body(Day));
        File.WriteAllText(Path.Combine(dir, "watched.json"), "{}");
        using var hold = new FileStream(Path.Combine(dir, "watched.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var watched = new WatchedTime(dir, _ => { });
        Assert.False(watched.EnsureLoaded(Day, 1));
        var r = Read(dir, watched: watched.Snapshot);
        Assert.True(r.Ok);
        Assert.Single(r.Items);
        Assert.Null(r.WatchedMinutes);
        Assert.Null(r.WatchedFrom);
    }
}

/// <summary>A directory junction made by the test (needs no privilege). Removed by the test with a delete that does not go in.</summary>
internal static class Junction
{
    public static void Make(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + link + "\" \"" + target + "\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(10000) && p.ExitCode == 0, "mklink failed");
    }
}
