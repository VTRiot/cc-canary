using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>B51 fix 5: the samples are judged by their whole span, the wall clock and the QPC are read as a tight pair, every event is a sample, and an unreadable OS does not hide a jump.</summary>
public class B51Fix5Tests
{
    private const int Pid = 4242;

    private static ProcessBirth Tell(JumpWorld w, EtwEventMapper m, double tBirth, double tTold)
    {
        w.Now = tTold;
        return m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(tBirth), JumpWorld.Qpc(tBirth), false)!;
    }

    // the offset goes 0 -> -40 ms -> +40 ms between the birth (1.0) and its arrival (1.3), a sample in the -40 ms stretch. B born there (frame 1.08) has an OS start equal to the birth converted at the arrival:
    // each sample is 40 ms from the base, but the span is 80 ms
    [Fact]
    public void B51F5_two_moves_each_inside_the_tolerance_but_spanning_more_are_caught()
    {
        var w = new JumpWorld(); w.SetJump(1.05, -0.04); w.AddJump(1.2, 0.08);
        w.Now = 1.07; w.Clock.Sample();
        var b = new ProcessIdentity(Pid, w.OsStart(1.08));
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? b : null);
        var birth = Tell(w, m, 1.0, 1.3);
        Assert.True(birth.Unconfirmed);   // the made-up pair here equals B's by construction: what keeps B from being frozen is the mark
    }

    // a jump at 1.0, an event of anything received at 1.01 (a sample), the culprit born at 1.05 and told at 1.1: the samples place the jump before the birth, so the culprit is the OS's process (frozen as usual)
    [Fact]
    public void B51F5_an_event_received_after_the_jump_is_a_sample_so_a_birth_after_it_is_confirmed()
    {
        var w = new JumpWorld(); w.SetJump(1.0, -3.4);
        var a = new ProcessIdentity(Pid, w.OsStart(1.05));
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? a : null);
        w.Now = 1.01; m.File(7, @"C:\x\y", JumpWorld.EtwStamp(1.01), JumpWorld.Qpc(1.01), FileOpKind.Write);
        var birth = Tell(w, m, 1.05, 1.1);
        Assert.False(birth.Unconfirmed);
        Assert.Equal(a, birth.Identity);
    }

    // the thread is held up for 60 ms between reading the wall clock and the QPC, once, while nothing jumped: the pair is read again (tight), so the same process is confirmed
    [Fact]
    public void B51F5_a_hold_up_between_the_wall_and_the_qpc_does_not_look_like_a_jump()
    {
        long freq = JumpWorld.Freq; long q = JumpWorld.Q0;
        var w0 = JumpWorld.W0;
        bool holdOnce = false;
        DateTimeOffset Wall() { var w = w0 + TimeSpan.FromTicks((q - JumpWorld.Q0) * TimeSpan.TicksPerSecond / freq); if (holdOnce) { holdOnce = false; q += freq * 60 / 1000; } return w; }
        var clock = new AttributionClock(() => q, freq, Wall);
        q += freq;   // 1 s
        long birthQ = q;
        var os = new ProcessIdentity(Pid, (w0 + TimeSpan.FromSeconds(1)).UtcDateTime.ToFileTimeUtc());
        var m = new EtwEventMapper(clock, p => p == Pid ? os : null);
        q += freq / 10;   // told 100 ms later
        holdOnce = true;
        var birth = m.Birth(Pid, 1, "x.exe", null, DateTime.UtcNow, birthQ, false)!;
        Assert.False(birth.Unconfirmed);
        Assert.Equal(os, birth.Identity);
    }

    // the OS cannot read the PID and the samples saw a jump between the birth and its arrival: unconfirmed and counted; with no jump, an unreadable PID is not (as before)
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void B51F5_an_unreadable_pid_does_not_hide_a_jump(bool jumped)
    {
        var w = new JumpWorld(); if (jumped) w.SetJump(1.1, 3.4);
        var m = new EtwEventMapper(w.Clock, _ => null);
        var birth = Tell(w, m, 1.0, 1.4);
        Assert.Equal(jumped, birth.Unconfirmed);
        Assert.Equal(jumped ? 1 : 0, m.MismatchCount);
    }
}
