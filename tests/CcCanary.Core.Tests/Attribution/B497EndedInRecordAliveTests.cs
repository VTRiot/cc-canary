using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B49-7 (design 「凍結の相手」, the reading of ⑦): a child that the record says has ended, but that the OS still has under the same PID and start time, is a live descendant and is frozen
// (as an origin named by the record is). The OS is asked for at most StopResponder.MaxEndedChecks such children per answer (the reads are inside the hold of the lock).
[Collection("RealFreeze")]   // starts real processes (B36: those run alone)
public class B497EndedInRecordAliveTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private static readonly AgentRegistry NoAgents = new(new[] { new AgentPattern("Test agent", "cmd.exe", "b497-no-such-marker") });
    private const string AgentMarker = "b497-test-agent";
    private static readonly AgentRegistry MarkedAgents = new(new[] { new AgentPattern("Test agent", "cmd.exe", AgentMarker) });
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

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

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, int parentPid) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), "cmd /c ping"));

    private static void EndInRecord(AttributionBook book, ProcessIdentity id) => book.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.UtcNow));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, Action<StopResponder>? setup = null)
    {
        using var responder = new StopResponder(book, Policy(), NoAgents, killOnClose: true);
        setup?.Invoke(responder);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, false);
    }

    private static void AssertDescendantFrozen(StopOutcome o, ProcessIdentity id)
    {
        var p = Assert.Single(o.Parties, x => x.Pid == id.Pid);
        Assert.Equal(StopResponder.DescendantRole, p.Role);
        Assert.True(p.Frozen, p.Note);
    }

    [Fact]
    public void A_child_ended_in_the_record_but_running_in_the_OS_is_frozen_as_a_descendant()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, ch, ik, ic.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        EndInRecord(book, ik);   // the record says it ended; the OS still has it (it was not killed)

        var o = Ring(book, now);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.True(Assert.Single(o.Parties, x => x.Pid == ic.Pid).Frozen);
        AssertDescendantFrozen(o, ik);
    }

    [Fact]
    public void What_lives_below_a_child_ended_in_the_record_but_running_is_frozen_too()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic); var (gc, ig) = Born(kids, ik);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, ch, ik, ic.Pid); Record(book, gc, ig, ik.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        EndInRecord(book, ik);

        var o = Ring(book, now);

        AssertDescendantFrozen(o, ik);
        AssertDescendantFrozen(o, ig);
        Assert.Equal(3, o.Parties.Count);
    }

    [Fact]
    public void A_child_ended_in_the_record_and_gone_from_the_OS_is_not_listed()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, ch, ik, ic.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        ch.Kill(); ch.WaitForExit(5000); EndInRecord(book, ik);

        var o = Ring(book, now);

        Assert.DoesNotContain(o.Parties, x => x.Pid == ik.Pid);
        Assert.Single(o.Parties);
    }

    // a registered agent ended in the record but running, left out by the limit of the descendants, is added back with the live registered agents (the source is not reading),
    // as one alive in the record is; without that addition it stays left out and counted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_registered_agent_ended_in_the_record_but_running_and_left_out_by_the_limit_is_added_back_like_a_live_one(bool down)
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ag, ia) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1); book.Add(new ProcessBirth(ia, ic.Pid, "cmd.exe", TestProcessImage.PathOf(ag), "cmd /c ping " + AgentMarker));
        EndInRecord(book, ia);
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        using var responder = new StopResponder(book, Policy(), MarkedAgents, killOnClose: true);
        responder.MaxDescendants = 0;
        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero, false, sourceNotReading: down);

        if (down)
        {
            AssertDescendantFrozen(o, ia);
        }
        else
        {
            Assert.DoesNotContain(o.Parties, x => x.Pid == ia.Pid);
            Assert.True(o.DescendantsNotReached >= 1);
        }
    }

    // B49-7 (a fault from before B49-7): a descendant that the policy forbids as something found on the way (here: a host window by name) and that ends between
    // the walk and the freeze is still judged as something found on the way, so its branch is not opened (it was judged as a culprit before).
    [Fact]
    public void A_forbidden_descendant_that_ends_before_the_freeze_does_not_open_its_branch()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (k, ik) = Born(kids, ic); var (c, icc) = Born(kids, ik);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        book.Add(new ProcessBirth(ik, ic.Pid, "conhost.exe", @"C:\Windows\System32\conhost.exe", "conhost"));   // a host window: forbidden as something found on the way, not as a culprit
        Record(book, c, icc, ik.Pid);
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        using var responder = new StopResponder(book, Policy(), NoAgents, killOnClose: true);
        var inner = responder.OsRead;
        responder.OsRead = pid => { var answer = inner(pid); if (pid == ik.Pid) { k.Kill(); k.WaitForExit(5000); } return answer; };
        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero, false);

        Assert.True(o.Parties.All(x => x.Pid != icc.Pid), "parties " + string.Join(";", o.Parties.Select(p => p.Pid + ":" + p.Name + ":" + p.Role + ":" + p.Frozen + ":" + p.Note)) + " k " + ik.Pid + " c " + icc.Pid);
        Assert.Contains(o.Parties, x => x.Pid == ik.Pid);   // the walk took it as a descendant (it was running then)
    }

    // B49-7: the walk took a descendant on the OS's word "same PID, start within the tolerance of the record"; when the freeze comes, the OS gives another start time (another process under the PID,
    // still within the tolerance of the record): it is not frozen. Here the walk is told a start time 30 ms off the real one, so the real process looks like a successor.
    [Fact]
    public void A_descendant_whose_start_time_differs_from_when_the_walk_took_it_is_not_frozen()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids); var (ch, ik) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, cu, ic, 1); Record(book, ch, ik, ic.Pid);
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, r => { var inner = r.OsRead; r.OsRead = pid => pid == ik.Pid ? (IdentityCheck.Same, ik with { StartFileTime = ik.StartFileTime - 300_000 }) : inner(pid); });

        var p = Assert.Single(o.Parties, x => x.Pid == ik.Pid);
        Assert.False(p.Frozen);
        Assert.Contains("from when it was found", p.Note);
    }

    [Fact]
    public void At_most_MaxEndedChecks_ended_children_are_asked_of_the_OS_in_one_answer()
    {
        using var kids = new SleepyChildren();
        var (cu, ic) = Born(kids);
        var book = new AttributionBook();
        Record(book, cu, ic, 1);
        int extra = StopResponder.MaxEndedChecks + 44;
        for (int i = 0; i < extra; i++)
        {
            // records only (no such process): PIDs far above what Windows hands out here, born after the culprit and ended
            var id = new ProcessIdentity(40_000_000 + i * 4, ic.StartFileTime + (i + 1) * 10_000L);
            book.Add(new ProcessBirth(id, ic.Pid, "cmd.exe", null, "cmd /c ping"));
        }
        Thread.Sleep(extra / 10 + 50);   // every fake start (1 ms apart) is in the past before the ends are written
        for (int i = 0; i < extra; i++) book.End(new ProcessDeath(40_000_000 + i * 4, ic.StartFileTime + (i + 1) * 10_000L, DateTimeOffset.UtcNow));
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        int reads = 0;

        var o = Ring(book, now, r => { var inner = r.OsRead; r.OsRead = pid => { Interlocked.Increment(ref reads); return inner(pid); }; });

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(StopResponder.MaxEndedChecks, reads);
        Assert.Single(o.Parties);
    }
}
