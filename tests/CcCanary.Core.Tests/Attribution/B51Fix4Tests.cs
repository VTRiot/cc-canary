using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>
/// B51 fix 4: a birth told after the wall clock may have jumped (between its QPC and now) is never given the OS's identity: the gap to the OS's start time is then not the birth interval,
/// and a successor of the PID born before a jump can come inside the tolerance. Without a jump the gap is the real interval (only a PID reused inside the tolerance passes: B53).
/// </summary>
public class B51Fix4Tests
{
    private const int Pid = 4242;

    private static (ProcessIdentity Id, int Mismatch, bool Unconfirmed) Tell(JumpWorld w, double tBirth, ProcessIdentity? os, double tTold)
    {
        var m = new EtwEventMapper(w.Clock, p => p == Pid ? os : null);
        w.Now = tTold;
        var b = m.Birth(Pid, 1, "x.exe", null, JumpWorld.EtwStamp(tBirth), JumpWorld.Qpc(tBirth), false)!;
        return (b.Identity, m.MismatchCount, b.Unconfirmed);
    }

    // A born at 1.0 and gone; B (same PID) born at 1.32, BEFORE a jump of +300 ms at 1.33; A's birth told at 1.4. Converted, A's birth is 1.30 and B's OS start 1.32: 20 ms apart, but they are two processes
    [Fact]
    public void B51F4_a_successor_born_before_a_forward_jump_is_not_taken_for_a_birth_told_after_it()
    {
        var w = new JumpWorld(); w.SetJump(1.33, 0.3);
        var b = new ProcessIdentity(Pid, w.OsStart(1.32));
        var (id, n, u) = Tell(w, 1.0, b, 1.4);
        Assert.NotEqual(b, id);
        Assert.True(u);
        Assert.Equal(1, n);
    }

    // a jump inside the tolerance (20 ms) between the birth and its arrival: the same process is still taken (the old B4a)
    [Fact]
    public void B51F4_a_jump_inside_the_tolerance_still_takes_the_same_process()
    {
        var w = new JumpWorld(); w.SetJump(1.1, 0.02);
        var a = new ProcessIdentity(Pid, w.OsStart(1.0));
        var (id, n, u) = Tell(w, 1.0, a, 1.4);
        Assert.Equal(a, id);
        Assert.False(u);
        Assert.Equal(0, n);
    }

    // the jump came BEFORE the birth and a sample after it was kept (the real source samples every 200 ms): the birth told later is the process the OS has
    [Fact]
    public void B51F4_a_birth_after_a_sampled_jump_takes_the_os_identity()
    {
        var w = new JumpWorld(); w.SetJump(1.0, 3.4);
        w.Now = 1.05; w.Clock.Sample();
        var a = new ProcessIdentity(Pid, w.OsStart(1.3));
        var (id, n, u) = Tell(w, 1.3, a, 1.6);
        Assert.Equal(a, id);
        Assert.Equal(0, n);
    }

    // two jumps that cancel (-300 ms at 1.30, +300 ms at 1.36) between the birth (1.0) and its arrival (1.4), with a sample kept between them: B born at 1.32 in the jumped stretch has an OS start 20 ms from the converted birth
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void B51F4_two_jumps_that_cancel_are_caught_when_a_sample_lies_between_them(bool sampled)
    {
        var w = new JumpWorld(); w.SetJump(1.30, -0.3); w.AddJump(1.36, 0.3);
        if (sampled) { w.Now = 1.33; w.Clock.Sample(); }
        var b = new ProcessIdentity(Pid, w.OsStart(1.32));
        var (id, _, u) = Tell(w, 1.0, b, 1.4);
        // without a sample in the jumped stretch the samples cannot see it (one spacing of the real source is 200 ms: S9 covers two jumps inside one)
        Assert.Equal(!sampled, id == b);
        Assert.Equal(sampled, u);
    }

    // a birth older than every kept sample: whether the clock jumped since cannot be told, so the OS's reading is not taken (safe side), although nothing jumped
    [Fact]
    public void B51F4_a_birth_older_than_the_samples_is_not_given_the_os_identity()
    {
        var w = new JumpWorld();
        for (int i = 1; i <= 1100; i++) { w.Now = 1.0 + i * 0.2; w.Clock.Sample(); }
        var a = new ProcessIdentity(Pid, w.OsStart(1.0));
        var (id, n, u) = Tell(w, 1.0, a, w.Now + 0.1);
        // the made-up pair happens to equal the OS's (nothing jumped), but it is not confirmed: never frozen
        Assert.True(u);
        Assert.Equal(1, n);
    }
}
