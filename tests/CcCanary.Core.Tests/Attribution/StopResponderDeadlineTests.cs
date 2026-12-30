using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Settings;

namespace CcCanary.Core.Tests.Attribution;

// The deadline (how long a ring waits for the record to catch up before it gives up) comes from the settings in force, not from a fixed number.
// The waiting is run on a fake clock: "waiting 10 ms" advances the clock and nothing sleeps, so the tests are exact and put no load on the machine.
// The process named in the record does not exist, so nothing is ever frozen here.
public class StopResponderDeadlineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const int GhostPid = 4_000_000;

    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private sealed class Rig
    {
        public readonly AttributionBook Book = new();
        public readonly StopResponder Responder;
        public long Now;
        public long? RecordArrivesAt;      // fake time at which the request reaches the record (null: never)
        public Action<long>? OnSleep;
        private bool _arrived;

        public Rig(AttributionSettings settings)
        {
            Book.Settings = settings;
            Book.Add(new ProcessBirth(new ProcessIdentity(GhostPid, T0.AddMinutes(-1).UtcDateTime.ToFileTimeUtc()), 1, "ghost.exe", null, null));
            Responder = new StopResponder(Book, Policy(), killOnClose: true, imagePathOf: _ => null, elapsedMs: () => Now, sleepMs: ms =>
            {
                Now += ms;
                OnSleep?.Invoke(Now);
                if (!_arrived && RecordArrivesAt is long at && Now >= at)
                {
                    _arrived = true;
                    Book.Add(new FileOpen(GhostPid, null, Decoy, T0.AddMilliseconds(50), FileOpKind.Create));   // inside the default 100 ms after the ring
                }
            });
        }

        public StopOutcome Ring(TimeSpan? wait = null) { Now = 0; _arrived = false; return Responder.Respond(Decoy, T0, null, wait); }
    }

    [Fact]
    public void The_default_deadline_is_three_seconds_and_no_fixed_1_5_seconds_is_left()
    {
        var rig = new Rig(AttributionSettings.Default);
        var o = rig.Ring();
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Equal(3000, rig.Now);        // it waited the whole default deadline, not 1500
    }

    [Theory]
    [InlineData(500)]       // the shortest deadline
    [InlineData(1500)]
    [InlineData(10000)]     // the longest deadline
    public void A_ring_with_no_record_gives_up_after_exactly_the_deadline_in_the_settings(int deadline)
    {
        var rig = new Rig(new AttributionSettings(2000, 100, deadline));
        var o = rig.Ring();
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Empty(o.Parties);
        Assert.Equal(deadline, rig.Now);
    }

    [Fact]
    public void A_record_that_arrives_after_a_short_deadline_is_missed_and_one_that_arrives_before_a_long_one_is_used()
    {
        var shortRig = new Rig(new AttributionSettings(2000, 100, 500)) { RecordArrivesAt = 800 };
        Assert.Equal(AttributionKind.Unknown, shortRig.Ring().Kind);        // 0.8 s is after the 0.5 s deadline
        Assert.Equal(500, shortRig.Now);

        var longRig = new Rig(new AttributionSettings(2000, 100, 3000)) { RecordArrivesAt = 800 };
        var o = longRig.Ring();
        Assert.Equal(AttributionKind.Unique, o.Kind);                       // the same arrival is inside the 3 s deadline
        Assert.Equal(800, longRig.Now);                                     // and it does not wait longer than needed
        Assert.Equal(GhostPid, Assert.Single(o.Parties).Pid);               // the party is listed (it is not frozen: it never existed)

        var edge = new Rig(new AttributionSettings(2000, 100, 800)) { RecordArrivesAt = 800 };
        Assert.Equal(AttributionKind.Unique, edge.Ring().Kind);             // arrives in the last step: it is looked at once more before giving up
        var over = new Rig(new AttributionSettings(2000, 100, 800)) { RecordArrivesAt = 810 };
        Assert.Equal(AttributionKind.Unknown, over.Ring().Kind);            // arrives one step later: too late
        Assert.Equal(800, over.Now);
    }

    [Fact]
    public void A_changed_deadline_applies_from_the_next_ring_and_never_in_the_middle_of_one()
    {
        var rig = new Rig(new AttributionSettings(2000, 100, 500));
        rig.Ring();
        Assert.Equal(500, rig.Now);
        rig.Book.Settings = new AttributionSettings(2000, 100, 1500);       // what the service does when the person changes it
        rig.Ring();
        Assert.Equal(1500, rig.Now);
        rig.OnSleep = now => { if (now == 100) rig.Book.Settings = new AttributionSettings(2000, 100, 10000); };   // changed while a ring is waiting
        rig.Ring();
        Assert.Equal(1500, rig.Now);                                        // this ring keeps the value it started with
        rig.OnSleep = null;
        rig.Ring();
        Assert.Equal(10000, rig.Now);                                       // the next one uses the new value
    }

    [Fact]
    public void An_explicit_wait_still_overrides_the_settings_for_tests_that_need_it()
    {
        var rig = new Rig(new AttributionSettings(2000, 100, 10000));
        rig.Ring(TimeSpan.FromMilliseconds(200));
        Assert.Equal(200, rig.Now);
    }

    [Fact]
    public void A_hole_in_the_history_is_answered_at_once_whether_or_not_a_record_was_seen()
    {
        // events were lost around the ring: waiting does not bring them back, so the answer comes without using the deadline, and nobody is named
        var withRecord = new Rig(new AttributionSettings(2000, 100, 10000));
        withRecord.Book.Add(new FileOpen(GhostPid, null, Decoy, T0.AddMilliseconds(50), FileOpKind.Create));   // one request is seen: without the hole it would be "unique"
        withRecord.Book.AddLoss(new LostInterval(T0.AddMilliseconds(-20), T0.AddMilliseconds(20)));
        var o = withRecord.Ring();
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Empty(o.Parties);
        Assert.Equal(0, withRecord.Now);

        var noRecord = new Rig(new AttributionSettings(2000, 100, 10000));
        noRecord.Book.AddLoss(new LostInterval(T0.AddMilliseconds(-20), T0.AddMilliseconds(20)));
        var o2 = noRecord.Ring();
        Assert.Equal(AttributionKind.Unknown, o2.Kind);
        Assert.Empty(o2.Parties);
        Assert.Equal(0, noRecord.Now);

        // a hole far from the window changes nothing: no record still waits the whole deadline
        var far = new Rig(new AttributionSettings(2000, 100, 1500));
        far.Book.AddLoss(new LostInterval(T0.AddMinutes(-10), T0.AddMinutes(-9)));
        Assert.Equal(AttributionKind.Unknown, far.Ring().Kind);
        Assert.Equal(1500, far.Now);
    }

    [Fact]
    public void An_inconsistent_record_does_not_wait_at_all()
    {
        var rig = new Rig(new AttributionSettings(2000, 100, 10000));
        rig.Book.Add(new FileOpen(GhostPid, T0.AddMinutes(-9).UtcDateTime.ToFileTimeUtc(), Decoy, T0.AddMilliseconds(10), FileOpKind.Create));   // names a start time that disagrees with the record
        var o = rig.Ring();
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        Assert.Equal(0, rig.Now);
    }
}
