using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>
/// B51 fix 1: the cells of the table in the report, enumerated by code. The EXPECTATION of each cell is written from the promises of the plan (what the OS stamps, what the clock gives, who was alive), never from what the code returned.
/// Axes: how the birth reaches the table (a start event on time / a start event told after the jump / a rundown row of the first session / a rundown row of a session made again) x the birth before or after the jump
/// x the size of the jump (none, inside the 50 ms tolerance, 3.4 s, -3.4 s, 300 s) x what the OS says now about the PID (the same process / another process holds the PID / unreadable) x the request and the ring before or after the jump.
/// Cells that cannot happen are not made (Valid says why).
/// </summary>
public class B51Fix1MatrixTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const int Pid = 4242;
    private const double Tj = 100;   // the jump

    public enum Arrival { StartOnTime, StartLate, RundownFirst, RundownAgain }
    public enum OsRead { Same, Reused, Unreadable }

    // why a cell is not made: a request cannot come before its process was born (StartOnTime After / ring before the birth); StartLate is a birth BEFORE the jump told after it; the first session's rundown lists processes that were running before the service (born before);
    // a rundown row is the row of the process that holds the PID now (there is no "another process holds it"); a rundown of a session made again comes after the jump, so only requests after it are in its input
    private static bool Valid(Arrival a, bool birthBefore, OsRead os, bool opBefore) => a switch
    {
        Arrival.StartOnTime => !opBefore || birthBefore,
        Arrival.StartLate => birthBefore,
        Arrival.RundownFirst => birthBefore && os != OsRead.Reused,
        Arrival.RundownAgain => os != OsRead.Reused && !opBefore,
        _ => false,
    };

    public static IEnumerable<object[]> Cells()
    {
        foreach (double jump in new[] { 0.0, 0.02, 3.4, -3.4, 300.0 })
            foreach (var a in Enum.GetValues<Arrival>())
                foreach (bool birthBefore in new[] { true, false })
                    foreach (var os in Enum.GetValues<OsRead>())
                        foreach (bool opBefore in new[] { true, false })
                            if (Valid(a, birthBefore, os, opBefore)) yield return new object[] { jump, a.ToString(), birthBefore, os.ToString(), opBefore };
    }

    private static double BirthTime(Arrival a, bool before) => a switch
    {
        Arrival.RundownFirst => -1000,   // long before the service began (the anchor is at 0)
        _ => before ? 50 : (a == Arrival.RundownAgain ? 119.5 : 150),   // a birth after the jump of a session made again: just before the rundown (the rundown at 120)
    };

    private static double ArrivalTime(Arrival a, double tb) => a switch
    {
        Arrival.StartOnTime => tb,
        Arrival.StartLate => 110,      // told after the jump
        Arrival.RundownFirst => 0.5,   // the first session's rundown, at the start
        _ => 120,                      // the session made again, after the jump
    };

    [Fact]
    public void B51_Matrix_has_cells_of_every_arrival_and_the_count_is_the_one_the_report_gives()
    {
        var cells = Cells().ToList();
        Assert.Equal(115, cells.Count);   // the report's table: 45 + 30 + 20 + 20
        foreach (var a in Enum.GetNames<Arrival>()) Assert.Contains(cells, c => (string)c[1] == a);
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void B51_Matrix_the_cell_is_named_and_registered_as_the_promises_say(double jump, string arrival, bool birthBefore, string osRead, bool opBefore)
    {
        var a = Enum.Parse<Arrival>(arrival); var os = Enum.Parse<OsRead>(osRead);
        double tb = BirthTime(a, birthBefore), ta = ArrivalTime(a, tb), te = opBefore ? 60 : (birthBefore ? 200 : tb + 0.7), tr = te + 0.05;   // a process born after the jump deletes the decoy 0.7 s after it began: the request is close to the birth (a birth placed on the wrong clock by the jump would be "after" the request)
        var w = new JumpWorld(); w.SetJump(Tj, jump);
        var real = new ProcessIdentity(Pid, w.OsStart(tb));   // what the OS stamped at the birth
        ProcessIdentity? osNow = os switch { OsRead.Same => real, OsRead.Reused => new ProcessIdentity(Pid, real.StartFileTime + 3600L * 10_000_000), _ => null };
        var problems = new List<string>();
        var m = new EtwEventMapper(w.Clock, pid => pid == Pid ? osNow : null, problems.Add);
        var book = new AttributionBook();
        bool rundown = a is Arrival.RundownFirst or Arrival.RundownAgain;

        // delivered in the order of time
        var steps = new List<(double At, Action Do)>
        {
            (ta, () => { if (m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(tb), JumpWorld.Qpc(rundown ? ta : tb), rundown) is { } b) book.Add(b); }),
            (te, () => book.Add(m.File(Pid, Decoy, JumpWorld.EtwStamp(te), JumpWorld.Qpc(te), FileOpKind.Delete))),
        };
        foreach (var s in steps.OrderBy(s => s.At)) { w.Now = s.At; s.Do(); }
        w.Now = tr;
        var r = book.Attribute(Decoy, w.FrameAt(tr));

        string cell = "jump " + jump + " " + arrival + " birthBefore=" + birthBefore + " os=" + osRead + " opBefore=" + opBefore + ": ";

        // --- promises ---
        // who is registered: a rundown row of a process the OS can read -> the OS's own pair; a start event -> the OS's pair when it is within the tolerance of the birth's moment on the wall clock as it stands at arrival, else a pair made from that moment
        long momentOnWallNow = (w.Wall(ta) - JumpWorld.Sec(ta - tb)).UtcDateTime.ToFileTimeUtc();
        ProcessIdentity? registered = null; bool counted = false;
        if (rundown) { if (osNow is { } o1) registered = o1; }
        // B51 fix 5: a birth told after the wall clock moved by more than the tolerance (the samples see it) is not given the OS's pair, and is counted whether or not the OS can read the PID
        else if (!(a == Arrival.StartLate && Math.Abs(jump) > 0.05) && osNow is { } o2 && Math.Abs(o2.StartFileTime - momentOnWallNow) <= StopResponder.StartToleranceTicks) registered = o2;
        else { registered = new ProcessIdentity(Pid, momentOnWallNow); counted = osNow is not null || (a == Arrival.StartLate && Math.Abs(jump) > 0.05); }

        // alive at the request: a start event is on the history's clock from the birth. A rundown row of a process that was running before is exact in the first session; in a session made again it is the OS's start moved by the offset of now: exact for a birth after the jump, off by the jump for one before it
        bool alive = registered is not null;
        if (alive && a == Arrival.RundownAgain && birthBefore)
        {
            var lifeStart = w.FrameAt(tb) - JumpWorld.Sec(jump);   // off by the jump (the table's S6: not promised, the outcome follows from the offset)
            alive = lifeStart <= w.FrameAt(te) + TimeSpan.FromTicks(ProcessTable.ParentEndSlackTicks);
        }

        if (alive)
        {
            Assert.True(r.Kind == AttributionKind.Unique, cell + r.Kind + " " + r.Reason);
            Assert.Equal(registered!.Value, Assert.Single(r.Candidates));
        }
        else
        {
            Assert.True(r.Kind == AttributionKind.Unknown && r.Why == UnknownWhy.UnresolvedProcess, cell + r.Kind + " " + r.Why + " " + r.Reason);
        }
        Assert.Equal(counted ? 1 : 0, m.MismatchCount);
        Assert.Equal(counted ? 1 : 0, problems.Count(p => p.StartsWith("B4:")));
        // what the check before freezing asks (|OS - recorded| <= 50 ms), against what the OS says for this very process
        if (registered is { } reg && osNow is { } now2 && os == OsRead.Same)
            Assert.Equal(!counted, Math.Abs(now2.StartFileTime - reg.StartFileTime) <= StopResponder.StartToleranceTicks);
    }
}

/// <summary>[1] B4 and its edge: the tolerance is the one the check before freezing uses; the count reaches the notes (power-of-two lines).</summary>
public class B51Fix1B4Tests
{
    private const int Pid = 4242;

    // a jump d between the birth (10) and its arrival (12): the moment on the wall now is off from the OS's start by d. The edge: exactly 50 ms is the OS's (<=), one tick more is not
    [Theory]
    [InlineData(0.05, true)] [InlineData(-0.05, true)] [InlineData(0.02, true)] [InlineData(-0.02, true)]
    [InlineData(0.0500001, false)] [InlineData(-0.0500001, false)] [InlineData(3.4, false)]
    public void B51_B4_the_edge_of_the_tolerance(double d, bool osIdentity)
    {
        var w = new JumpWorld(); w.SetJump(10.5, d);
        var os = new ProcessIdentity(Pid, w.OsStart(10));
        var problems = new List<string>();
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? os : null, problems.Add);
        w.Now = 12;
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!;
        Assert.Equal(osIdentity, b.Identity == os);
        Assert.Equal(osIdentity, Math.Abs(os.StartFileTime - b.Identity.StartFileTime) <= StopResponder.StartToleranceTicks);   // what the check before freezing will say
        Assert.Equal(osIdentity ? 0 : 1, m.MismatchCount);
    }

    // the PID already reused by another process (the OS says another start time): the same outcome as a jump (they cannot be told apart): the made-up pair, counted. A birth of a process the OS cannot read is not counted
    [Fact]
    public void B51_B4_a_reused_pid_is_counted_and_an_unreadable_one_is_not()
    {
        var w = new JumpWorld(); w.Now = 10;
        var other = new ProcessIdentity(Pid, w.OsStart(10) + 5L * 10_000_000);
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? other : null);
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!;
        Assert.NotEqual(other, b.Identity);
        Assert.Equal(1, m.MismatchCount);
        var gone = new EtwEventMapper(w.Clock, _ => null);
        gone.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false);
        Assert.Equal(0, gone.MismatchCount);
    }

    [Fact]
    public void B51_B4_the_notes_get_a_line_at_1_2_4_8_and_a_rundown_or_an_implausible_qpc_is_not_counted()
    {
        var w = new JumpWorld(); w.Now = 10;
        var problems = new List<string>();
        var other = new ProcessIdentity(Pid, w.OsStart(10) + 5L * 10_000_000);
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? other : null, problems.Add);
        for (int i = 1; i <= 9; i++) m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false);
        Assert.Equal(9, m.MismatchCount);
        Assert.Equal(new[] { 1, 2, 4, 8 }.Select(n => "B4: " + n + " birth(s)").ToArray(), problems.Select(p => p[..(p.IndexOf("birth(s)") + 8)]).ToArray());
        m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), rundown: true);
        m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10) + 100 * JumpWorld.Freq, false);   // not a QPC: S3's count, not B4's
        Assert.Equal(9, m.MismatchCount);
        Assert.Equal(1, m.ImplausibleCount);
    }
}

/// <summary>[2] a rundown row's frame is never taken over a start event's; [3] two lives of a PID that share the OS start time; both orders.</summary>
public class B51Fix1TableTests
{
    private static long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 3, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double s) => T0 + JumpWorld.Sec(s);
    private static readonly ProcessIdentity Same = new(300, Ft(T0));   // the pair both lives get from the OS

    private static ProcessBirth Start(double s, int parent = 1) => new(Same, parent, "x.exe", null, null, At(s));
    private static ProcessBirth Rundown(double s) => new(Same, 1, "x.exe", null, null, At(s), Rundown: true);

    // --- [2] the frame to keep (value table: start event = exact; rundown = off by a jump) ---
    [Fact]
    public void B51F1_rundown_after_the_start_event_does_not_replace_its_frame()
    {
        var t = new ProcessTable(); t.Add(Start(10)); t.Add(Rundown(6.6));
        Assert.Equal(Ft(At(10)), t.ByPid(300).Single().LifeStart);
    }

    [Fact]
    public void B51F1_start_event_after_the_rundown_row_takes_its_frame()
    {
        var t = new ProcessTable(); t.Add(Rundown(6.6)); t.Add(Start(10));
        Assert.Equal(Ft(At(10)), t.ByPid(300).Single().LifeStart);
    }

    [Fact]
    public void B51F1_two_rundown_rows_keep_the_first_and_a_lone_one_is_its_own()
    {
        var t = new ProcessTable(); t.Add(Rundown(6.6)); t.Add(Rundown(9.9));
        Assert.Equal(Ft(At(6.6)), t.ByPid(300).Single().LifeStart);
        var t2 = new ProcessTable(); t2.Add(Rundown(9.9));
        Assert.Equal(Ft(At(9.9)), t2.ByPid(300).Single().LifeStart);
    }

    // --- [3] the lives of a PID with one OS start time ---
    // rows: (old life: no end / ended at 20) x (new birth: frame 30 after the end / frame 15 not after / no frame) -> one record or two
    [Theory]
    [InlineData(false, 30.0, 1)]    // no end seen on the old one: cannot be told apart (an end may have been missed): one record, as before
    [InlineData(true, 30.0, 2)]     // the old one ended at 20, the new one was born at 30: a later life
    [InlineData(true, 20.0, 1)]     // born at its end: not after it
    [InlineData(true, 15.0, 1)]     // before the end: the same life told again
    [InlineData(true, -1.0, 1)]     // no frame: cannot be told (as before)
    public void B51F1_lives_with_the_same_os_start_are_one_record_or_two(bool oldEnded, double newFrame, int records)
    {
        var t = new ProcessTable(); t.Add(Start(10));
        if (oldEnded) t.End(new ProcessDeath(300, null, At(20), OnClock: true));
        t.Add(newFrame < 0 ? new ProcessBirth(Same, 1, "x.exe", null, null) : Start(newFrame));
        Assert.Equal(records, t.ByPid(300).Count);
    }

    [Fact]
    public void B51F1_two_lives_are_told_apart_by_the_events_clock_and_the_current_one_is_what_the_pair_finds()
    {
        var t = new ProcessTable();
        t.Add(Start(10)); t.End(new ProcessDeath(300, null, At(20), OnClock: true));
        t.Add(Start(30));
        Assert.Empty(t.AliveAt(300, At(25)));                                   // between them nobody held the PID
        Assert.Equal(Ft(At(10)), Assert.Single(t.AliveAt(300, At(15))).LifeStart);
        Assert.Equal(Ft(At(30)), Assert.Single(t.AliveAt(300, At(35))).LifeStart);
        Assert.Equal(Ft(At(30)), Assert.Single(t.Alive()).LifeStart);
        Assert.Equal(Ft(At(30)), t.Find(Same)!.LifeStart);                      // the one with no end
        // the end of the pair is the open life's; the old one keeps its end
        t.End(new ProcessDeath(300, Same.StartFileTime, At(40), OnClock: true));
        var rs = t.ByPid(300);
        Assert.Equal(Ft(At(20)), rs[0].EndFileTime); Assert.Equal(Ft(At(40)), rs[1].EndFileTime);
        Assert.Equal(Ft(At(30)), t.Find(Same)!.LifeStart);                      // all ended: the latest
        Assert.Empty(t.Alive());
        // a second end for the pair changes nothing
        t.End(new ProcessDeath(300, Same.StartFileTime, At(50), OnClock: true));
        Assert.Equal(Ft(At(40)), t.ByPid(300)[1].EndFileTime);
    }

    [Fact]
    public void B51F1_the_children_of_a_pair_are_the_current_lifes_only()
    {
        var t = new ProcessTable();
        t.Add(Start(10)); t.Add(new ProcessBirth(new ProcessIdentity(400, Ft(At(12))), 300, "old-child.exe", null, null, At(12)));   // a child of the old life, still running
        t.End(new ProcessDeath(300, null, At(20), OnClock: true));
        t.Add(Start(30)); t.Add(new ProcessBirth(new ProcessIdentity(500, Ft(At(32))), 300, "new-child.exe", null, null, At(32)));
        var kids = t.LiveChildren()[Same];
        Assert.Equal(new[] { 500 }, kids.Select(k => k.Pid).ToArray());
        Assert.Equal(new[] { 500 }, t.Children()[Same].Select(k => k.Pid).ToArray());
    }

    [Fact]
    public void B51F1_a_request_after_the_clock_went_back_names_the_later_life()
    {
        // the wall clock went back: the later life got the very OS start time of the earlier one; the book (frames) still says who held the PID at each request
        var book = new AttributionBook();
        book.Add(Start(10)); book.End(new ProcessDeath(300, null, At(20), OnClock: true)); book.Add(Start(30));
        book.Add(new FileOpen(300, null, @"C:\guard\d", At(35), FileOpKind.Delete));
        var r = book.Attribute(@"C:\guard\d", At(35.05));
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(Same, Assert.Single(r.Candidates));
    }

    // --- [4] the retention's "now": the events' clock when anything on it was told, the wall clock otherwise ---
    // cells: trigger (4096 adds / over the cap) x a birth that carries a frame (yes / no) x an end that says OnClock (yes / no). Frame mode <=> (a framed birth or an OnClock end): then the relay that ended a moment ago on the events' clock is kept although the wall clock is 2 h ahead
    [Theory]
    [InlineData(false, true, true)] [InlineData(false, true, false)] [InlineData(false, false, true)] [InlineData(false, false, false)]
    [InlineData(true, true, true)] [InlineData(true, true, false)] [InlineData(true, false, true)] [InlineData(true, false, false)]
    public void B51F1_prune_measures_now_on_the_events_clock_once_anything_on_it_was_told(bool overCap, bool framedBirth, bool endOnClock)
    {
        var wall = DateTimeOffset.UtcNow;
        var f0 = wall - TimeSpan.FromHours(2);   // the events' clock is 2 h behind the wall (the wall jumped ahead)
        var t = new ProcessTable();
        ProcessBirth Mk(int pid, DateTimeOffset at) => new(new ProcessIdentity(pid, Ft(at)), 1, "x.exe", null, null, framedBirth ? at : null);
        var older = new ProcessIdentity(699, Ft(f0)); var relay = new ProcessIdentity(700, Ft(f0));
        t.Add(Mk(699, f0)); t.End(new ProcessDeath(699, null, f0 + TimeSpan.FromMilliseconds(500), endOnClock));   // E0: the oldest ended (the cap drops it first)
        t.Add(Mk(700, f0)); t.End(new ProcessDeath(700, null, f0 + TimeSpan.FromSeconds(1), endOnClock));
        int n = overCap ? ProcessTable.MaxRecords - 1 : 4200;   // adds that run the prune: the 4096th (and every 4096th after); over the cap the last add is the one that makes the count MaxRecords + 1 (the periodic prunes run on the way too: the trigger cannot be isolated through the table's door, the time cut they all use is what is looked at)
        for (int i = 0; i < n; i++) t.Add(Mk(1000 + i, f0 + TimeSpan.FromSeconds(2) + TimeSpan.FromMilliseconds(i % 1000)));
        bool frameMode = framedBirth || endOnClock;
        Assert.Equal(frameMode, t.Find(relay) is not null);
        if (!frameMode) Assert.Null(t.Find(older));
    }
}

/// <summary>[6] L2 and L4: a stretch of lost events across a jump, and two jumps.</summary>
public class B51Fix1LossAndTwoJumpTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const int Pid = 4242;

    // L2: the lost stretch began before the jump (8 .. 20 on the history's clock) and the ring is after it (21): the window (2 s before) reaches into the stretch. A ring 10 s later does not
    [Theory]
    [InlineData(21.0, true)]
    [InlineData(30.0, false)]
    public void B51_L2_a_lost_stretch_that_began_before_the_jump_still_covers_a_ring_after_it(double tr, bool lost)
    {
        var w = new JumpWorld(); w.SetJump(15, 3.4);
        var os = new ProcessIdentity(Pid, w.OsStart(5));
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? os : null);
        var book = new AttributionBook();
        w.Now = 5; book.Add(m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(5), JumpWorld.Qpc(5), false)!);
        book.AddLoss(new LostInterval(w.FrameAt(8), w.FrameAt(20)));
        w.Now = tr; book.Add(m.File(Pid, Decoy, JumpWorld.EtwStamp(tr - 0.5), JumpWorld.Qpc(tr - 0.5), FileOpKind.Delete));
        var r = book.Attribute(Decoy, w.FrameAt(tr));
        if (lost) { Assert.Equal(AttributionKind.Unknown, r.Kind); Assert.Equal(UnknownWhy.EventsLost, r.Why); }
        else { Assert.Equal(AttributionKind.Unique, r.Kind); Assert.Equal(os, Assert.Single(r.Candidates)); }
    }

    // L4: two jumps (back 3.4 s at 20, forward 3.4 s at 30 / back 300 s at 20 and back again at 30): the birth and the requests before, between and after them
    [Theory]
    [InlineData(-3.4, 3.4)] [InlineData(-300.0, -300.0)] [InlineData(300.0, -300.0)] [InlineData(3.4, 3.4)]
    public void B51_L4_two_jumps_give_what_no_jump_gives(double first, double second)
    {
        foreach (double tb in new[] { 10.0, 25.0, 35.0 })
            foreach (double te in new[] { 12.0, 26.0, 40.0 })
            {
                if (te <= tb) continue;
                var w = new JumpWorld(); w.SetJump(20, first); w.AddJump(30, second);
                var os = new ProcessIdentity(Pid, w.OsStart(tb));
                var m = new EtwEventMapper(w.Clock, p => p == Pid ? os : null);
                var book = new AttributionBook();
                w.Now = tb; var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(tb), JumpWorld.Qpc(tb), false)!;
                Assert.Equal(os, b.Identity);
                book.Add(b);
                w.Now = te; book.Add(m.File(Pid, Decoy, JumpWorld.EtwStamp(te), JumpWorld.Qpc(te), FileOpKind.Delete));
                var r = book.Attribute(Decoy, w.FrameAt(te + 0.05));
                Assert.True(r.Kind == AttributionKind.Unique, "tb " + tb + " te " + te + ": " + r.Kind + " " + r.Reason);
                Assert.Equal(os, Assert.Single(r.Candidates));
            }
    }

    private sealed class Host : ISessionHost
    {
        public string? Ended; public int Restarts;
        public long? ReadEventsLost() => 0;
        public string? ReaderEndedWhy() => Ended;
        public void Teardown() { }
        public void Restart() { Restarts++; Ended = null; }
    }

    [Theory]
    [InlineData(-300.0, 300.0)] [InlineData(300.0, -300.0)] [InlineData(-300.0, -300.0)]
    public void B51_L4_the_retry_waits_its_interval_across_two_jumps(double first, double second)
    {
        var w = new JumpWorld(); w.Now = 1;
        var host = new Host(); var lost = new List<LostInterval>();
        var sup = new SessionSupervisor(host, lost.Add, _ => { }, w.Clock.FrameNow);
        host.Ended = "reader ended (test)";
        w.Now = 2; sup.Tick(w.Clock.FrameNow);
        w.SetJump(2.2, first); w.AddJump(2.8, second);
        w.Now = 3; sup.Tick(w.Clock.FrameNow);
        Assert.Equal(0, host.Restarts);
        w.Now = 2 + SessionSupervisor.RetryInterval.TotalSeconds + 0.1; sup.Tick(w.Clock.FrameNow);
        Assert.Equal(1, host.Restarts);
        Assert.All(lost, l => Assert.True(l.From <= l.To));
    }
}
