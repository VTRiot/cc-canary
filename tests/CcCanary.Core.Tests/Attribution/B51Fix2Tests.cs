using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;

namespace CcCanary.Core.Tests.Attribution;

/// <summary>B51 fix 2: the retention's "now" moves only by a frame the table KEPT.</summary>
public class B51Fix2Tests
{
    private static long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();

    // A relay ended a second after f0 on the events' clock; a session made again sends a rundown row for a process whose start event already gave the exact frame.
    // The row's frame is off by a jump of the wall clock (here far ahead). keepsStartFrame = the process already had the start event's frame (the row's frame is thrown away and must not move "now");
    // otherwise the row's frame is the one the table takes (the only frame there is) and "now" moves with it, so the relay is cut.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void B51F2_a_rundown_frame_moves_the_retention_now_only_when_it_is_kept(bool keepsStartFrame)
    {
        var f0 = DateTimeOffset.UtcNow - TimeSpan.FromHours(2);
        var t = new ProcessTable();
        var relay = new ProcessIdentity(700, Ft(f0));
        t.Add(new ProcessBirth(relay, 1, "relay.exe", null, null, f0));
        t.End(new ProcessDeath(700, null, f0 + TimeSpan.FromSeconds(1), OnClock: true));
        var known = new ProcessIdentity(800, Ft(f0));
        t.Add(new ProcessBirth(known, 1, "known.exe", null, null, keepsStartFrame ? f0 : null));
        t.Add(new ProcessBirth(known, 1, "known.exe", null, null, f0 + ProcessTable.Retention + TimeSpan.FromMinutes(5), Rundown: true));
        for (int i = 0; i < 4200; i++)
            t.Add(new ProcessBirth(new ProcessIdentity(1000 + i, Ft(f0 + TimeSpan.FromSeconds(2))), 1, "x.exe", null, null, f0 + TimeSpan.FromSeconds(2)));
        Assert.Equal(keepsStartFrame, t.Find(relay) is not null);
    }
}
