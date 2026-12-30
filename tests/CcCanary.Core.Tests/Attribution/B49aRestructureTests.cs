using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B49a fix 2: the registered AI agents added on top of whoever the match decided are put in the list AFTER the decided ones and what the walk finds below them are dealt with,
// so the decided side is the same whatever the state of the source is (the earlier fix 1 put them first and upgraded one in the middle of the walk, which changed the order of the walk when a limit was hit).
// Labels: P = the owner, D = a plain process below P, A = a registered agent below P, X = below D, Y = below A, H = a plain process (host window image) below P that the record says is alive.
// The processes are light ones this test starts itself (cmd.exe waiting on ping). No process of the machine is ever a target.
[Collection("RealFreeze")]
public class B49aRestructureTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b49af2-test-agent";
    private const string HostImage = @"C:\Windows\System32\conhost.exe";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static readonly AgentRegistry HostRegistry = new(new[] { new AgentPattern("Test host window agent", "conhost.exe", Marker) });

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

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, int parentPid, bool agent = false, string? image = null) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", image ?? TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, bool down, int limit, AgentRegistry? registry = null, Action<StopResponder>? setup = null)
    {
        using var responder = new StopResponder(book, Policy(), registry ?? TestRegistry, killOnClose: true);
        responder.MaxDescendants = limit;
        setup?.Invoke(responder);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, false, sourceNotReading: down);
    }

    // J1: P -> D -> X and P -> A (registered) -> Y, D recorded before A, limit 3. Reading the source: D, A, X are put in, Y is left out.
    // The earlier fix, when the source did not read, listed A first, upgraded it in the walk and dealt with it before D, so the third place went to Y and X was left out.
    // The decided side (the parties, their roles and order, and the number left out) must be the same whether the source reads or not.
    [Fact]
    public void J1_the_limit_takes_the_same_descendants_whether_or_not_the_source_is_reading()
    {
        (StopOutcome O, Dictionary<string, StoppedParty> By) Run(bool down)
        {
            using var kids = new SleepyChildren();
            var now = DateTimeOffset.UtcNow;
            var book = new AttributionBook();
            var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id); var (x, ix) = Born(kids, id); var (y, iy) = Born(kids, ia);
            Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true); Record(book, x, ix, id.Pid); Record(book, y, iy, ia.Pid);
            book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));
            var o = Ring(book, now, down, 3);
            var by = new Dictionary<string, StoppedParty>();
            foreach (var (label, i) in new[] { ("P", ip), ("D", id), ("A", ia), ("X", ix), ("Y", iy) }) { var q = o.Parties.FirstOrDefault(z => z.Pid == i.Pid); if (q is not null) by[label] = q; }
            return (o, by);
        }
        var (reading, byReading) = Run(false);
        var (down, byDown) = Run(true);

        foreach (var by in new[] { byReading, byDown })
        {
            Assert.True(by.ContainsKey("X") && by["X"].Frozen, "X (below D) is frozen");
            Assert.False(by.ContainsKey("Y"), "Y (below A) is the one the limit leaves out");
            foreach (var l in new[] { "P", "D", "A" }) Assert.True(by[l].Frozen, l + ": " + by[l].Note);
        }
        Assert.Equal(1, reading.DescendantsNotReached);
        Assert.Equal(reading.DescendantsNotReached, down.DescendantsNotReached);
        Assert.Equal(reading.Parties.Select(q => (q.Role, q.Frozen)).ToList(), down.Parties.Select(q => (q.Role, q.Frozen)).ToList());   // the same ones, in the same order (no registered agent is left to add)
    }

    // J3: P -> D and P -> A (registered, a host window by its image), limit 1: D takes the only place, A is left out by the walk (and counted as not reached).
    // When the registry is added after the walk, A is below the owner in the record: its role is a descendant, the exclusion policy judges it as one (a host window found on the way is not frozen), and it is no longer "not reached".
    // The unrelated registered agent B is still the registered-agent addition and judged as a culprit (frozen).
    [Fact]
    public void J3_a_registered_agent_below_the_owner_that_the_limit_left_out_is_added_as_a_descendant_and_is_not_counted_as_not_reached()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (b, ib) = Born(kids);
        var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id);
        Record(book, b, ib, 1, true, HostImage);
        Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true, HostImage);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, true, 1, HostRegistry);

        Assert.Equal(StopResponder.DescendantRole, Assert.Single(o.Parties, q => q.Pid == id.Pid).Role);
        var below = Assert.Single(o.Parties, q => q.Pid == ia.Pid);
        Assert.Equal(StopResponder.DescendantRole, below.Role);
        Assert.False(below.Frozen);
        Assert.Contains("ProtectedHostWindow", below.Note);
        var unrelated = Assert.Single(o.Parties, q => q.Pid == ib.Pid);
        Assert.Equal(StopResponder.RegisteredAgentRole, unrelated.Role);
        Assert.True(unrelated.Frozen, unrelated.Note);
        Assert.Equal(0, o.DescendantsNotReached);
        var pids = o.Parties.Select(q => q.Pid).ToList();
        Assert.Equal(new[] { ip.Pid, id.Pid }, pids.Take(2));   // the owner and its descendant first, then the registry (in the order the registry lists them)
        Assert.Equal(new[] { ia.Pid, ib.Pid }.OrderBy(v => v), pids.Skip(2).OrderBy(v => v));
    }

    // J3 (the other side of the count): the source is reading, so no registry is added: the one left out stays counted.
    [Fact]
    public void J3_without_the_registry_the_one_left_out_by_the_limit_stays_counted()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id);
        Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, false, 1);

        Assert.DoesNotContain(o.Parties, q => q.Pid == ia.Pid);
        Assert.Equal(1, o.DescendantsNotReached);
    }

    // J4: no registered agent is added. A plain descendant H (a host window by its image) that the record and the OS reading say is alive, but which has ended when it is dealt with.
    // B49-7 (2026-12-16): it is judged as something found on the way, as when it runs (design: what is protected and what lies below it are not frozen), so the host window does not open its branch
    // and F below it is not taken. Before B49-7 it was judged as a culprit (a host window is frozen as one) and F was found and frozen.
    [Fact]
    public void J4_below_an_ended_descendant_that_is_a_host_window_nothing_is_walked()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (p, ip) = Born(kids); var (h, ih) = Born(kids, ip); var (f, iff) = Born(kids, ih);
        Record(book, p, ip, 1); Record(book, h, ih, ip.Pid, false, HostImage); Record(book, f, iff, ih.Pid);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));
        h.Kill(); h.WaitForExit(5000);

        // the walk reads H as alive (as if it ended between the walk and its turn); the freeze finds the OS has no such process
        var o = Ring(book, now, false, 10, null, r => r.OsRead = pid => pid == ih.Pid ? (IdentityCheck.Same, ih) : ProcessProbe.Read(pid));

        var ended = Assert.Single(o.Parties, q => q.Pid == ih.Pid);
        Assert.False(ended.Frozen);
        Assert.DoesNotContain(o.Parties, q => q.Pid == iff.Pid);
    }

    // J5: a registered agent below the owner that the limit left out is listed later, but the branch below it is still not walked: that cut stays counted.
    [Fact]
    public void J5_a_registered_agent_left_out_by_the_limit_that_has_children_keeps_the_cut_counted_when_it_is_added_later()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id); var (y, iy) = Born(kids, ia);
        Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true); Record(book, y, iy, ia.Pid);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, true, 1);

        var below = Assert.Single(o.Parties, q => q.Pid == ia.Pid);
        Assert.Equal(StopResponder.DescendantRole, below.Role);
        Assert.True(below.Frozen, below.Note);
        Assert.DoesNotContain(o.Parties, q => q.Pid == iy.Pid);   // nothing is walked below one added after the walk
        Assert.Equal(1, o.DescendantsNotReached);                  // the branch below it was cut by the limit
    }

    // J6 (B66): a registered agent the limit left out that the policy would not freeze (a host window by its image) was never cut by the limit, and neither was what runs below it: nothing is counted.
    [Fact]
    public void J6_one_the_policy_forbids_is_not_counted_as_left_out_nor_is_what_runs_below_it()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (p, ip) = Born(kids); var (d, id) = Born(kids, ip); var (a, ia) = Born(kids, id); var (y, iy) = Born(kids, ia);
        Record(book, p, ip, 1); Record(book, d, id, ip.Pid); Record(book, a, ia, ip.Pid, true, HostImage); Record(book, y, iy, ia.Pid);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));

        foreach (bool down in new[] { true, false })
        {
            var o = Ring(book, now, down, 1, HostRegistry);
            Assert.DoesNotContain(o.Parties, q => q.Pid == iy.Pid);
            Assert.Equal(0, o.DescendantsNotReached);
        }
    }
}
