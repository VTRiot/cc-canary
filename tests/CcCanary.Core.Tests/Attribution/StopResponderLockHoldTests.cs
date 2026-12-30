using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Settings;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// The lock of a ring is let go after the freeze call and before the freeze is looked at; its upper bound is the deadline read at the start of the answer + 1 s.
// The OS view and the clock are fake (nothing runs hot, nothing really waits); real children are only kept alive so that PID and start time are real.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderLockHoldTests
{
    private static readonly ThreadSnap Stopped = new(System.Diagnostics.ThreadState.Wait, ThreadWaitReason.Suspended);
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const int GhostPid = 4_000_000;
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private static FreezeExclusionPolicy Policy()
        => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private sealed class Log
    {
        public readonly List<string> Events = new();
        public readonly List<TimeSpan> Limits = new();
        public long Now;
        public bool FreezeCallAccepted = true;
        public void Install(FreezeJob j)
        {
            j.ElapsedMsHook = () => Now;
            j.SleepMsHook = ms => Now += ms;
            j.SetFrozenHook = _ => { lock (Events) Events.Add("call"); return FreezeCallAccepted; };
            j.SnapshotHook = () => { lock (Events) Events.Add("confirm"); return new[] { new ProcSnap(Pid, ProcView.Threads, new[] { Stopped }) }; };
        }
        public int Pid;
        public Action? OnRelease;
        public RingHold Hold => new(d => Limits.Add(d), () => { lock (Events) Events.Add("release"); OnRelease?.Invoke(); });
    }

    private static (StopOutcome Outcome, Log L) RespondToOneChild(AttributionSettings settings, TimeSpan? wait, Action<Log>? setup = null)
    {
        using var kids = new SleepyChildren();
        var c = kids.Start();
        var id = kids.IdentityOf(c);
        var book = new AttributionBook { Settings = settings };
        book.Add(new ProcessBirth(id, 1, "powershell.exe", TestProcessImage.PathOf(c), null));
        book.Add(new FileOpen(id.Pid, id.StartFileTime, Decoy, T0, FileOpKind.Delete));
        var log = new Log { Pid = id.Pid };
        setup?.Invoke(log);
        using var responder = new StopResponder(book, Policy(), killOnClose: true) { JobSetup = log.Install };
        var o = responder.Respond(Decoy, T0, null, wait, log.Hold);
        Assert.Equal(AttributionKind.Unique, o.Kind);
        return (o, log);
    }

    // time order for a decided culprit: (record found) -> freeze call -> lock let go -> freeze looked at
    [Fact]
    public void The_lock_is_let_go_after_the_freeze_call_and_before_the_freeze_is_looked_at()
    {
        var (o, log) = RespondToOneChild(AttributionSettings.Default, null);
        Assert.Equal("call", log.Events[0]);
        Assert.Equal("release", log.Events[1]);
        Assert.Equal("confirm", log.Events[2]);
        Assert.Equal(1, log.Events.Count(e => e == "release"));
        Assert.True(Assert.Single(o.Parties).Frozen);
    }

    [Theory]
    [InlineData(500, 1500)]
    [InlineData(3000, 4000)]
    [InlineData(5000, 6000)]
    [InlineData(10000, 11000)]
    public void The_upper_bound_given_to_the_lock_is_the_deadline_in_the_settings_plus_one_second(int deadline, int expectedMs)
    {
        var (_, log) = RespondToOneChild(new AttributionSettings(2000, 100, deadline), null);
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), Assert.Single(log.Limits));
    }

    [Fact]
    public void An_explicit_wait_is_the_deadline_the_bound_follows()
    {
        var (_, log) = RespondToOneChild(new AttributionSettings(2000, 100, 10000), TimeSpan.FromMilliseconds(200));
        Assert.Equal(TimeSpan.FromMilliseconds(1200), Assert.Single(log.Limits));
    }

    [Fact]
    public void A_refused_freeze_call_does_not_let_the_lock_go_it_stays_to_its_upper_bound()
    {
        var (_, log) = RespondToOneChild(AttributionSettings.Default, null, l => l.FreezeCallAccepted = false);
        Assert.DoesNotContain("release", log.Events);
        Assert.Contains("call", log.Events);
    }

    [Fact]
    public void Nobody_to_freeze_does_not_let_the_lock_go_but_the_bound_is_still_given()
    {
        var book = new AttributionBook { Settings = new AttributionSettings(2000, 100, 5000) };   // nothing on record, no registered agent: waits the deadline on a fake clock, freezes nobody
        long now = 0;
        var limits = new List<TimeSpan>(); int releases = 0;
        using var responder = new StopResponder(book, Policy(), killOnClose: true, elapsedMs: () => now, sleepMs: ms => now += ms);
        var o = responder.Respond(Decoy, T0, null, null, new RingHold(d => limits.Add(d), () => releases++));
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Empty(o.Parties);
        Assert.Equal(5000, now);
        Assert.Equal(0, releases);
        Assert.Equal(TimeSpan.FromMilliseconds(6000), Assert.Single(limits));
    }

    [Fact]
    public void A_changed_deadline_applies_from_the_next_answer_the_bound_keeps_the_value_the_answer_started_with()
    {
        var book = new AttributionBook { Settings = new AttributionSettings(2000, 100, 500) };
        long now = 0;
        var limits = new List<TimeSpan>();
        using var responder = new StopResponder(book, Policy(), killOnClose: true, elapsedMs: () => now, sleepMs: ms =>
        {
            now += ms;
            if (now == 100) book.Settings = new AttributionSettings(2000, 100, 10000);   // changed while the answer waits
        });
        var hold = new RingHold(d => limits.Add(d), () => { });
        responder.Respond(Decoy, T0, null, null, hold);
        Assert.Equal(500, now);
        responder.Respond(Decoy, T0, null, null, hold);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(11000) }, limits);
    }

    [Fact]
    public void A_lock_that_cannot_be_let_go_does_not_stop_the_freeze_from_being_looked_at_and_is_reported()
    {
        var (o, log) = RespondToOneChild(AttributionSettings.Default, null, l => l.OnRelease = () => throw new InvalidOperationException("boom"));
        Assert.Equal(new[] { "call", "release", "confirm" }, log.Events.Take(3));
        Assert.True(Assert.Single(o.Parties).Frozen);
        Assert.Contains("boom", o.Error);
    }
}
