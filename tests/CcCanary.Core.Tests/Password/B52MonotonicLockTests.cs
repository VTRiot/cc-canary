using CcCanary.Core.Password;

namespace CcCanary.Core.Tests.Password;

/// <summary>B52: the wait after too many wrong tries is measured on a clock that only moves forward, so a wall clock set back or forward does not make it longer or end it.</summary>
public class B52MonotonicLockTests
{
    [Theory]
    [InlineData(59, true)]
    [InlineData(61, false)]
    public void B52_the_wait_follows_the_elapsed_time_only(int after, bool locked)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ccc_b52_" + Guid.NewGuid().ToString("N"));
        try
        {
            var elapsed = TimeSpan.Zero;
            var p = new PasswordStore(Path.Combine(dir, "pw.json"), iterations: 1000, elapsed: () => elapsed);
            Assert.Equal(PasswordSetResult.Set, p.Set("right-one-123"));
            for (int i = 0; i < PasswordStore.MaxWrongInARow; i++) p.Verify("wrong");
            elapsed = TimeSpan.FromSeconds(after);
            Assert.Equal(locked ? PasswordCheck.Locked : PasswordCheck.Ok, p.Verify("right-one-123").Check);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // the wait starts when the 5th wrong try is known. The clock moves 1 s at each reading only during the 5th call (as if the slow hash took 1 s); 59 s after the 5th wrong try was known, a try is still refused
    [Fact]
    public void B52_the_wait_starts_after_the_fifth_wrong_try_is_known()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ccc_b52_" + Guid.NewGuid().ToString("N"));
        try
        {
            var t = TimeSpan.Zero; bool tick = false;
            var p = new PasswordStore(Path.Combine(dir, "pw.json"), iterations: 1000, elapsed: () => { if (tick) t += TimeSpan.FromSeconds(1); return t; });
            Assert.Equal(PasswordSetResult.Set, p.Set("right-one-123"));
            for (int i = 0; i < PasswordStore.MaxWrongInARow - 1; i++) p.Verify("wrong");
            tick = true; p.Verify("wrong"); tick = false;   // the 5th: read at entry (t=1) and when the wait starts (t=2)
            t = TimeSpan.FromSeconds(2 + PasswordStore.LockSeconds - 1);
            Assert.Equal(PasswordCheck.Locked, p.Verify("right-one-123").Check);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    // the service's default (no clock given) takes the path that measures the wait on Stopwatch (which clock is chosen is seen in the constructor; this test only checks that this path locks and tells a wait inside the 60 s)
    [Fact]
    public void B52_the_default_clock_keeps_the_lock_right_after_it_began()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ccc_b52_" + Guid.NewGuid().ToString("N"));
        try
        {
            var p = new PasswordStore(Path.Combine(dir, "pw.json"), iterations: 1000);
            Assert.Equal(PasswordSetResult.Set, p.Set("right-one-123"));
            for (int i = 0; i < PasswordStore.MaxWrongInARow; i++) p.Verify("wrong");
            var v = p.Verify("right-one-123");
            Assert.Equal(PasswordCheck.Locked, v.Check);
            Assert.InRange(v.WaitSeconds, 1, PasswordStore.LockSeconds);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
