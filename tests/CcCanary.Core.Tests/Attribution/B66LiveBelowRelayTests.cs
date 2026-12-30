using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B66 (T1): a busy AI agent makes more than MaxDescendants ended shells within the time the record keeps them. The walk below it takes the ended relays oldest first, so the ones the limit cut were the newest,
// which is where what still runs hangs: it went on deleting while the person was told everything was stopped. A relay with a record with no end seen somewhere below it now has a limit of its own,
// and only such a relay is counted when a limit cuts it.
// The ended shells here are records only (PIDs no process has); the live ones are light processes the test starts itself (cmd.exe waiting on ping). No process of the machine is ever a target.
[Collection("RealFreeze")]
public class B66LiveBelowRelayTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b66-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static readonly string CmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static FreezeExclusionPolicy Policy(string windows = @"C:\NoSuchWindowsForTest") => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, windows, Array.Empty<string>());

    private static (Process P, ProcessIdentity Id) Born(SleepyChildren kids, ProcessIdentity? after = null)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(30);
            var p = kids.Start();
            var id = kids.IdentityOf(p);
            if (after is null || id.StartFileTime > after.Value.StartFileTime) return (p, id);
        }
        throw new InvalidOperationException("could not start a process later than the other (test setup)");
    }

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, int parentPid, bool agent = false) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    // A record with no OS counterpart. n gives the PID and the order: 1 us apart after the culprit, so these began before any process the test starts after the culprit.
    private static ProcessIdentity NoProcess(AttributionBook book, ProcessIdentity culprit, ProcessIdentity parent, int n, string? image = null)
    {
        var id = new ProcessIdentity(0x3F000000 + n * 4, culprit.StartFileTime + n * 10L);
        book.Add(new ProcessBirth(id, parent.Pid, "cmd.exe", image ?? CmdPath, "cmd /c ping"));
        return id;
    }

    // The same, ended. The end is put after every start below it (ProcessTable.ParentOf takes a parent that ended more than 50 ms before its child began as a stale link).
    private static ProcessIdentity Ended(AttributionBook book, ProcessIdentity culprit, ProcessIdentity parent, int n, string? image = null)
    {
        var id = NoProcess(book, culprit, parent, n, image);
        book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow.AddMinutes(5)));
        return id;
    }

    // The shells a busy agent has finished with: each ran one command that has ended too, so each is a relay with something recorded below it and nothing alive.
    private static void FinishedShells(AttributionBook book, ProcessIdentity culprit, int count, ref int n)
    {
        for (int i = 0; i < count; i++)
        {
            var shell = Ended(book, culprit, culprit, ++n);
            Ended(book, culprit, shell, ++n);
        }
    }

    private static StopOutcome Ring(AttributionBook book, ProcessIdentity culprit, FreezeExclusionPolicy? policy = null, int? limit = null, bool sourceDown = false, Func<int, (IdentityCheck, ProcessIdentity)>? osRead = null)
    {
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(culprit.Pid, culprit.StartFileTime, Decoy, now, FileOpKind.Delete));
        using var responder = new StopResponder(book, policy ?? Policy(), TestRegistry, killOnClose: true);
        if (limit is int max) { responder.MaxDescendants = max; responder.MaxLiveRelays = max; }   // null = the product's own limits
        if (osRead is not null) responder.OsRead = osRead;
        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero, false, sourceNotReading: sourceDown);
        Assert.Equal(AttributionKind.Unique, o.Kind);
        return o;
    }

    private static void AssertDescendantFrozen(StopOutcome o, ProcessIdentity id)
    {
        var p = Assert.Single(o.Parties, q => q.Pid == id.Pid);
        Assert.Equal(StopResponder.DescendantRole, p.Role);
        Assert.True(p.Frozen, p.Note);
    }

    // The acceptance of the plan, with the product's limit: more ended shells than the limit, then (newer) a shell below a shell with a process still running below them.
    [Fact]
    public void A_live_process_below_ended_shells_newer_than_the_limit_of_ended_relays_is_frozen()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        int n = 0;
        FinishedShells(book, ic, StopResponder.DefaultMaxDescendants, ref n);
        var outer = Ended(book, ic, ic, ++n);
        var inner = Ended(book, ic, outer, ++n);
        Record(book, ch, ik, inner.Pid);

        var o = Ring(book, ic);

        AssertDescendantFrozen(o, ik);
        Assert.Equal(2, o.Parties.Count);   // the culprit and the live one: no shell is listed
        Assert.Equal(0, o.DescendantsNotReached);
    }

    // Ended relays with nothing alive below them that the limit leaves out are not "not reached".
    [Fact]
    public void Ended_relays_with_nothing_alive_below_that_the_limit_leaves_out_are_not_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        int n = 0;
        FinishedShells(book, ic, StopResponder.DefaultMaxDescendants + 44, ref n);

        var o = Ring(book, ic);

        Assert.Single(o.Parties);
        Assert.Equal(0, o.DescendantsNotReached);
        Assert.Equal(AckReason.None, o.AckReasons);   // T2: only ended ones: nothing is asked
    }

    // The relays with something alive below have a limit of their own, far above what running processes can make; past it they are counted.
    // "Alive" is the record's word: the processes below the first ones here have gone without an end being told.
    [Theory]
    [InlineData(StopResponder.DefaultMaxDescendants * 2, true)]     // more than the limit of the others: still walked through
    [InlineData(StopResponder.DefaultMaxLiveRelays, false)]        // as many as their own limit: the next one is left out
    public void The_relays_with_something_alive_below_have_their_own_limit_and_are_counted_past_it(int before, bool reached)
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        int n = 0;
        for (int i = 0; i < before; i++) NoProcess(book, ic, Ended(book, ic, ic, ++n), ++n);
        var last = Ended(book, ic, ic, ++n);
        Record(book, ch, ik, last.Pid);

        var o = Ring(book, ic);

        if (reached) AssertDescendantFrozen(o, ik); else Assert.DoesNotContain(o.Parties, p => p.Pid == ik.Pid);
        Assert.Equal(reached ? 0 : 1, o.DescendantsNotReached);
        Assert.Equal(reached ? AckReason.None : AckReason.LeftUnstopped, o.AckReasons);
    }

    // One alive in the record that the OS cannot be read for is walked through like one that is gone (G3a of B44); what the policy forbids stays closed.
    [Fact]
    public void Below_one_the_OS_cannot_be_read_for_nothing_is_taken_when_the_policy_forbids_it()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (un, iu) = Born(kids, ic); var (ch, ik) = Born(kids, iu);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        book.Add(new ProcessBirth(iu, ic.Pid, "explorer.exe", @"C:\Windows\explorer.exe", null));
        Record(book, ch, ik, iu.Pid);

        var o = Ring(book, ic, Policy(@"C:\Windows"), osRead: pid => pid == iu.Pid ? (IdentityCheck.Unknown, default) : ProcessProbe.Read(pid));

        Assert.Single(o.Parties);
        Assert.Equal(0, o.DescendantsNotReached);
        Assert.Equal(AckReason.None, o.AckReasons);   // T2: one the policy would not freeze is not "left unstopped"
    }

    // ---- T2: the reason "something was left running" ----

    [Fact]
    public void A_live_descendant_left_out_by_the_limit_is_a_reason_to_ask()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        Record(book, ch, ik, ic.Pid);

        var o = Ring(book, ic, limit: 0);

        Assert.Equal(1, o.DescendantsNotReached);
        Assert.Equal(AckReason.LeftUnstopped, o.AckReasons);
    }

    // Alive in the record, the OS gives no answer, nothing below it: before, it was passed over without a word.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]    // ended in the record: not one the record calls running
    public void A_child_the_record_shows_running_and_the_OS_cannot_be_read_for_is_counted(bool endedInRecord, int counted)
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (un, iu) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        Record(book, un, iu, ic.Pid);
        if (endedInRecord) book.End(new ProcessDeath(iu.Pid, iu.StartFileTime, DateTimeOffset.UtcNow));

        var o = Ring(book, ic, osRead: pid => pid == iu.Pid ? (IdentityCheck.Unknown, default) : ProcessProbe.Read(pid));

        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
        Assert.Equal(counted, o.DescendantsNotReached);
        Assert.Equal(counted > 0 ? AckReason.LeftUnstopped : AckReason.None, o.AckReasons);
    }

    // A relay with something alive below does not use up a place of the others: what the record wrongly says has ended (B49-7) is still found below the next one.
    [Fact]
    public void A_relay_with_something_alive_below_takes_no_place_of_the_others()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        NoProcess(book, ic, Ended(book, ic, ic, 1), 2);
        var other = Ended(book, ic, ic, 3);
        Record(book, ch, ik, other.Pid);
        book.End(new ProcessDeath(ik.Pid, ik.StartFileTime, DateTimeOffset.UtcNow));   // the OS still has it

        var o = Ring(book, ic, limit: 1);

        AssertDescendantFrozen(o, ik);
    }

    // What the policy forbids is not walked through, something alive below it or not; it takes no place and is not counted.
    [Fact]
    public void A_relay_the_policy_forbids_is_not_walked_takes_no_place_and_is_not_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (under, iu) = Born(kids, ic); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        var explorer = Ended(book, ic, ic, 1, @"C:\Windows\explorer.exe");
        Record(book, under, iu, explorer.Pid);
        var shell = Ended(book, ic, ic, 2);
        Record(book, ch, ik, shell.Pid);

        var o = Ring(book, ic, Policy(@"C:\Windows"), limit: 1);

        Assert.DoesNotContain(o.Parties, p => p.Pid == iu.Pid);
        AssertDescendantFrozen(o, ik);
        Assert.Equal(0, o.DescendantsNotReached);
    }

    // AddLate (B49a): a registered agent the limit left out is listed later. What is below it is still not walked, but it is counted only when something there is alive (J5 has the other side).
    [Fact]
    public void A_registered_agent_added_later_with_nothing_alive_below_adds_nothing_to_the_count()
    {
        using var kids = new SleepyChildren();
        var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id); var (y, iy) = Born(kids, ia);
        var book = new AttributionBook();
        Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true); Record(book, y, iy, ia.Pid);
        y.Kill(); y.WaitForExit(5000);
        book.End(new ProcessDeath(iy.Pid, iy.StartFileTime, DateTimeOffset.UtcNow));

        var o = Ring(book, ip, limit: 1, sourceDown: true);

        AssertDescendantFrozen(o, id);
        AssertDescendantFrozen(o, ia);
        Assert.Equal(0, o.DescendantsNotReached);
    }

    // T2: one the walk could not read, listed later as a registered agent, is in the list: it is not also counted as left unsaid.
    [Fact]
    public void A_registered_agent_that_could_not_be_read_and_is_listed_later_is_not_counted()
    {
        using var kids = new SleepyChildren();
        var (p, ip) = Born(kids); var (a, ia) = Born(kids, ip);
        var book = new AttributionBook();
        Record(book, p, ip, 1); Record(book, a, ia, ip.Pid, true);

        var o = Ring(book, ip, sourceDown: true, osRead: pid => pid == ia.Pid ? (IdentityCheck.Unknown, default) : ProcessProbe.Read(pid));

        AssertDescendantFrozen(o, ia);
        Assert.Equal(0, o.DescendantsNotReached);
        Assert.False(o.AckReasons.HasFlag(AckReason.LeftUnstopped));
    }

    // The depth limit: a chain with nothing alive at its end that is cut there is not counted (F6b of B44 has the chain with a live one).
    [Fact]
    public void A_chain_of_ended_relays_with_nothing_alive_cut_at_the_depth_limit_is_not_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        var parent = ic;
        for (int i = 1; i <= ProcessTable.MaxChainDepth + 2; i++) parent = Ended(book, ic, parent, i);

        var o = Ring(book, ic);

        Assert.Single(o.Parties);
        Assert.Equal(0, o.DescendantsNotReached);
    }

    // The record drops what ended more than Retention ago. A shell that something still runs under stays: without it the job it left running and its AI agent are cut off from each other, both ways.
    [Theory]
    [InlineData(false)]   // another child of the agent rings: the old job is frozen with them
    [InlineData(true)]    // the old job itself rings: the agent is frozen with it
    public void A_job_left_running_by_a_shell_that_ended_long_ago_is_still_below_its_agent(bool theOldJobRings)
    {
        using var kids = new SleepyChildren();
        var (a, ia) = Born(kids); var (other, io) = Born(kids, ia); var (job, ij) = Born(kids, io);
        var book = new AttributionBook();
        Record(book, a, ia, 1, agent: true);
        var shell = NoProcess(book, ia, ia, 1);
        Record(book, other, io, ia.Pid); Record(book, job, ij, shell.Pid);
        book.End(new ProcessDeath(shell.Pid, shell.StartFileTime, DateTimeOffset.UtcNow));
        var later = DateTimeOffset.UtcNow + ProcessTable.Retention + TimeSpan.FromMinutes(1);
        for (int i = 0; i < 4200; i++) book.Add(new ProcessBirth(new ProcessIdentity(0x3E000000 + i * 4, later.UtcDateTime.ToFileTimeUtc() + i), 1, "x.exe", null, null, later));   // the record is cleaned every 4096 births

        var o = Ring(book, theOldJobRings ? ij : io);

        foreach (var id in new[] { ia, io, ij })
        {
            if (theOldJobRings && id == io) continue;   // below the agent too, but what this case is about is the way up
            Assert.True(Assert.Single(o.Parties, p => p.Pid == id.Pid).Frozen);
        }
    }

    // What is kept that long is only what has something running below it, and only as long as that runs.
    [Fact]
    public void An_old_ended_record_stays_only_while_something_runs_below_it()
    {
        var table = new ProcessTable();
        long t0 = DateTime.UtcNow.ToFileTimeUtc() - TimeSpan.TicksPerMinute;
        int births = 0;
        ProcessIdentity Add(int pid, int parentPid, int second)
        {
            var id = new ProcessIdentity(pid, t0 + second * TimeSpan.TicksPerSecond);
            table.Add(new ProcessBirth(id, parentPid, "x.exe", null, null)); births++;
            return id;
        }
        void EndAt(ProcessIdentity id, DateTimeOffset when) => table.End(new ProcessDeath(id.Pid, id.StartFileTime, when));
        void CleanedAt(DateTimeOffset now)
        {
            int n = 4096 - births % 4096;
            for (int i = 0; i < n; i++, births++) table.Add(new ProcessBirth(new ProcessIdentity(0x3E000000 + births * 4, now.UtcDateTime.ToFileTimeUtc() + i), 1, "x.exe", null, null, now));
        }

        var agent = Add(100, 1, 0);
        var outer = Add(104, 100, 1); var inner = Add(108, 104, 2); var job = Add(112, 108, 3);   // agent -> outer (ended) -> inner (ended) -> job (runs)
        var done = Add(116, 100, 4); var doneChild = Add(120, 116, 5);                            // both ended: nothing runs below
        var end = DateTimeOffset.FromFileTime(t0 + 9 * TimeSpan.TicksPerSecond);
        foreach (var id in new[] { outer, inner, done, doneChild }) EndAt(id, end);

        CleanedAt(end + ProcessTable.Retention + TimeSpan.FromMinutes(1));

        Assert.NotNull(table.Find(outer)); Assert.NotNull(table.Find(inner));
        Assert.Null(table.Find(done)); Assert.Null(table.Find(doneChild));
        Assert.Equal(new[] { inner, outer, agent }, table.Ancestors(job).Select(r => r.Identity));
        Assert.True(table.NamedAsParentAgreesForTest());

        EndAt(job, end + ProcessTable.Retention + TimeSpan.FromMinutes(1));
        CleanedAt(end + ProcessTable.Retention * 2 + TimeSpan.FromMinutes(2));

        Assert.Null(table.Find(outer)); Assert.Null(table.Find(inner)); Assert.Null(table.Find(job));
        Assert.NotNull(table.Find(agent));
        Assert.True(table.NamedAsParentAgreesForTest());
    }

    // B51 fix 1 [3]: when the wall clock went back, two lives of a PID can share the pair (PID and start time). Only the life something runs under is kept.
    [Theory]
    [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(true, true)]
    public void Of_two_lives_that_share_the_pair_only_the_one_something_runs_under_stays(bool belowTheFirst, bool belowTheSecond)
    {
        var f0 = DateTimeOffset.UtcNow - TimeSpan.FromHours(3);
        DateTimeOffset At(double s) => f0 + TimeSpan.FromSeconds(s);
        long Ft(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();
        var table = new ProcessTable();
        var pair = new ProcessIdentity(300, Ft(At(10)));
        void Life(double from, double to) { table.Add(new ProcessBirth(pair, 1, "shell.exe", null, null, At(from))); table.End(new ProcessDeath(pair.Pid, null, At(to), OnClock: true)); }
        void Below(int pid, double from) => table.Add(new ProcessBirth(new ProcessIdentity(pid, Ft(At(from))), pair.Pid, "job.exe", null, null, At(from)));

        Life(10, 20); if (belowTheFirst) Below(400, 12);
        Life(30, 40); if (belowTheSecond) Below(500, 32);
        var later = At(41) + ProcessTable.Retention;
        for (int i = 0; i < 4200; i++) table.Add(new ProcessBirth(new ProcessIdentity(1000 + i, Ft(later)), 1, "x.exe", null, null, later));

        Assert.Equal((belowTheFirst ? new[] { Ft(At(10)) } : Array.Empty<long>()).Concat(belowTheSecond ? new[] { Ft(At(30)) } : Array.Empty<long>()), table.ByPid(pair.Pid).Select(r => r.LifeStart));
        if (belowTheFirst) Assert.Single(table.Ancestors(new ProcessIdentity(400, Ft(At(12)))));
        if (belowTheSecond) Assert.Single(table.Ancestors(new ProcessIdentity(500, Ft(At(32)))));
        Assert.True(table.NamedAsParentAgreesForTest());
    }

    // The same two lives, down: the older one was below the culprit, the later one (which runs) is not. The record of the older one stays while its job runs; the OS gives its pair for the later one, which must not be taken for it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // both below the culprit: the later one is a descendant of its own
    public void A_later_life_is_not_frozen_for_an_older_one_that_shares_its_pair(bool laterIsBelowTheCulpritToo)
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (la, il) = Born(kids, ic); var (ch, ik) = Born(kids, il);
        var f0 = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30);
        DateTimeOffset At(double s) => f0 + TimeSpan.FromSeconds(s);
        var book = new AttributionBook();
        void Birth(Process p, ProcessIdentity id, int parentPid, double from) => book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(p), "cmd /c ping", At(from)));
        Birth(cu, ic, 1, 0);
        Birth(la, il, ic.Pid, 1);                                                                                             // the older life, below the culprit
        book.Add(new ProcessBirth(new ProcessIdentity(0x3F000004, il.StartFileTime + 10), il.Pid, "job.exe", CmdPath, null, At(2)));   // its job, still running as far as the record knows
        book.End(new ProcessDeath(il.Pid, null, At(3), OnClock: true));
        Birth(la, il, laterIsBelowTheCulpritToo ? ic.Pid : 1, 4);                                                             // the later life: the one the OS has
        Birth(ch, ik, il.Pid, 5);
        Assert.Equal(2, book.Processes.ByPid(il.Pid).Count);

        var o = Ring(book, ic);

        if (laterIsBelowTheCulpritToo) { AssertDescendantFrozen(o, il); AssertDescendantFrozen(o, ik); }
        else Assert.Equal(new[] { ic.Pid }, o.Parties.Select(p => p.Pid));
    }

    // One left out by the limit is judged as the freeze would judge it: the real record has no image path, so the path is read from the OS. A protected name on a program from elsewhere would have been frozen: it is counted.
    [Fact]
    public void One_with_a_protected_name_and_a_program_from_elsewhere_that_the_limit_leaves_out_is_counted()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (first, i1) = Born(kids, ic); var (named, i2) = Born(kids, i1);
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, first, i1, ic.Pid);
        book.Add(new ProcessBirth(i2, ic.Pid, "svchost.exe", null, null));

        Assert.Equal(1, Ring(book, ic, limit: 1).DescendantsNotReached);
        AssertDescendantFrozen(Ring(book, ic), i2);   // within the limit it is frozen
    }

    // The marks themselves: everyone above a record with no end seen, by the same parent rule as the list of children (a parent that had ended before the child began is nobody's parent).
    [Fact]
    public void The_marks_are_on_everyone_above_a_record_with_no_end_by_the_same_parent_rule_as_the_children()
    {
        var table = new ProcessTable();
        long t0 = DateTime.UtcNow.ToFileTimeUtc() - TimeSpan.TicksPerMinute;
        ProcessIdentity Add(int pid, int parentPid, int second)
        {
            var id = new ProcessIdentity(pid, t0 + second * TimeSpan.TicksPerSecond);
            table.Add(new ProcessBirth(id, parentPid, "x.exe", null, null));
            return id;
        }
        void EndAt(ProcessIdentity id, int second) => table.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.FromFileTime(t0 + second * TimeSpan.TicksPerSecond)));

        var a = Add(100, 1, 0);
        var b = Add(104, 100, 1); var c = Add(108, 104, 2); Add(112, 108, 3);   // a -> b (ended) -> c (ended) -> a live one
        var e = Add(116, 100, 4); var f = Add(120, 116, 5);                     // both ended: nothing alive below e
        var g = Add(124, 100, 6); EndAt(g, 7); Add(128, 124, 8);                // began after g had ended: not below g
        EndAt(b, 9); EndAt(c, 9); EndAt(e, 9); EndAt(f, 9);

        var (children, liveBelow) = table.ChildrenAndLiveBelow();

        Assert.Equal(new[] { a, b, c }.OrderBy(x => x.Pid), liveBelow.OrderBy(x => x.Pid));
        var plain = table.Children();
        Assert.Equal(plain.Keys.OrderBy(x => x.Pid), children.Keys.OrderBy(x => x.Pid));
        foreach (var (parent, kids) in plain) Assert.Equal(kids, children[parent]);
    }
}
