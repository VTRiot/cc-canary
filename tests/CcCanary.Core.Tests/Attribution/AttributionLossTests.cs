using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>A hole in the record (events the OS dropped) must never be read as "one process" or "nobody". Window defaults: 2 s before, 100 ms after the ring.</summary>
public class AttributionLossTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private static long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();
    private static ProcessBirth Born(int pid, DateTimeOffset at) => new(new ProcessIdentity(pid, Ft(at)), 1, "x.exe", null, null);
    private static FileOpen Del(int pid, DateTimeOffset at) => new(pid, null, Decoy, at, FileOpKind.Delete);

    /// <summary>A's request is in the record; B's was lost (never added).</summary>
    private static AttributionBook OnlyA()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-30)));
        b.Add(Born(200, T0.AddSeconds(-30)));
        b.Add(Del(100, T0.AddMilliseconds(-5)));
        return b;
    }

    [Fact]
    public void Without_a_loss_mark_the_visible_request_alone_is_unique()
    {
        var r = OnlyA().Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(100, Assert.Single(r.Candidates).Pid);
    }

    [Fact]
    public void A_loss_inside_the_window_makes_it_unknown_with_its_own_reason()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddMilliseconds(-50), T0.AddMilliseconds(-20)));
        var r = b.Attribute(Decoy, T0);
        Assert.Equal(AttributionKind.Unknown, r.Kind);
        Assert.Equal(UnknownWhy.EventsLost, r.Why);
    }

    [Fact]
    public void A_loss_wholly_outside_the_window_changes_nothing()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddSeconds(-10), T0.AddSeconds(-5)));   // long before the window start (-2 s)
        b.AddLoss(new LostInterval(T0.AddSeconds(3), T0.AddSeconds(4)));      // after the window end (+100 ms)
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void A_loss_touching_the_window_edge_counts_and_one_just_outside_does_not()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddSeconds(-5), T0.AddSeconds(-2).AddMilliseconds(-1)));   // ends 1 ms before the window starts
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);
        b.AddLoss(new LostInterval(T0.AddSeconds(-5), T0.AddSeconds(-2)));                       // ends exactly at the window start
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
        var c = OnlyA();
        c.AddLoss(new LostInterval(T0.AddMilliseconds(100), T0.AddSeconds(1)));                   // starts exactly at the window end
        Assert.Equal(UnknownWhy.EventsLost, c.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void No_request_seen_and_a_loss_in_the_window_is_not_nobody()
    {
        var b = new AttributionBook();
        b.Add(Born(100, T0.AddSeconds(-30)));
        Assert.Equal(UnknownWhy.NoEvent, b.Attribute(Decoy, T0).Why);
        b.AddLoss(new LostInterval(T0.AddMilliseconds(-10), T0));
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void Several_candidates_stay_several_with_a_loss()
    {
        var b = OnlyA();
        b.Add(Del(200, T0.AddMilliseconds(-3)));
        b.AddLoss(new LostInterval(T0.AddMilliseconds(-50), T0));
        Assert.Equal(AttributionKind.Multiple, b.Attribute(Decoy, T0).Kind);
    }

    [Fact]
    public void A_loss_with_no_end_covers_every_later_ring()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddSeconds(-60), DateTimeOffset.MaxValue));
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
        b.AddLoss(new LostInterval(T0.AddMinutes(10), T0.AddMinutes(10).AddSeconds(1)));   // a newer stretch does not drop the open one
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void An_open_ended_loss_added_later_does_not_drop_a_finite_one_still_in_its_time()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddMilliseconds(-50), T0));
        b.AddLoss(new LostInterval(T0.AddHours(1), DateTimeOffset.MaxValue));
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
    }

    [Fact]
    public void Stretches_older_than_the_retention_are_dropped_as_the_requests_are()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddMilliseconds(-50), T0));
        b.AddLoss(new LostInterval(T0.AddMinutes(5), T0.AddMinutes(5).AddSeconds(1)));
        Assert.Equal(AttributionKind.Unique, b.Attribute(Decoy, T0).Kind);   // the first is more than EventRetention older than the newest
    }

    [Fact]
    public void Overlapping_stretches_are_joined_and_the_joined_one_still_counts()
    {
        var b = OnlyA();
        b.AddLoss(new LostInterval(T0.AddSeconds(-5), T0.AddSeconds(-3)));
        b.AddLoss(new LostInterval(T0.AddSeconds(-3.5), T0.AddMilliseconds(-1)));
        Assert.Equal(UnknownWhy.EventsLost, b.Attribute(Decoy, T0).Why);
    }
}
