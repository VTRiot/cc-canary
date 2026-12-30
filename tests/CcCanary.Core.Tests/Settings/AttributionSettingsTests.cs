using CcCanary.Core.Attribution;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Tests.Settings;

public class AttributionSettingsTests : IDisposable
{
    private readonly List<string> _dirs = new();
    private string Dir() { var d = Path.Combine(Path.GetTempPath(), "cccanary_core_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); _dirs.Add(d); return d; }
    public void Dispose()
    {
        foreach (var d in _dirs)
            try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_defaults_are_two_seconds_before_100_ms_after_and_a_three_second_deadline_and_inside_the_ranges()
    {
        var d = AttributionSettings.Default;
        Assert.Equal(2000, d.WindowBeforeMs);
        Assert.Equal(100, d.WindowAfterMs);
        Assert.Equal(3000, d.DeadlineMs);
        Assert.True(d.IsDefault);
        Assert.Null(d.Problem());
    }

    [Theory]
    [InlineData(100, 0, 500, true)]
    [InlineData(10000, 2000, 10000, true)]
    [InlineData(99, 250, 3000, false)]
    [InlineData(10001, 250, 3000, false)]
    [InlineData(2000, -1, 3000, false)]
    [InlineData(2000, 2001, 3000, false)]
    [InlineData(2000, 100, 499, false)]      // one below the shortest deadline
    [InlineData(2000, 100, 500, true)]
    [InlineData(2000, 100, 10000, true)]
    [InlineData(2000, 100, 10001, false)]    // one above the longest deadline
    [InlineData(2000, 600, 600, true)]       // deadline = after width: allowed
    [InlineData(2000, 600, 599, false)]      // deadline = after width - 1: refused
    [InlineData(2000, 2000, 2000, true)]
    [InlineData(2000, 2000, 1999, false)]
    [InlineData(2000, 100, 0, false)]
    [InlineData(2000, 100, -1, false)]
    [InlineData(0, 0, 0, false)]
    [InlineData(-5, 5000, 20000, false)]
    public void Both_edges_of_all_three_ranges_are_inside_and_one_step_further_is_outside(int before, int after, int deadline, bool ok)
    {
        Assert.Equal(ok, AttributionSettings.Problem(before, after, deadline) is null);
        Assert.Equal(ok, new AttributionSettings(before, after, deadline).Problem() is null);
    }

    [Fact]
    public void A_missing_value_is_refused_and_the_reason_names_the_bad_one()
    {
        Assert.NotNull(AttributionSettings.Problem(null, 250, 3000));
        Assert.NotNull(AttributionSettings.Problem(2000, null, 3000));
        Assert.NotNull(AttributionSettings.Problem(2000, 250, null));
        string p = AttributionSettings.Problem(50, 5000, 100)!;
        Assert.Contains("前の幅", p);
        Assert.Contains("後の幅", p);
        Assert.Contains("期限", p);
        string onlyAfter = AttributionSettings.Problem(2000, 5000, 3000)!;
        Assert.DoesNotContain("前の幅", onlyAfter);
        Assert.Contains("後の幅", onlyAfter);
        Assert.DoesNotContain("期限は", onlyAfter);
        string onlyDeadline = AttributionSettings.Problem(2000, 100, 20000)!;
        Assert.DoesNotContain("前の幅", onlyDeadline);
        Assert.DoesNotContain("後の幅は", onlyDeadline);
        Assert.Contains("期限は 500〜10000 ミリ秒（指定: 20000）", onlyDeadline);
    }

    [Fact]
    public void A_deadline_shorter_than_the_after_width_is_refused_with_both_values_in_the_reason()
    {
        Assert.Equal("期限は後の幅以上にしてください（後の幅 600 ミリ秒、期限 599 ミリ秒）", AttributionSettings.Problem(2000, 600, 599));
        Assert.Null(AttributionSettings.Problem(2000, 600, 600));
        string both = AttributionSettings.Problem(2000, 2001, 600)!;      // a range error is said by itself, not mixed with the ordering reason
        Assert.DoesNotContain("以上にしてください", both);
        Assert.Throws<ArgumentException>(() => AttributionSettingsStore.Save(Path.Combine(Dir(), "a.json"), new AttributionSettings(2000, 700, 600)));
    }

    [Fact]
    public void The_widest_before_width_stays_inside_what_the_book_keeps()
    {
        Assert.True(TimeSpan.FromMilliseconds(AttributionSettings.MaxBeforeMs) < AttributionBook.EventRetention);
    }

    [Fact]
    public void A_saved_value_comes_back_and_a_missing_file_gives_the_defaults()
    {
        string dir = Dir();
        string f = Path.Combine(dir, "attribution.json");
        var m = AttributionSettingsStore.Load(f);
        Assert.Equal(AttributionSettingsLoadStatus.Missing, m.Status);
        Assert.Equal(AttributionSettings.Default, m.Settings);
        AttributionSettingsStore.Save(f, new AttributionSettings(3500, 400, 7000));
        var r = AttributionSettingsStore.Load(f);
        Assert.Equal(AttributionSettingsLoadStatus.Ok, r.Status);
        Assert.Equal(new AttributionSettings(3500, 400, 7000), r.Settings);
        AttributionSettingsStore.Save(f, new AttributionSettings(1200, 0, 500));   // saved again over the old one
        Assert.Equal(new AttributionSettings(1200, 0, 500), AttributionSettingsStore.Load(f).Settings);
        Assert.False(File.Exists(AttributionSettingsStore.TempPathFor(f)));
    }

    [Fact]
    public void Saving_a_value_outside_the_range_throws_and_leaves_the_file_alone()
    {
        string dir = Dir();
        string f = Path.Combine(dir, "attribution.json");
        AttributionSettingsStore.Save(f, new AttributionSettings(3000, 300, 4000));
        Assert.Throws<ArgumentException>(() => AttributionSettingsStore.Save(f, new AttributionSettings(3000, 5000)));
        Assert.Throws<ArgumentException>(() => AttributionSettingsStore.Save(f, new AttributionSettings(3000, 300, 499)));
        Assert.Throws<ArgumentException>(() => AttributionSettingsStore.Save(f, new AttributionSettings(3000, 300, 10001)));
        Assert.Equal(new AttributionSettings(3000, 300, 4000), AttributionSettingsStore.Load(f).Settings);
    }

    // A file saved by the version before the deadline became a setting has no DeadlineMs: it still reads, with the default deadline (the widths it holds are kept as they are).
    [Fact]
    public void A_file_saved_before_the_deadline_existed_still_reads_and_the_deadline_is_the_default()
    {
        string f = Path.Combine(Dir(), "attribution.json");
        File.WriteAllText(f, "{\"Format\":1,\"WindowBeforeMs\":1800,\"WindowAfterMs\":250}");
        var r = AttributionSettingsStore.Load(f);
        Assert.Equal(AttributionSettingsLoadStatus.Ok, r.Status);
        Assert.Null(r.Problem);
        Assert.Equal(new AttributionSettings(1800, 250, AttributionSettings.DefaultDeadlineMs), r.Settings);
        Assert.Equal(3000, r.Settings.DeadlineMs);
    }

    [Fact]
    public void The_saved_file_holds_the_deadline_by_name()
    {
        string f = Path.Combine(Dir(), "attribution.json");
        AttributionSettingsStore.Save(f, new AttributionSettings(2000, 100, 6500));
        Assert.Contains("\"DeadlineMs\": 6500", File.ReadAllText(f));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"Format\":2,\"WindowBeforeMs\":2000,\"WindowAfterMs\":250}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":5,\"WindowAfterMs\":250}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":99999}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":\"x\",\"WindowAfterMs\":250}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":700,\"DeadlineMs\":600}")]   // deadline shorter than the after width
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":250,\"DeadlineMs\":499}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":250,\"DeadlineMs\":10001}")]
    [InlineData("{\"Format\":1,\"WindowBeforeMs\":2000,\"WindowAfterMs\":250,\"DeadlineMs\":\"x\"}")]
    public void A_file_that_cannot_be_used_is_corrupt_and_gives_the_defaults(string content)
    {
        string f = Path.Combine(Dir(), "attribution.json");
        File.WriteAllText(f, content);
        var r = AttributionSettingsStore.Load(f);
        Assert.Equal(AttributionSettingsLoadStatus.Corrupt, r.Status);
        Assert.Equal(AttributionSettings.Default, r.Settings);
        Assert.False(string.IsNullOrEmpty(r.Problem));
    }
}
