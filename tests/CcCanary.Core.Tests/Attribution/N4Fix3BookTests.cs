using CcCanary.Core.Attribution;

namespace CcCanary.Core.Tests.Attribution;

// N4 first slice, fix 3: the stretches the history may have lost events in are counted as they are registered, so an answer can ask "did a stretch that touches my times come in after I began".
// The expected values are written from the design (D5), not from the code.
public class N4Fix3BookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
    private static IReadOnlyList<(string Path, DateTimeOffset Time)> Touch(DateTimeOffset at) => new[] { (@"C:\guard\a.dat", at) };

    [Fact]
    public void N4f3_the_number_goes_up_by_one_for_each_stretch_registered_and_starts_at_zero()
    {
        var book = new AttributionBook();
        Assert.Equal(0, book.LossSeq);
        book.AddLoss(new LostInterval(T0, T0.AddSeconds(1)));
        book.AddLoss(new LostInterval(T0.AddSeconds(5), T0.AddSeconds(6)));
        Assert.Equal(2, book.LossSeq);
    }

    [Theory]
    [InlineData("overlaps", true)]
    [InlineData("far", false)]
    [InlineData("just_after_the_window", false)]
    [InlineData("just_before_the_window", false)]
    [InlineData("at_the_edge_after", true)]
    [InlineData("at_the_edge_before", true)]
    public void N4f3_only_a_stretch_registered_after_the_number_and_touching_the_window_counts(string where, bool expected)
    {
        var book = new AttributionBook();
        var w = book.Settings;   // default 2 s before, 100 ms after
        var before = TimeSpan.FromMilliseconds(w.WindowBeforeMs); var after = TimeSpan.FromMilliseconds(w.WindowAfterMs);
        var tick = TimeSpan.FromMilliseconds(1);
        var l = where switch
        {
            "overlaps" => new LostInterval(T0 - TimeSpan.FromMilliseconds(100), T0 + TimeSpan.FromMilliseconds(10)),
            "far" => new LostInterval(T0 - TimeSpan.FromHours(1), T0 - TimeSpan.FromMinutes(59)),
            "just_after_the_window" => new LostInterval(T0 + after + tick, T0 + after + TimeSpan.FromSeconds(1)),
            "just_before_the_window" => new LostInterval(T0 - before - TimeSpan.FromSeconds(1), T0 - before - tick),
            "at_the_edge_after" => new LostInterval(T0 + after, T0 + after + TimeSpan.FromSeconds(1)),
            _ => new LostInterval(T0 - before - TimeSpan.FromSeconds(1), T0 - before),
        };
        long seq = book.LossSeq;
        book.AddLoss(l);
        Assert.Equal(expected, book.LossRegisteredSince(seq, Touch(T0), book.Settings));
    }

    [Fact]
    public void N4f3_a_stretch_registered_before_the_number_is_not_counted_and_one_that_joins_an_older_stretch_is_still_new()
    {
        var book = new AttributionBook();
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(500), T0));
        long seq = book.LossSeq;
        Assert.False(book.LossRegisteredSince(seq, Touch(T0), book.Settings));   // there before the answer began: the answer sees it itself
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(100), T0 + TimeSpan.FromMilliseconds(50)));   // joins the older one in the stretches the answer reads
        Assert.True(book.LossRegisteredSince(seq, Touch(T0), book.Settings));
    }

    [Fact]
    public void N4f3_an_open_stretch_with_no_end_that_was_registered_after_the_number_counts()
    {
        var book = new AttributionBook();
        long seq = book.LossSeq;
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(100), DateTimeOffset.MaxValue));
        Assert.True(book.LossRegisteredSince(seq, Touch(T0), book.Settings));
        Assert.False(book.LossRegisteredSince(book.LossSeq, Touch(T0), book.Settings));
    }

    // ---- N4 fix 4 ----

    [Theory]
    [InlineData(2000, true)]    // the window the answer's matching used (2 s before): the stretch 1.5 s before the ring touches it
    [InlineData(100, false)]    // a narrower window: it does not
    public void N4f4_1_the_test_uses_the_window_it_is_given_and_never_the_settings_of_the_moment(int beforeMs, bool expected)
    {
        var book = new AttributionBook();
        long seq = book.LossSeq;
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(1500), T0 - TimeSpan.FromMilliseconds(1200)));
        book.Settings = new CcCanary.Core.Settings.AttributionSettings(100, 100);   // the settings of the moment are narrow either way
        Assert.Equal(expected, book.LossRegisteredSince(seq, Touch(T0), new CcCanary.Core.Settings.AttributionSettings(beforeMs, 100)));
    }

    private static readonly LostInterval Far = new(T0 - TimeSpan.FromHours(1), T0 - TimeSpan.FromMinutes(59));

    [Theory]
    [InlineData("touching_then_over_the_count_limit", true)]   // the stretch that touched is taken out by the count limit: it cannot be tested, so it is "may have"
    [InlineData("far_then_over_the_count_limit", true)]        // the one taken out was far: still not testable, the safe side
    [InlineData("over_the_count_limit_before_the_number", false)]   // everything taken out was registered before the number was read: the answer is not about it
    public void N4f4_2_a_registration_taken_out_of_the_log_since_the_number_was_read_is_told_as_may_have(string how, bool expected)
    {
        var book = new AttributionBook();
        if (how == "over_the_count_limit_before_the_number") for (int i = 0; i < 1100; i++) book.AddLoss(Far);
        long seq = book.LossSeq;
        if (how == "touching_then_over_the_count_limit") { book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(100), T0)); for (int i = 0; i < 1024; i++) book.AddLoss(Far); }
        else if (how == "far_then_over_the_count_limit") for (int i = 0; i < 1025; i++) book.AddLoss(Far);
        else book.AddLoss(Far);
        Assert.Equal(expected, book.LossRegisteredSince(seq, Touch(T0), book.Settings));
    }

    [Theory]
    [InlineData(true, true)]     // a registration after the number is taken out by the retention (a later stretch ended more than 30 s after it): may have
    [InlineData(false, false)]   // the same, registered before the number was read: not about this answer
    public void N4f4_2_a_registration_taken_out_by_the_retention_is_told_as_may_have_only_for_an_answer_that_began_before_it(bool afterTheNumber, bool expected)
    {
        var book = new AttributionBook();
        if (!afterTheNumber) book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(100), T0));
        long seq = book.LossSeq;
        if (afterTheNumber) book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(100), T0));
        book.AddLoss(new LostInterval(T0 + TimeSpan.FromSeconds(40), T0 + TimeSpan.FromSeconds(41)));   // ends 41 s later: the first is older than the retention measured from it
        Assert.Equal(expected, book.LossRegisteredSince(seq, Touch(T0 + TimeSpan.FromMinutes(5)), book.Settings));   // the times asked about are far from every stretch: only "taken out" can say true
    }

    [Fact]
    public void N4f4_1_the_answer_carries_the_settings_its_matching_was_made_with()
    {
        var book = new AttributionBook();
        book.Settings = new CcCanary.Core.Settings.AttributionSettings(1500, 50, 700);
        using var responder = new StopResponder(book, new CcCanary.Core.Freeze.FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>()));
        var o = responder.Respond(new[] { (@"C:\guard\1000c000\a.dat", T0) }, null, TimeSpan.Zero);
        Assert.Equal(new CcCanary.Core.Settings.AttributionSettings(1500, 50, 700), o.Window);
        book.Settings = new CcCanary.Core.Settings.AttributionSettings(300, 0, 600);
        Assert.Equal(new CcCanary.Core.Settings.AttributionSettings(300, 0, 600), responder.Respond(new[] { (@"C:\guard\1000c000\a.dat", T0) }, null, TimeSpan.Zero).Window);   // the next answer reads the new values
    }
}
