using CcCanary.Core.Attribution;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>The session watcher without ETW: the count of dropped events, the reader that ends, the new session, and giving up. Time is given by hand.</summary>
public class SessionSupervisorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    private sealed class Host : ISessionHost
    {
        public long? Lost = 0;
        public string? Ended;
        public int Teardowns, Restarts, FailRestarts;
        public long? ReadEventsLost() => Lost;
        public string? ReaderEndedWhy() => Ended;
        public void Teardown() => Teardowns++;
        public void Restart()
        {
            Restarts++;
            if (FailRestarts > 0) { FailRestarts--; throw new InvalidOperationException("no session (fake)"); }
            Ended = null; Lost = 0;
        }
    }

    private static (SessionSupervisor sup, Host host, List<LostInterval> lost, List<string> notes) Make()
    {
        var host = new Host(); var lost = new List<LostInterval>(); var notes = new List<string>();
        return (new SessionSupervisor(host, lost.Add, notes.Add, T0), host, lost, notes);
    }

    [Fact]
    public void No_new_drops_report_nothing()
    {
        var (s, h, lost, notes) = Make();
        s.Tick(T0.AddMilliseconds(200)); s.Tick(T0.AddMilliseconds(400));
        Assert.Empty(lost); Assert.Empty(notes);
    }

    [Fact]
    public void A_rise_in_the_count_reports_the_stretch_since_the_last_good_reading_widened_by_the_margin()
    {
        var (s, h, lost, notes) = Make();
        s.Tick(T0.AddMilliseconds(200));
        h.Lost = 7;
        s.Tick(T0.AddMilliseconds(400));
        var l = Assert.Single(lost);
        Assert.Equal(T0.AddMilliseconds(200) - SessionSupervisor.Margin, l.From);
        Assert.Equal(T0.AddMilliseconds(400) + SessionSupervisor.Margin, l.To);
        Assert.Single(notes);
    }

    [Fact]
    public void A_continuing_loss_is_reported_each_time_but_noted_once_and_a_quiet_poll_ends_it()
    {
        var (s, h, lost, notes) = Make();
        h.Lost = 5; s.Tick(T0.AddMilliseconds(200));
        h.Lost = 9; s.Tick(T0.AddMilliseconds(400));
        Assert.Equal(2, lost.Count); Assert.Single(notes);
        s.Tick(T0.AddMilliseconds(600));            // no rise
        Assert.Equal(2, lost.Count);
        h.Lost = 12; s.Tick(T0.AddMilliseconds(800));
        Assert.Equal(3, lost.Count); Assert.Equal(2, notes.Count);   // a new loss after a quiet poll is noted again
    }

    [Fact]
    public void A_count_that_cannot_be_read_is_noted_once_and_the_unread_stretch_is_reported_when_it_can()
    {
        var (s, h, lost, notes) = Make();
        s.Tick(T0.AddMilliseconds(200));
        h.Lost = null;
        s.Tick(T0.AddMilliseconds(400)); s.Tick(T0.AddMilliseconds(600));
        Assert.Single(notes); Assert.Empty(lost);
        h.Lost = 3; s.Tick(T0.AddMilliseconds(800));
        Assert.Equal(T0.AddMilliseconds(200) - SessionSupervisor.Margin, Assert.Single(lost).From);
    }

    [Fact]
    public void An_ended_reader_is_noted_the_stretch_is_lost_and_a_new_session_is_made_after_the_interval()
    {
        var (s, h, lost, notes) = Make();
        s.Tick(T0.AddMilliseconds(200));
        h.Ended = "boom";
        var down = T0.AddMilliseconds(400);
        s.Tick(down);
        Assert.Equal(1, h.Teardowns); Assert.Equal(0, h.Restarts);
        Assert.Contains(notes, n => n.Contains("boom"));
        Assert.Equal(T0.AddMilliseconds(200) - SessionSupervisor.Margin, lost[0].From);
        s.Tick(down + SessionSupervisor.RetryInterval - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, h.Restarts);                                     // too early
        var up = down + SessionSupervisor.RetryInterval;
        s.Tick(up);
        Assert.Equal(1, h.Restarts);
        Assert.Equal(up + SessionSupervisor.Margin, lost[^1].To);       // the stretch is lost until the new session runs (and a margin)
        Assert.Equal(lost[0].From, lost[^1].From);
        int n = lost.Count;
        s.Tick(up + TimeSpan.FromMilliseconds(200));
        Assert.Equal(n, lost.Count);                                     // running again, no drops: nothing new
        Assert.False(s.GaveUp);
    }

    [Fact]
    public void After_the_most_tries_in_a_row_it_gives_up_with_an_open_ended_loss_and_stops_trying()
    {
        var (s, h, lost, notes) = Make();
        h.Ended = "dead"; h.FailRestarts = 1000;
        var t = T0.AddMilliseconds(200);
        for (int i = 0; i < 40 && !s.GaveUp; i++) { s.Tick(t); t += TimeSpan.FromMilliseconds(500); }
        Assert.True(s.GaveUp);
        Assert.Equal(SessionSupervisor.MaxRestarts, h.Restarts);
        Assert.Equal(DateTimeOffset.MaxValue, lost[^1].To);
        int r = h.Restarts;
        s.Tick(t + TimeSpan.FromMinutes(5));
        Assert.Equal(r, h.Restarts);
        Assert.Contains(notes, x => x.Contains("gave up"));
    }

    [Fact]
    public void A_session_that_ran_healthy_before_it_ended_does_not_use_up_the_tries()
    {
        var (s, h, lost, notes) = Make();
        var t = T0;
        for (int round = 0; round < SessionSupervisor.MaxRestarts + 3; round++)
        {
            t += SessionSupervisor.HealthyAfter + TimeSpan.FromSeconds(1);
            s.Tick(t - TimeSpan.FromMilliseconds(200));
            h.Ended = "again";
            s.Tick(t);
            t += SessionSupervisor.RetryInterval; s.Tick(t);
            Assert.False(s.GaveUp);
        }
        Assert.Equal(SessionSupervisor.MaxRestarts + 3, h.Restarts);
    }

    [Fact]
    public void A_session_that_keeps_ending_at_once_does_use_them_up()
    {
        var (s, h, lost, notes) = Make();
        var t = T0;
        for (int round = 0; round < 20 && !s.GaveUp; round++)
        {
            t += TimeSpan.FromSeconds(1);
            h.Ended = "flapping"; s.Tick(t);
            t += SessionSupervisor.RetryInterval; s.Tick(t);
        }
        Assert.True(s.GaveUp);
    }
}
