using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>
/// B51: a play-acted machine in which the wall clock jumps. Times are seconds since the anchor (the moment the AttributionClock was made).
/// QPC runs straight; the wall clock runs straight until JumpAt and is moved by Jump after it; the ETW session's own time (TimeStamp: a pairing made at the session start) never follows a jump.
/// The OS stamps a process's start with the wall clock of that moment (OsStart). Nothing here reads the real clock or starts a process.
/// </summary>
internal sealed class JumpWorld
{
    public static readonly DateTimeOffset W0 = new(2026, 12, 17, 3, 0, 0, TimeSpan.Zero);
    public const long Freq = 10_000_000;
    public const long Q0 = 5_000_000_000_000;

    public double Now;   // the moment of processing (the clock reads see it)
    public double JumpAt = double.PositiveInfinity;
    public TimeSpan Jump;
    private readonly List<(double At, TimeSpan By)> _more = new();   // B51 fix 1 (L4): further jumps after the first
    public readonly AttributionClock Clock;

    public JumpWorld() { Clock = new AttributionClock(() => Qpc(Now), Freq, () => Wall(Now)); }

    public static TimeSpan Sec(double s) => TimeSpan.FromTicks((long)Math.Round(s * TimeSpan.TicksPerSecond));   // to the tick (the boundary tests move by one tick)
    public DateTimeOffset Wall(double t)
    {
        var w = W0 + Sec(t) + (t >= JumpAt ? Jump : TimeSpan.Zero);
        foreach (var m in _more) if (t >= m.At) w += m.By;
        return w;
    }
    public static long Qpc(double t) => Q0 + (long)Math.Round(t * Freq);
    /// <summary>The ETW event's own time: the session's pairing, which does not follow a jump.</summary>
    public const double EtwSkew = 0.5;   // the ETW session pairing is not the service anchor (made at another moment; QPC drifts against the wall, ~100 ppm = 8.6 s a day)
    public static DateTime EtwStamp(double t) => (W0 + TimeSpan.FromSeconds(t + EtwSkew)).UtcDateTime;
    public long OsStart(double tBirth) => Wall(tBirth).UtcDateTime.ToFileTimeUtc();
    public DateTimeOffset FrameAt(double t) => Clock.FrameOf(Qpc(t));
    public void SetJump(double at, double seconds) { JumpAt = at; Jump = Sec(seconds); _more.Clear(); }
    /// <summary>A further jump (the first one is <see cref="SetJump"/>).</summary>
    public void AddJump(double at, double seconds) => _more.Add((at, Sec(seconds)));
}

public class AttributionClockTests
{
    [Fact]
    public void B51_clock_FrameOf_does_not_move_with_the_wall_clock_and_WallFileTimeOf_does()
    {
        var w = new JumpWorld(); w.SetJump(5, 3.4);
        w.Now = 10;
        Assert.Equal(JumpWorld.W0 + TimeSpan.FromSeconds(7), w.Clock.FrameOf(JumpWorld.Qpc(7)));
        Assert.Equal(JumpWorld.W0 + TimeSpan.FromSeconds(10), w.Clock.FrameNow);   // after the jump: still the straight line
        Assert.Equal((JumpWorld.W0 + TimeSpan.FromSeconds(10 + 3.4)).UtcDateTime.ToFileTimeUtc(), w.Clock.WallFileTimeOf(JumpWorld.Qpc(10)));   // the wall as it stands now
        Assert.Equal((JumpWorld.W0 + TimeSpan.FromSeconds(8 + 3.4)).UtcDateTime.ToFileTimeUtc(), w.Clock.WallFileTimeOf(JumpWorld.Qpc(8)));
    }

    [Fact]
    public void B51_clock_the_anchor_is_taken_once()
    {
        var w = new JumpWorld(); w.Now = 0;
        var before = w.Clock.FrameOf(JumpWorld.Qpc(2));
        w.SetJump(1, -300); w.Now = 50;
        Assert.Equal(before, w.Clock.FrameOf(JumpWorld.Qpc(2)));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1.0, true)]     // the edge: a second ahead
    [InlineData(1.001, false)]  // more than a second ahead
    [InlineData(-86400.0, true)]   // the edge: a day behind
    [InlineData(-86400.001, false)]
    public void B51_clock_Plausible_edges(double secondsFromNow, bool expected)
    {
        var w = new JumpWorld(); w.Now = 100000;
        Assert.Equal(expected, w.Clock.Plausible(JumpWorld.Qpc(w.Now) + (long)Math.Round(secondsFromNow * JumpWorld.Freq)));
    }
}

public class B51JumpAttributionTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const int Pid = 4242;

    // where the jump falls relative to (birth tb=10, event te, ring tr): A event and ring before the jump, B event before / ring after, C event after / ring before, D birth after the jump (everything after), E birth before / event and ring after
    public static IEnumerable<object[]> Matrix()
    {
        foreach (double jump in new[] { -300.0, -3.4, -0.02, 0.0, 0.02, 3.4, 300.0, 7200.0 })   // 0.0 = F0, no jump (the control)
            foreach (string pos in new[] { "A", "B", "C", "D", "E" })
                yield return new object[] { jump, pos };
    }

    private static (double tj, double te, double tr) Times(string pos) => pos switch
    {
        "A" => (30, 20, 20.05),
        "B" => (20.02, 20, 20.05),
        "C" => (20.01, 20.05, 20),
        "D" => (5, 20, 20.05),
        "E" => (15, 20, 20.05),
        _ => throw new ArgumentException(pos),
    };

    private static (EtwEventMapper M, List<string> Problems) MapperFor(JumpWorld w, ProcessIdentity? os)
    {
        var problems = new List<string>();
        return (new EtwEventMapper(w.Clock, pid => pid == Pid ? os : null, problems.Add), problems);
    }

    // F0..F12 (plan section 5-1) and B1..B3: the one who touched the decoy is named uniquely, and is registered with the OS's start time, wherever the jump falls
    [Theory]
    [MemberData(nameof(Matrix))]
    public void B51_F_the_one_who_touched_is_named_uniquely_after_a_jump_of_the_wall_clock(double jump, string pos)
    {
        var (tj, te, tr) = Times(pos);
        var w = new JumpWorld(); w.SetJump(tj, jump);
        const double tb = 10;
        var os = new ProcessIdentity(Pid, w.OsStart(tb));
        var (m, problems) = MapperFor(w, os);
        var book = new AttributionBook();

        w.Now = tb;   // delivered at once
        var birth = m.Birth(Pid, 1, "x.exe", "cmd /c x", JumpWorld.EtwStamp(tb), JumpWorld.Qpc(tb), rundown: false);
        Assert.NotNull(birth);
        Assert.Equal(os, birth!.Identity);   // B1/B2/B3: the OS's start time, not an ETW-made one
        book.Add(birth);
        w.Now = Math.Max(te, tr);
        book.Add(m.File(Pid, Decoy, JumpWorld.EtwStamp(te), JumpWorld.Qpc(te), FileOpKind.Delete));
        var ring = w.FrameAt(tr);   // the ring is stamped from its own QPC tick, the same counter

        var r = book.Attribute(Decoy, ring);

        Assert.True(r.Kind == AttributionKind.Unique, "jump " + jump + " pos " + pos + ": " + r.Kind + " " + r.Reason);
        Assert.Equal(os, Assert.Single(r.Candidates));
        Assert.Empty(problems);
        Assert.True(Math.Abs(os.StartFileTime - birth.Identity.StartFileTime) <= StopResponder.StartToleranceTicks);   // the check before freezing (StopResponder: |OS - recorded| <= 50 ms) passes
    }

    // B2/B3 + acceptance 3: what is registered is within the check's tolerance of what the OS says (the check before freezing)
    [Theory]
    [InlineData(-3.4)] [InlineData(3.4)] [InlineData(300.0)] [InlineData(-300.0)]
    public void B51_B2_a_process_born_after_the_jump_passes_the_check_before_freezing(double jump)
    {
        var w = new JumpWorld(); w.SetJump(5, jump);
        var os = new ProcessIdentity(Pid, w.OsStart(10));
        var (m, _) = MapperFor(w, os);
        w.Now = 10;
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!;
        Assert.True(Math.Abs(os.StartFileTime - b.Identity.StartFileTime) <= StopResponder.StartToleranceTicks);
        Assert.Equal(w.FrameAt(10), b.BornAt);
    }

    // B4: told after a jump that came AFTER the birth: the OS's start and the moment no longer agree. Not promised: the identity is the made-up one (the check before freezing then says "another process": the safe side).
    [Theory]
    [InlineData(3.4)] [InlineData(-3.4)] [InlineData(300.0)]
    public void B51_B4_a_birth_told_after_a_jump_that_followed_it_is_not_taken_as_the_os_process(double jump)
    {
        var w = new JumpWorld(); w.SetJump(10.5, jump);
        var os = new ProcessIdentity(Pid, w.OsStart(10));   // stamped before the jump
        var (m, _) = MapperFor(w, os);
        w.Now = 12;   // delivered late, after the jump
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!;
        Assert.NotEqual(os, b.Identity);
        Assert.True(Math.Abs(os.StartFileTime - b.Identity.StartFileTime) > StopResponder.StartToleranceTicks);
        // the registration and the answer still work (the owner is named; it is the freeze that is refused later)
        var book = new AttributionBook(); book.Add(b);
        book.Add(m.File(Pid, Decoy, JumpWorld.EtwStamp(11), JumpWorld.Qpc(11), FileOpKind.Delete));
        Assert.Equal(AttributionKind.Unique, book.Attribute(Decoy, w.FrameAt(11.05)).Kind);
    }

    [Fact]
    public void B51_B4_a_jump_inside_the_tolerance_still_gives_the_os_identity()
    {
        var w = new JumpWorld(); w.SetJump(10.5, 0.02);
        var os = new ProcessIdentity(Pid, w.OsStart(10));
        var (m, _) = MapperFor(w, os);
        w.Now = 12;
        Assert.Equal(os, m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!.Identity);
    }

    // B6 (fix 1 [2]: a rundown row now carries a BornAt: the OS's start time moved onto the history's clock by the wall clock's offset as it stands now)
    [Theory]
    [InlineData(1.0, 5.0, 3.4, -3.4)]    // born before the jump: off by the jump (the one disagreement left; the table's S6)
    [InlineData(1.0, 5.0, -3.4, 3.4)]
    [InlineData(7.0, 5.0, 3.4, 0.0)]     // born after the jump: exact
    [InlineData(7.0, 5.0, -300.0, 0.0)]
    [InlineData(1.0, 50.0, 3.4, 0.0)]    // the jump is later than now: not yet in the wall clock
    public void B51_B6_a_rundown_row_keeps_the_os_start_and_is_placed_on_the_history_clock_by_the_offset_of_now(double tBorn, double tJump, double jump, double errorSeconds)
    {
        var w = new JumpWorld(); w.SetJump(tJump, jump);
        var os = new ProcessIdentity(Pid, w.OsStart(tBorn));
        var (m, _) = MapperFor(w, os);
        w.Now = 10;
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(9), JumpWorld.Qpc(9), rundown: true)!;
        Assert.Equal(os, b.Identity);
        Assert.True(b.Rundown);
        Assert.Equal(w.FrameAt(tBorn) + JumpWorld.Sec(errorSeconds), b.BornAt);
    }

    [Fact]
    public void B51_B6_a_rundown_row_of_an_unreadable_process_is_dropped()
    {
        var w = new JumpWorld(); w.Now = 10;
        var (m, _) = MapperFor(w, null);
        Assert.Null(m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(9), JumpWorld.Qpc(9), rundown: true));
    }

    [Theory]
    [InlineData(3.4)] [InlineData(-3.4)] [InlineData(300.0)]
    public void B51_B7_when_the_os_cannot_be_read_the_made_up_identity_is_the_wall_time_of_the_birth_not_the_session_pairing(double jump)
    {
        var w = new JumpWorld(); w.SetJump(5, jump); w.Now = 10;
        var (m, _) = MapperFor(w, null);
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), JumpWorld.Qpc(10), false)!;
        Assert.Equal(w.OsStart(10), b.Identity.StartFileTime);                      // what the OS would have stamped
        Assert.NotEqual(JumpWorld.EtwStamp(10).ToFileTimeUtc(), b.Identity.StartFileTime);   // not the session's old pairing
    }

    // S3: a reading that is not a QPC of this machine: the event's own time is used, once told as a problem
    [Fact]
    public void B51_S3_an_implausible_qpc_falls_back_to_the_event_time_and_is_told_once()
    {
        var w = new JumpWorld(); w.Now = 10;
        var os = new ProcessIdentity(Pid, w.OsStart(10));
        var (m, problems) = MapperFor(w, os);
        long bad = JumpWorld.Qpc(10) + 100 * JumpWorld.Freq;   // 100 s ahead
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(10), bad, false)!;
        var f = m.File(Pid, Decoy, JumpWorld.EtwStamp(10.5), bad, FileOpKind.Delete);
        var d = m.Death(Pid, JumpWorld.EtwStamp(11), bad);
        Assert.Null(b.BornAt);
        Assert.Equal(new DateTimeOffset(JumpWorld.EtwStamp(10.5)), f.Time);
        Assert.Equal(new DateTimeOffset(JumpWorld.EtwStamp(11)), d.Time);
        Assert.Equal(3, m.ImplausibleCount);
        Assert.Single(problems);
    }

    // L1/L3/L4: the supervisor is given the history's clock: a stretch never runs backwards and the retry waits its interval whatever the wall does
    private sealed class Host : ISessionHost
    {
        public long Lost; public string? Ended; public int Restarts;
        public long? ReadEventsLost() => Lost;
        public string? ReaderEndedWhy() => Ended;
        public void Teardown() { }
        public void Restart() { Restarts++; Ended = null; }
    }

    [Theory]
    [InlineData(-3.4)] [InlineData(3.4)] [InlineData(-300.0)] [InlineData(300.0)]
    public void B51_L1_a_lost_stretch_does_not_run_backwards_when_the_wall_clock_jumps(double jump)
    {
        var w = new JumpWorld(); w.Now = 1; w.SetJump(1.5, jump);
        var host = new Host(); var lost = new List<LostInterval>();
        var sup = new SessionSupervisor(host, lost.Add, _ => { }, w.Clock.FrameNow);
        w.Now = 1.2; sup.Tick(w.Clock.FrameNow);
        w.Now = 1.6; host.Lost = 5; sup.Tick(w.Clock.FrameNow);   // the wall jumped between the two ticks
        var l = Assert.Single(lost);
        Assert.True(l.From <= l.To, l.From + " .. " + l.To);
        Assert.Equal(w.FrameAt(1.2) - SessionSupervisor.Margin, l.From);
        Assert.Equal(w.FrameAt(1.6) + SessionSupervisor.Margin, l.To);
    }

    [Theory]
    [InlineData(-300.0)] [InlineData(300.0)] [InlineData(7200.0)]
    public void B51_L3_L4_the_retry_waits_its_interval_on_the_history_clock_whatever_the_wall_does(double jump)
    {
        var w = new JumpWorld(); w.Now = 1;
        var host = new Host(); var lost = new List<LostInterval>();
        var sup = new SessionSupervisor(host, lost.Add, _ => { }, w.Clock.FrameNow);
        host.Ended = "reader ended (test)";
        w.Now = 2; sup.Tick(w.Clock.FrameNow);       // goes down; retry due at 2 + RetryInterval
        w.SetJump(2.5, jump);
        w.Now = 3; sup.Tick(w.Clock.FrameNow);       // 1 s later: not yet
        Assert.Equal(0, host.Restarts);
        w.Now = 2 + SessionSupervisor.RetryInterval.TotalSeconds + 0.1; sup.Tick(w.Clock.FrameNow);
        Assert.Equal(1, host.Restarts);
        Assert.All(lost, l => Assert.True(l.From <= l.To));
    }

    [Fact]
    public void B51_S2_events_across_a_session_made_again_stay_in_one_order()
    {
        var w = new JumpWorld(); w.SetJump(5, -3.4);
        var times = new[] { 1.0, 4.9, 5.1, 9.0 }.Select(t => w.Clock.FrameOf(JumpWorld.Qpc(t))).ToList();
        Assert.Equal(times.OrderBy(x => x).ToList(), times);   // the clock has one anchor: straight
    }
}

public class B51ProcessTableFrameTests
{
    private static ProcessBirth Born(int pid, int parent, JumpWorld w, double t, bool frame = true)
        => new(new ProcessIdentity(pid, w.OsStart(t)), parent, "x.exe", null, null, frame ? w.FrameAt(t) : null);

    // D1/D2/D5: parent before the jump, child after: the child's OS start is off by the jump (before or after its parent's), the lives are ordered by the frame
    [Theory]
    [InlineData(-3.4)] [InlineData(3.4)] [InlineData(-300.0)] [InlineData(300.0)] [InlineData(7200.0)]
    public void B51_D5_a_parent_born_before_the_jump_is_the_parent_of_a_child_born_after_it(double jump)
    {
        var w = new JumpWorld(); w.SetJump(11, jump);
        var t = new ProcessTable();
        t.Add(Born(100, 1, w, 10)); t.Add(Born(200, 100, w, 12));
        var child = t.ByPid(200).Single();
        var parent = t.ParentOf(child);
        Assert.NotNull(parent);
        Assert.Equal(100, parent!.Pid);
        Assert.Contains(child, t.LiveChildren()[parent.Identity]);
        Assert.Equal(new[] { 100 }, t.Ancestors(child).Select(p => p.Pid).ToArray());
    }

    // D1/D2 (plan 5-3): the child began BEFORE the jump (10.5, the jump at 11), the relay (the parent) ended AFTER it (12.1): the end is on the events' clock, the child's OS start is on the old wall
    [Theory]
    [InlineData(-3.4)] [InlineData(3.4)] [InlineData(300.0)] [InlineData(-300.0)]
    public void B51_D1_D2_an_ended_relay_is_found_above_a_child_born_before_the_jump_and_ended_after_it(double jump)
    {
        var w = new JumpWorld(); w.SetJump(11, jump);
        var t = new ProcessTable();
        t.Add(Born(100, 1, w, 10)); t.Add(Born(200, 100, w, 10.5));
        t.End(new ProcessDeath(100, null, w.FrameAt(12.1), OnClock: true));
        var child = t.ByPid(200).Single();
        Assert.Equal(100, t.ParentOf(child)!.Pid);
        Assert.Contains(child, t.Children().Single().Value);
    }

    // D3/D4: a PID reused after the jump: old and new are told apart by the order of their frames
    [Theory]
    [InlineData(-300.0)] [InlineData(-3.4)] [InlineData(3.4)] [InlineData(300.0)]
    public void B51_D3_D4_a_pid_reused_after_the_jump_is_a_later_life_whatever_the_os_start_says(double jump)
    {
        var w = new JumpWorld(); w.SetJump(12, jump);
        var t = new ProcessTable();
        t.Add(Born(300, 1, w, 10));
        t.End(new ProcessDeath(300, null, w.FrameAt(11.5), OnClock: true));
        t.Add(Born(300, 1, w, 13));   // reused after the jump
        var at11 = t.AliveAt(300, w.FrameAt(11));
        var at14 = t.AliveAt(300, w.FrameAt(14));
        Assert.Equal(w.OsStart(10), Assert.Single(at11).Start);
        Assert.Equal(w.OsStart(13), Assert.Single(at14).Start);
        Assert.Equal(w.OsStart(13), Assert.Single(t.Alive()).Start);
        Assert.Equal(new[] { 10.0, 13.0 }.Select(x => w.FrameAt(x).UtcDateTime.ToFileTimeUtc()).ToArray(), t.ByPid(300).Select(r => r.LifeStart).ToArray());
    }

    // B3: +5 min: a process born after the jump is alive at a moment of the events' clock (its OS start is 5 minutes ahead of it)
    [Fact]
    public void B51_B3_a_process_born_after_a_five_minute_jump_is_alive_at_the_moment_of_its_requests()
    {
        var w = new JumpWorld(); w.SetJump(5, 300);
        var t = new ProcessTable();
        t.Add(Born(400, 1, w, 10));
        Assert.Single(t.AliveAt(400, w.FrameAt(10.5)));
    }

    // a record told with no frame (a rundown row, the old tests) is ordered by its OS start as before
    [Fact]
    public void B51_B6_a_record_with_no_frame_is_ordered_by_its_os_start()
    {
        var w = new JumpWorld();
        var t = new ProcessTable();
        t.Add(Born(500, 1, w, 10, frame: false)); t.Add(Born(500, 1, w, 5, frame: false));
        Assert.Equal(new[] { w.OsStart(5), w.OsStart(10) }, t.ByPid(500).Select(r => r.LifeStart).ToArray());
        Assert.Single(t.AliveAt(500, w.Wall(6)), r => r.Start == w.OsStart(5));
    }

    // the same process told twice (the start event with a frame after the rundown row without): the frame is kept
    [Fact]
    public void B51_the_frame_of_a_birth_is_kept_when_the_same_process_is_told_again_without_one()
    {
        var w = new JumpWorld();
        var t = new ProcessTable();
        t.Add(Born(600, 1, w, 10)); t.Add(Born(600, 1, w, 10, frame: false));
        Assert.Equal(w.FrameAt(10).UtcDateTime.ToFileTimeUtc(), t.ByPid(600).Single().LifeStart);
        var t2 = new ProcessTable();
        t2.Add(Born(601, 1, w, 10, frame: false)); t2.Add(Born(601, 1, w, 10));
        Assert.Equal(w.FrameAt(10).UtcDateTime.ToFileTimeUtc(), t2.ByPid(601).Single().LifeStart);
    }

    // D6: a relay that ended a moment ago on the events' clock is not pruned although the wall clock is two hours ahead of it
    [Fact]
    public void B51_D6_a_relay_that_just_ended_is_kept_when_the_wall_clock_is_far_ahead_of_the_events()
    {
        var wall = DateTimeOffset.UtcNow;
        var frame0 = wall - TimeSpan.FromHours(2);   // the events' clock is 2 h behind the wall (the wall jumped ahead)
        var t = new ProcessTable();
        var relay = new ProcessIdentity(700, frame0.UtcDateTime.ToFileTimeUtc());
        t.Add(new ProcessBirth(relay, 1, "x.exe", null, null, frame0));
        t.End(new ProcessDeath(700, null, frame0 + TimeSpan.FromSeconds(1), OnClock: true));
        for (int i = 0; i < 4200; i++)   // enough births to run the prune
            t.Add(new ProcessBirth(new ProcessIdentity(1000 + i, frame0.UtcDateTime.ToFileTimeUtc() + (i + 1) * 10_000L), 1, "f.exe", null, null, frame0 + TimeSpan.FromSeconds(2) + TimeSpan.FromMilliseconds(i)));
        Assert.NotNull(t.Find(relay));
    }

    // X0 for the prune: with no frame anywhere the wall clock measures the retention as before
    [Fact]
    public void B51_X0_with_no_frame_the_wall_clock_prunes_as_before()
    {
        var wall = DateTimeOffset.UtcNow;
        var t = new ProcessTable();
        var old = new ProcessIdentity(800, (wall - TimeSpan.FromHours(2)).UtcDateTime.ToFileTimeUtc());
        t.Add(new ProcessBirth(old, 1, "x.exe", null, null));
        t.End(new ProcessDeath(800, null, wall - TimeSpan.FromHours(1)));
        for (int i = 0; i < 4200; i++)
            t.Add(new ProcessBirth(new ProcessIdentity(1000 + i, wall.UtcDateTime.ToFileTimeUtc() + i), 1, "f.exe", null, null));
        Assert.Null(t.Find(old));
    }
}
