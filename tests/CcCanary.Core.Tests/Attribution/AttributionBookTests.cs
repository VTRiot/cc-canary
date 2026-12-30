using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Tests.Attribution;

public class AttributionBookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private const string Decoy = @"C:\guard\1000c000\a.dat";

    private static long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();
    private static ProcessBirth Born(int pid, DateTimeOffset at, int parent = 1, string? img = "x.exe", string? cmd = null)
        => new(new ProcessIdentity(pid, Ft(at)), parent, img, null, cmd);
    private static FileOpen Del(int pid, DateTimeOffset at, string path = Decoy, long? start = null, FileOpKind k = FileOpKind.Delete)
        => new(pid, start, path, at, k);

    [Fact]
    public void One_process_deleting_the_decoy_is_unique_with_its_pid_and_start_time()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Del(100, T0.AddMilliseconds(-3)));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(new ProcessIdentity(100, Ft(T0.AddSeconds(-5))), Assert.Single(r.Candidates));
    }

    private const string Real1 = @"C:\guard\docs\report1.txt", Real2 = @"C:\guard\docs\report2.txt";

    [Fact]
    public void An_ordinary_file_under_a_place_is_attributed_by_its_own_path()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Del(100, T0.AddMilliseconds(-3), Real1));
        b.Add(Del(100, T0, @"C:\guard\docs\other.txt"));   // another file of the same process: not the one asked about
        var r = b.Attribute(Real1, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(100, Assert.Single(r.Candidates).Pid);
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(@"C:\guard\docs\nobody.txt", T0).Why);
    }

    [Fact]
    public void A_batch_of_paths_gives_one_answer_with_every_process_that_touched_any_of_them_each_in_its_own_window()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Born(200, T0.AddSeconds(-5)));
        b.Add(Born(300, T0.AddSeconds(-5)));
        b.Add(Del(100, T0.AddMilliseconds(-3), Real1));
        b.Add(Del(200, T0.AddSeconds(10), Real2));            // inside Real2's window (10 s later), outside Real1's
        b.Add(Del(300, T0.AddSeconds(10), Real1));            // Real1 was asked about only at T0: 10 s later is not in its window
        var r = b.Attribute(new[] { (Real1, T0), (Real2, T0.AddSeconds(10)) });
        Assert.Equal(AttributionKind.Multiple, r.Kind);
        Assert.Equal(new[] { 100, 200 }, r.Candidates.Select(c => c.Pid).OrderBy(x => x));
        Assert.Equal(AttributionKind.Unknown, b.Attribute(Array.Empty<(string, DateTimeOffset)>()).Kind);
    }

    [Fact]
    public void A_hole_in_the_history_near_any_path_of_a_batch_makes_a_unique_answer_unknown()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Del(100, T0, Real1));
        b.AddLoss(new LostInterval(T0.AddSeconds(20), T0.AddSeconds(21)));   // near Real2's time only
        Assert.Equal(AttributionKind.Unique, b.Attribute(new[] { (Real1, T0) }).Kind);
        var r = b.Attribute(new[] { (Real1, T0), (Real2, T0.AddSeconds(20)) });
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.EventsLost, r.Why);
    }

    [Fact]
    public void Path_case_and_slash_style_do_not_matter()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Del(100, T0, @"c:/GUARD/1000C000/A.DAT"));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void No_request_is_unknown_and_says_no_event()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.NoEvent, r.Why);
        Assert.Empty(r.Candidates);
    }

    [Fact]
    public void Two_processes_on_the_decoy_are_multiple_with_both_as_candidates()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-5)));
        b.Add(Born(200, T0.AddSeconds(-4)));
        b.Add(Del(100, T0.AddMilliseconds(-2)));
        b.Add(Del(200, T0.AddMilliseconds(1), k: FileOpKind.Rename));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Multiple, r.Kind);
        Assert.Equal(new[] { 100, 200 }, r.Candidates.Select(c => c.Pid).OrderBy(x => x));
    }

    [Fact]
    public void A_reused_pid_is_resolved_by_time_to_the_process_that_held_it_then()
    {
        var b = new AttributionBook();
        var oldStart = T0.AddMinutes(-10); var newStart = T0.AddSeconds(-1);
        b.Add(Born(100, oldStart));
        b.End(new ProcessDeath(100, null, T0.AddSeconds(-30)));
        b.Add(Born(100, newStart));                       // the same PID, another process
        b.Add(Del(100, T0));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(Ft(newStart), Assert.Single(r.Candidates).StartFileTime);
    }

    [Fact]
    public void A_request_in_the_gap_between_two_holders_of_a_pid_is_unknown_not_a_guess()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-10)));
        b.End(new ProcessDeath(100, null, T0.AddSeconds(-30)));
        b.Add(Born(100, T0.AddSeconds(5)));
        b.Add(Del(100, T0));   // nobody held PID 100 then
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.UnresolvedProcess, r.Why);
    }

    [Fact]
    public void The_same_pid_with_two_start_times_in_the_window_is_two_processes_multiple()
    {
        var b = new AttributionBook();
        var s1 = T0.AddMinutes(-3); var s2 = T0.AddMilliseconds(-1500);
        b.Add(Born(100, s1)); b.End(new ProcessDeath(100, Ft(s1), T0.AddSeconds(-2)));
        b.Add(Born(100, s2));
        b.Add(Del(100, T0.AddMilliseconds(-1900), start: Ft(s1)));
        b.Add(Del(100, T0.AddMilliseconds(-10), start: Ft(s2)));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Multiple, r.Kind);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public void A_request_whose_start_time_disagrees_with_the_record_is_inconsistent_unknown()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0, start: Ft(T0.AddMinutes(-9))));   // the source names another start than the live record
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.Inconsistent, r.Why);
    }

    [Fact]
    public void A_request_for_a_pid_with_no_record_is_unknown()
    {
        var b = new AttributionBook();
        b.Add(Del(777, T0));
        Assert.Equal(UnknownWhy.UnresolvedProcess, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void Requests_outside_the_window_or_on_other_paths_are_ignored()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0.AddSeconds(-3)));                       // too early
        b.Add(Del(100, T0.AddSeconds(1)));                        // too late
        b.Add(Del(100, T0, @"C:\guard\1000c000\other.dat"));     // another decoy
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void A_plain_open_counts_only_when_the_access_is_destructive()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0, k: FileOpKind.Create));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);                  // access unknown (what ETW really gives): still a candidate, never "harmless"
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0, 0x1).Why);                  // the lock said read-only: left out
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0, AttributionBook.AccessDelete).Kind);   // the lock said delete
    }

    [Fact]
    public void An_open_that_is_known_to_be_read_only_by_its_own_access_is_left_out_but_an_unknown_access_is_not()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Born(200, T0.AddMinutes(-1)));
        b.Add(new FileOpen(100, null, Decoy, T0, FileOpKind.Create, 0x120089));   // read data / attributes / synchronize: harmless
        b.Add(new FileOpen(200, null, Decoy, T0, FileOpKind.Create, null));       // unknown
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(200, Assert.Single(r.Candidates).Pid);
    }

    [Fact]
    public void Two_plain_opens_with_no_access_given_are_multiple_not_unknown()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Born(200, T0.AddMinutes(-1)));
        b.Add(Del(100, T0.AddMilliseconds(-5), k: FileOpKind.Create));
        b.Add(Del(200, T0.AddMilliseconds(5), k: FileOpKind.Create));
        Assert.Equal(AttributionKind.Multiple, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void Our_own_requests_never_count_by_pid_or_by_image_folder()
    {
        bool Self(int pid, string? img) => pid == 50 || (img is not null && img.StartsWith(@"C:\canary\", StringComparison.OrdinalIgnoreCase));
        var b = new AttributionBook(null, Self);
        b.Add(Born(50, T0.AddMinutes(-1)));                                                                     // the service itself
        b.Add(new ProcessBirth(new ProcessIdentity(60, Ft(T0.AddMinutes(-1))), 1, "tray.exe", @"C:\canary\tray.exe", null));   // another of our programs
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(50, T0, k: FileOpKind.Create));
        b.Add(Del(60, T0, k: FileOpKind.Create));
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);                 // only us: nobody
        b.Add(Del(100, T0.AddMilliseconds(3), k: FileOpKind.Create));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);                                 // us left out, the other one is the only candidate
        Assert.Equal(100, Assert.Single(r.Candidates).Pid);
    }

    [Fact]
    public void Without_a_self_filter_the_same_requests_are_all_candidates()
    {
        var b = new AttributionBook();
        b.Add(Born(50, T0.AddMinutes(-1)));
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(50, T0, k: FileOpKind.Create));
        b.Add(Del(100, T0.AddMilliseconds(3), k: FileOpKind.Create));
        Assert.Equal(AttributionKind.Multiple, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void The_width_after_the_ring_is_a_setting_that_switches_unique_and_multiple()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Born(200, T0.AddMinutes(-1)));
        b.Add(Del(100, T0.AddMilliseconds(100), k: FileOpKind.Create));      // exactly the edge of the default 100 ms
        b.Add(Del(200, T0.AddMilliseconds(400), k: FileOpKind.Create));
        Assert.Equal(new AttributionSettings(2000, 100, 3000), b.Settings);             // the defaults
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);              // 400 ms is outside the default 100 ms
        b.Settings = new AttributionSettings(2000, 500);
        Assert.Equal(AttributionKind.Multiple, b.Attribute(Decoy, T0).Kind);            // inside 500 ms
        b.Settings = new AttributionSettings(2000, 0);
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);                  // 0 ms: nothing after the ring counts
    }

    [Fact]
    public void The_width_after_the_ring_includes_exactly_its_edge()
    {
        var b = new AttributionBook { Settings = new AttributionSettings(2000, 300) };
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0.AddMilliseconds(300), k: FileOpKind.Create));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
        b.Settings = new AttributionSettings(2000, 299);
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void The_width_before_the_ring_is_a_setting_too()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0.AddMilliseconds(-1500), k: FileOpKind.Create));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
        b.Settings = new AttributionSettings(1000, 250);
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);
        b.Settings = new AttributionSettings(1500, 250);                                // exactly the edge
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void A_setting_outside_the_range_is_refused_by_the_book_and_changes_nothing()
    {
        var b = new AttributionBook();
        Assert.Throws<ArgumentException>(() => b.Settings = new AttributionSettings(99, 250));
        Assert.Throws<ArgumentException>(() => b.Settings = new AttributionSettings(2000, 2001));
        Assert.Throws<ArgumentException>(() => b.Settings = new AttributionSettings(2000, 250, 499));
        Assert.Throws<ArgumentException>(() => b.Settings = new AttributionSettings(2000, 250, 10001));
        Assert.Equal(AttributionSettings.Default, b.Settings);
    }

    [Fact]
    public void A_rename_of_a_folder_above_the_decoy_counts_but_a_write_to_one_does_not()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0, @"C:\guard", k: FileOpKind.Write));
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);
        b.Add(Del(100, T0, @"C:\guard", k: FileOpKind.Rename));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void The_path_filter_keeps_only_what_is_under_a_guarded_place()
    {
        var b = new AttributionBook(p => p.StartsWith(@"C:\guard", StringComparison.OrdinalIgnoreCase));
        b.Add(Born(100, T0.AddMinutes(-1)));
        b.Add(Del(100, T0, @"D:\elsewhere\x"));
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(@"D:\elsewhere\x", T0).Why);
    }

    [Fact]
    public void A_pid_with_two_live_records_is_not_named_unique_even_when_the_request_has_no_start_time()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddMinutes(-10)));
        b.Add(Born(100, T0.AddSeconds(-1)));   // the first end was missed: two live records for PID 100
        b.Add(Del(100, T0));                    // the request carries no start time
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.Inconsistent, r.Why);
        Assert.Empty(r.Candidates);
    }
}
