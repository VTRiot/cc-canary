using CcCanary.Core.Attribution;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Tests.Attribution;

// B45 (2): a stretch the history may have lost events in, registered BEFORE an answer began, can be taken out by the retention AFTER it began (a newer stretch came in far from the window). The answer's matching may then have run without it,
// and the number of the registration cannot say so. The taking-out is counted in its own order (LossMark.Dropped) and the stretch that was taken out is kept (bounded) to be tested against the window.
// The expected values are written from the design (D5: a stretch the answer did not see that touches its times means "the owner is not known"), not from the code. Retention: 30 s measured from the end of the newest stretch.
public class B452LostDroppedTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private static IReadOnlyList<(string Path, DateTimeOffset Time)> Touch(DateTimeOffset at) => new[] { (@"C:\guard\a.dat", at) };
    private static readonly LostInterval Near = new(T0 - TimeSpan.FromMilliseconds(100), T0 + TimeSpan.FromMilliseconds(10));
    private static readonly LostInterval Newer = new(T0 + TimeSpan.FromSeconds(40), T0 + TimeSpan.FromSeconds(41));   // ends 41 s after T0: everything that ended before T0 + 11 s is older than the retention

    [Fact]
    public void B452_the_mark_reads_both_numbers_and_starts_at_zero()
    {
        var book = new AttributionBook();
        Assert.Equal(new AttributionBook.LossMark(0, 0), book.CurrentLossMark);
        book.AddLoss(Near);
        book.AddLoss(Newer);   // takes Near out of what the matching reads
        Assert.Equal(new AttributionBook.LossMark(2, 1), book.CurrentLossMark);
    }

    // A2: the case a review gave. Registered before the answer began (in the stretches the matching reads, touching the window); a newer one far from the window comes in meanwhile and the retention takes the first one out.
    [Fact]
    public void B452_A2_a_touching_stretch_registered_before_the_answer_and_taken_out_by_the_retention_after_it_began_is_a_miss()
    {
        var book = new AttributionBook();
        book.AddLoss(Near);
        var mark = book.CurrentLossMark;
        Assert.False(book.LossMissedSince(mark, Touch(T0), book.Settings));   // still there: the matching sees it
        book.AddLoss(Newer);
        Assert.True(book.LossMissedSince(mark, Touch(T0), book.Settings));
    }

    // A3: not touching the window: not a miss. Also: taken out BEFORE the answer began (the matching never had it either way) is not about this answer.
    [Theory]
    [InlineData("far_taken_out_after", false)]
    [InlineData("touching_taken_out_before_the_answer_began", false)]
    [InlineData("touching_taken_out_after", true)]
    public void B452_A3_only_a_stretch_touching_the_window_and_taken_out_after_the_answer_began_is_a_miss(string how, bool expected)
    {
        var book = new AttributionBook();
        book.AddLoss(how == "far_taken_out_after" ? new LostInterval(T0 - TimeSpan.FromHours(1), T0 - TimeSpan.FromMinutes(59)) : Near);
        if (how == "touching_taken_out_before_the_answer_began") book.AddLoss(Newer);
        var mark = book.CurrentLossMark;
        if (how != "touching_taken_out_before_the_answer_began") book.AddLoss(Newer);
        Assert.Equal(expected, book.LossMissedSince(mark, Touch(T0), book.Settings));
    }

    [Theory]
    [InlineData("overlaps", true)]
    [InlineData("far", false)]
    [InlineData("just_after_the_window", false)]
    [InlineData("just_before_the_window", false)]
    [InlineData("at_the_edge_after", true)]
    [InlineData("at_the_edge_before", true)]
    public void B452_A3_the_edges_of_the_window_for_a_stretch_taken_out_after_the_answer_began(string where, bool expected)
    {
        var book = new AttributionBook();
        var w = book.Settings;   // default 2 s before, 100 ms after
        var before = TimeSpan.FromMilliseconds(w.WindowBeforeMs); var after = TimeSpan.FromMilliseconds(w.WindowAfterMs);
        var tick = TimeSpan.FromMilliseconds(1);
        var l = where switch
        {
            "overlaps" => Near,
            "far" => new LostInterval(T0 - TimeSpan.FromHours(1), T0 - TimeSpan.FromMinutes(59)),
            "just_after_the_window" => new LostInterval(T0 + after + tick, T0 + after + TimeSpan.FromSeconds(1)),
            "just_before_the_window" => new LostInterval(T0 - before - TimeSpan.FromSeconds(1), T0 - before - tick),
            "at_the_edge_after" => new LostInterval(T0 + after, T0 + after + TimeSpan.FromSeconds(1)),
            _ => new LostInterval(T0 - before - TimeSpan.FromSeconds(1), T0 - before),
        };
        book.AddLoss(l);
        var mark = book.CurrentLossMark;
        book.AddLoss(new LostInterval(T0 + TimeSpan.FromMinutes(5), T0 + TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1)));   // takes it out
        Assert.Equal(expected, book.LossMissedSince(mark, Touch(T0), book.Settings));
    }

    [Theory]
    [InlineData(2000, true)]
    [InlineData(100, false)]
    public void B452_the_test_uses_the_window_it_is_given_and_never_the_settings_of_the_moment(int beforeMs, bool expected)
    {
        var book = new AttributionBook();
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromMilliseconds(1500), T0 - TimeSpan.FromMilliseconds(1200)));
        var mark = book.CurrentLossMark;
        book.AddLoss(Newer);
        book.Settings = new AttributionSettings(100, 100);
        Assert.Equal(expected, book.LossMissedSince(mark, Touch(T0), new AttributionSettings(beforeMs, 100)));
    }

    // A stretch the matching reads can be longer than the registration it came from (joined with a newer one). Its first registration can leave the log before the answer began while the joined stretch is still read; the joined one is what is taken out later.
    [Fact]
    public void B452_a_joined_stretch_whose_first_registration_left_the_log_before_the_answer_is_judged_as_the_joined_stretch()
    {
        var book = new AttributionBook();
        book.AddLoss(Near);                                                                              // 1: touches the window
        book.AddLoss(new LostInterval(T0 + TimeSpan.FromMilliseconds(5), T0 + TimeSpan.FromSeconds(31)));   // 2: joins 1 in what the matching reads; takes 1 out of the log (older than 30 s from this one)
        var mark = book.CurrentLossMark;
        Assert.False(book.LossMissedSince(mark, Touch(T0), book.Settings));
        book.AddLoss(new LostInterval(T0 + TimeSpan.FromSeconds(100), T0 + TimeSpan.FromSeconds(101)));   // takes the joined stretch out
        Assert.True(book.LossMissedSince(mark, Touch(T0), book.Settings));
    }

    // A4: the list of what was taken out has a limit (DropLogMax = 1024). Over it the answer cannot be tested and is told as a miss. The stretches are far from the window, so only the overflow can say true.
    [Theory]
    [InlineData(1, false)]
    [InlineData(1024, false)]
    [InlineData(1025, true)]
    [InlineData(2000, true)]
    public void B452_A4_over_the_limit_of_the_list_taken_out_it_is_a_miss_even_when_none_touched(int count, bool expected)
    {
        var book = new AttributionBook();
        var baseT = T0 - TimeSpan.FromHours(2);
        for (int i = 0; i < count; i++) book.AddLoss(new LostInterval(baseT + TimeSpan.FromMilliseconds(10 * i), baseT + TimeSpan.FromMilliseconds(10 * i + 1)));   // all within 30 s of each other: all stay in what the matching reads
        var mark = book.CurrentLossMark;
        book.AddLoss(new LostInterval(baseT + TimeSpan.FromSeconds(100), baseT + TimeSpan.FromSeconds(101)));   // takes them all out at once
        Assert.Equal(expected, book.LossMissedSince(mark, Touch(T0), book.Settings));
    }

    [Fact]
    public void B452_overflow_is_about_the_answers_that_began_before_it_only()
    {
        var book = new AttributionBook();
        var baseT = T0 - TimeSpan.FromHours(2);
        for (int i = 0; i < 2000; i++) book.AddLoss(new LostInterval(baseT + TimeSpan.FromMilliseconds(10 * i), baseT + TimeSpan.FromMilliseconds(10 * i + 1)));
        book.AddLoss(new LostInterval(baseT + TimeSpan.FromSeconds(100), baseT + TimeSpan.FromSeconds(101)));
        var later = book.CurrentLossMark;   // an answer that begins after the overflow
        Assert.False(book.LossMissedSince(later, Touch(T0), book.Settings));
    }

    // the rules that were there stay: a registration after the answer began that was taken out of the log is a miss whatever it touched (N4Fix3BookTests)
    [Fact]
    public void B452_a_registration_after_the_answer_began_that_was_taken_out_stays_a_miss_even_when_it_did_not_touch()
    {
        var book = new AttributionBook();
        var mark = book.CurrentLossMark;
        book.AddLoss(new LostInterval(T0 - TimeSpan.FromHours(1), T0 - TimeSpan.FromMinutes(59)));
        book.AddLoss(Newer);
        Assert.True(book.LossMissedSince(mark, Touch(T0), book.Settings));
    }
}
