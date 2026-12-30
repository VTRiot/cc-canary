using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Settings;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// Fixes of review round 1: [7] a process that ended is not "frozen", [10] one answer reads the three attribution values once.
// All on a fake OS view and a fake clock: nothing runs hot, nothing really waits. Real children are only kept alive (sleepy cmd) so that PID and start time are real.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderRound1Tests
{
    private static readonly ThreadSnap Stopped = new(System.Diagnostics.ThreadState.Wait, ThreadWaitReason.Suspended);
    private static readonly ThreadSnap Running = new(System.Diagnostics.ThreadState.Running, default);
    private static ProcSnap Proc(int pid, params ThreadSnap[] ts) => new(pid, ProcView.Threads, ts);
    private static ProcSnap Of(int pid, ProcView v) => new(pid, v, Array.Empty<ThreadSnap>());

    private sealed class Fake
    {
        public long Now;
        public Func<IReadOnlyList<ProcSnap>?> Snapshot = () => null;
        public void Install(FreezeJob j)
        {
            j.ElapsedMsHook = () => Now;
            j.SleepMsHook = ms => Now += ms;
            j.SnapshotHook = () => Snapshot();
        }
    }

    private static FreezeExclusionPolicy Policy()
        => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private const string Decoy = @"C:\guard\1000c000\a.dat";

    /// <summary>Two real children both named as the culprits (Multiple); the fake job view says what each looks like. Returns first, second.</summary>
    private static (StoppedParty First, StoppedParty Second) Respond(Func<int, int, IReadOnlyList<ProcSnap>?> view)
    {
        using var kids = new SleepyChildren();
        var c1 = kids.Start(); var c2 = kids.Start();
        var id1 = kids.IdentityOf(c1); var id2 = kids.IdentityOf(c2);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        foreach (var (id, c) in new[] { (id1, c1), (id2, c2) })
        {
            book.Add(new ProcessBirth(id, 1, "powershell.exe", TestProcessImage.PathOf(c), null));
            book.Add(new FileOpen(id.Pid, id.StartFileTime, Decoy, now, FileOpKind.Delete));
        }
        var fake = new Fake { Snapshot = () => view(id1.Pid, id2.Pid) };
        using var responder = new StopResponder(book, Policy(), killOnClose: true) { JobSetup = fake.Install };
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);
        Assert.Equal(AttributionKind.Multiple, o.Kind);
        return (o.Parties.Single(p => p.Pid == id1.Pid), o.Parties.Single(p => p.Pid == id2.Pid));
    }

    // [7] table: party 2 as the last look saw it (party 1 is always seen stopped) x the job as a whole.
    //   second = stopped      -> Frozen (its own threads were seen stopped)
    //   second = running      -> not frozen, "thread still running" note, the job is not confirmed
    //   second = gone         -> job confirmed (the gone one is skipped) but THIS party is not frozen: "ended before the freeze"
    //   second = left the job -> same as gone (not in the list of the job any more)
    //   second = unreadable   -> not frozen, "could not be read"; the job is not confirmed
    [Fact]
    public void A_party_that_ended_inside_a_confirmed_job_is_not_counted_as_frozen_but_the_one_that_stopped_is()
    {
        var (a, b) = Respond((p1, p2) => new[] { Proc(p1, Stopped), Of(p2, ProcView.Gone) });
        Assert.True(a.Frozen, a.Note);
        Assert.False(b.Frozen);
        Assert.Contains("ended before the freeze", b.Note);
    }

    [Fact]
    public void A_party_that_left_the_job_list_is_not_counted_as_frozen()
    {
        var (a, b) = Respond((p1, p2) => new[] { Proc(p1, Stopped) });
        Assert.True(a.Frozen, a.Note);
        Assert.False(b.Frozen);
        Assert.Contains("ended before the freeze", b.Note);
    }

    [Fact]
    public void A_party_that_is_still_running_or_unreadable_is_not_frozen_and_says_which()
    {
        var (a, b) = Respond((p1, p2) => new[] { Proc(p1, Stopped), Proc(p2, Running) });
        Assert.True(a.Frozen, a.Note);
        Assert.False(b.Frozen);
        Assert.Contains("still running", b.Note);

        var (c, d) = Respond((p1, p2) => new[] { Proc(p1, Stopped), Of(p2, ProcView.Unreadable) });
        Assert.True(c.Frozen, c.Note);
        Assert.False(d.Frozen);
        Assert.Contains("could not be read", d.Note);
    }

    [Fact]
    public void Both_stopped_are_both_frozen_and_an_empty_or_unreadable_job_freezes_nobody()
    {
        var (a, b) = Respond((p1, p2) => new[] { Proc(p1, Stopped), Proc(p2, Stopped) });
        Assert.True(a.Frozen, a.Note); Assert.True(b.Frozen, b.Note);

        var (c, d) = Respond((p1, p2) => Array.Empty<ProcSnap>());           // job empty: everybody ended
        Assert.False(c.Frozen); Assert.False(d.Frozen);
        Assert.Contains("ended before the freeze", c.Note);

        var (e, f) = Respond((p1, p2) => null);                              // the job list could not be read: nothing can be said, so NOT "ended"
        Assert.False(e.Frozen); Assert.False(f.Frozen);
        Assert.DoesNotContain("ended before the freeze", e.Note);
    }

    // [10]
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private const int GhostPid = 4_000_000;

    /// <summary>The settings are changed while the answer waits for the record. offsetMs = where the request is, relative to the ring.</summary>
    private static StopOutcome RingWhileSettingsChange(AttributionSettings start, AttributionSettings changed, int offsetMs)
    {
        var book = new AttributionBook { Settings = start };
        book.Add(new ProcessBirth(new ProcessIdentity(GhostPid, T0.AddMinutes(-1).UtcDateTime.ToFileTimeUtc()), 1, "ghost.exe", null, null));
        book.Add(new FileOpen(GhostPid, null, Decoy, T0.AddMilliseconds(offsetMs), FileOpKind.Create));
        long now = 0;
        using var responder = new StopResponder(book, Policy(), killOnClose: true, imagePathOf: _ => null, elapsedMs: () => now, sleepMs: ms =>
        {
            now += ms;
            book.Settings = changed;   // what the service does when the person changes the detail settings
        });
        return responder.Respond(Decoy, T0, null, null);
    }

    [Theory]
    [InlineData(-1000)]   // 1 s before the ring: outside the first before-width (100), inside the changed one (2000)
    [InlineData(500)]     // 0.5 s after: outside the first after-width (100), inside the changed one (1000)
    public void A_change_of_the_widths_in_the_middle_of_an_answer_does_not_apply_to_that_answer(int offsetMs)
    {
        var o = RingWhileSettingsChange(new AttributionSettings(100, 100, 3000), new AttributionSettings(2000, 1000, 3000), offsetMs);
        Assert.Equal(AttributionKind.Unknown, o.Kind);   // the answer keeps the three values it started with: the request stays outside
    }

    [Fact]
    public void The_next_answer_uses_the_changed_widths()
    {
        var book = new AttributionBook { Settings = new AttributionSettings(100, 100, 3000) };
        book.Add(new ProcessBirth(new ProcessIdentity(GhostPid, T0.AddMinutes(-1).UtcDateTime.ToFileTimeUtc()), 1, "ghost.exe", null, null));
        book.Add(new FileOpen(GhostPid, null, Decoy, T0.AddMilliseconds(-1000), FileOpKind.Create));
        long now = 0;
        using var responder = new StopResponder(book, Policy(), killOnClose: true, imagePathOf: _ => null, elapsedMs: () => now, sleepMs: ms => now += ms);
        Assert.Equal(AttributionKind.Unknown, responder.Respond(Decoy, T0, null, null).Kind);
        book.Settings = new AttributionSettings(2000, 100, 3000);
        now = 0;
        Assert.Equal(AttributionKind.Unique, responder.Respond(Decoy, T0, null, null).Kind);
    }

    // [6] an answer that could not look at every touch also freezes the live registered agents (the "not decided" path), besides the one the looked-at touches name
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", "round1-test-agent") });

    private static (StopOutcome Plain, StopOutcome Unseen) RespondWithAndWithoutUnseen()
    {
        StopOutcome One(bool unseen)
        {
            using var kids = new SleepyChildren();
            var culprit = kids.Start(); var agent = kids.Start();
            var ic = kids.IdentityOf(culprit); var ia = kids.IdentityOf(agent);
            var now = DateTimeOffset.UtcNow;
            var book = new AttributionBook();
            book.Add(new ProcessBirth(ic, 1, "cmd.exe", TestProcessImage.PathOf(culprit), "cmd /c ping"));
            book.Add(new ProcessBirth(ia, 1, "cmd.exe", TestProcessImage.PathOf(agent), "cmd /c ping round1-test-agent"));
            book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
            using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
            var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero, unseen);
            Assert.Equal(ic.Pid, Assert.Single(o.Parties, p => p.Role == "主").Pid);
            return o;
        }
        return (One(false), One(true));
    }

    [Fact]
    public void Touches_that_could_not_be_looked_at_add_the_live_registered_agents_to_the_ones_the_looked_at_touches_name()
    {
        var (plain, unseen) = RespondWithAndWithoutUnseen();
        Assert.Single(plain.Parties);                                        // the looked-at touches name one process: nobody else is touched
        Assert.True(plain.Parties[0].Frozen, plain.Parties[0].Note);
        Assert.Equal(2, unseen.Parties.Count);
        Assert.All(unseen.Parties, p => Assert.True(p.Frozen, p.Note));      // the named one is still frozen (the unseen ones do not take it away) and so is the agent
        Assert.Contains(unseen.Parties, p => p.Role == StopResponder.RegisteredAgentRole);
    }

    // [5] support: the same opponent seen again while it is still frozen is answered by the job that holds it; letting that job go lets the opponent run
    private static bool AllThreadsSuspended(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    [Fact]
    public void The_same_opponent_answered_again_while_frozen_stays_in_its_one_job_and_one_unfreeze_lets_it_run()
    {
        using var kids = new SleepyChildren();
        var culprit = kids.Start();
        var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        book.Add(new ProcessBirth(ic, 1, "cmd.exe", TestProcessImage.PathOf(culprit), "cmd /c ping"));
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);

        var first = Assert.Single(responder.Respond(Decoy, now, null, TimeSpan.Zero).Parties);
        Assert.True(first.Frozen, first.Note);
        var again = Assert.Single(responder.Respond(Decoy, now, null, TimeSpan.Zero).Parties);
        Assert.True(again.Frozen, again.Note);
        Assert.True(AllThreadsSuspended(culprit));

        var un = Assert.Single(responder.Unfreeze(new[] { ic }));
        Assert.True(un.Done, un.Note);
        var sw = Stopwatch.StartNew();
        while (AllThreadsSuspended(culprit) && sw.ElapsedMilliseconds < 3000) Thread.Sleep(20);
        Assert.False(AllThreadsSuspended(culprit), "the opponent is still held by a job the unfreeze did not know about");
    }
}
