using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B60: (R2) what System does is never "who did it"; a name through a share, converted, goes the ordinary way from the book to the freeze.
// The processes are light ones this test starts itself (cmd.exe waiting on ping); no process of the machine is ever a target (PID 4 is only written into the record).
[Collection("RealFreeze")]
public class B60ShareRouteTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b60-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private static readonly ShareTable Shares = ShareTable.From(new ShareReading(new[] { ("guard", @"C:\guard") }, new[] { "MYPC" }), ShareTable.Empty);

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, int pid, long start, int parent, bool agent = false, string image = @"C:\t\x.exe") =>
        book.Add(new ProcessBirth(new ProcessIdentity(pid, start), parent, Path.GetFileName(image), image, agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Requests_of_the_system_change_no_answer(int systemPid)
    {
        var now = DateTimeOffset.UtcNow;
        long start = now.AddHours(-1).UtcDateTime.ToFileTimeUtc();
        foreach (var kind in Enum.GetValues<FileOpKind>())
            foreach (var path in new[] { Decoy, @"C:\guard\1000c000", @"\\localhost\guard\1000c000\a.dat" })
                for (int hands = 0; hands <= 2; hands++)
                    foreach (long? named in new long?[] { null, start })
                    {
                        AttributionResult Answer(bool withSystem)
                        {
                            var book = new AttributionBook();
                            Record(book, systemPid, start, 0, image: "System");
                            for (int i = 0; i < hands; i++)
                            {
                                Record(book, 1000 + i, start, 1);
                                book.Add(new FileOpen(1000 + i, start, Decoy, now.AddMilliseconds(-20), FileOpKind.Delete));
                            }
                            if (withSystem) book.Add(new FileOpen(systemPid, named, path, now.AddMilliseconds(-10), kind));
                            return book.Attribute(Decoy, now);
                        }
                        var without = Answer(false);
                        var with = Answer(true);
                        string at = $"{kind} {path} hands={hands} named={named is not null}";
                        Assert.Equal((at, without.Kind, without.Why, without.Reason), (at, with.Kind, with.Why, with.Reason));
                        Assert.Equal(without.Candidates, with.Candidates);
                        Assert.Equal(hands switch { 0 => AttributionKind.Unknown, 1 => AttributionKind.Unique, _ => AttributionKind.Multiple }, with.Kind);
                    }
    }

    [Fact]
    public void A_pid_that_only_looks_like_the_system_still_counts()
    {
        var now = DateTimeOffset.UtcNow;
        long start = now.AddHours(-1).UtcDateTime.ToFileTimeUtc();
        foreach (int pid in new[] { 1, 8, 40 })
        {
            var book = new AttributionBook();
            Record(book, pid, start, 0);
            book.Add(new FileOpen(pid, null, Decoy, now, FileOpKind.Delete));
            Assert.Equal(AttributionKind.Unique, book.Attribute(Decoy, now).Kind);
        }
    }

    /// <summary>What the source does with a share name: converted by the table, or nothing.</summary>
    private static void Through(AttributionBook book, ProcessIdentity id, string nt, DateTimeOffset at)
    {
        if (SharePaths.TryParse(nt, out var name) && name is not null && Shares.Map(name, out _) is { } path)
            book.Add(new FileOpen(id.Pid, id.StartFileTime, path, at, FileOpKind.Delete));
    }

    private static (ProcessIdentity Id, Process P) Child(SleepyChildren kids, ProcessIdentity? after)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(30);
            var p = kids.Start();
            var id = kids.IdentityOf(p);
            if (after is null || id.StartFileTime > after.Value.StartFileTime) return (id, p);
        }
        throw new InvalidOperationException("could not start a process later than the other (test setup)");
    }

    [Fact]
    public void A_delete_through_a_share_of_this_pc_freezes_the_one_who_did_it_its_agent_and_its_children()
    {
        using var kids = new SleepyChildren();
        var (agent, pa) = Child(kids, null); var (m, pm) = Child(kids, agent); var (c, pc) = Child(kids, m); var (u, _) = Child(kids, null);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, agent.Pid, agent.StartFileTime, 1, agent: true, image: TestProcessImage.PathOf(pa)!);
        Record(book, m.Pid, m.StartFileTime, agent.Pid, image: TestProcessImage.PathOf(pm)!);
        Record(book, c.Pid, c.StartFileTime, m.Pid, image: TestProcessImage.PathOf(pc)!);
        Record(book, u.Pid, u.StartFileTime, 1);
        // the server side of the same delete: System, on the local path
        Record(book, 4, 1, 0, image: "System");
        book.Add(new FileOpen(4, null, Decoy, now.AddMilliseconds(-5), FileOpKind.Delete));
        Through(book, m, @"\Device\Mup\;LanmanRedirector\;Z:000000000001a2b3\localhost\guard\1000c000\a.dat", now.AddMilliseconds(-10));

        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.Equal(new[] { m.Pid, agent.Pid, c.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
        Assert.All(o.Parties, p => Assert.True(p.Frozen, p.Note));
        Assert.Equal("主", o.Parties.Single(p => p.Pid == m.Pid).Role);
    }

    [Theory]
    [InlineData(@"\Device\Mup\otherpc\guard\1000c000\a.dat")]
    [InlineData(@"\Device\Mup\localhost\alias\1000c000\a.dat")]
    [InlineData(@"\Device\Mup\;WebDavRedirector\localhost\guard\1000c000\a.dat")]
    public void A_name_that_is_not_converted_waits_to_the_deadline_and_freezes_the_registered_agents(string nt)
    {
        using var kids = new SleepyChildren();
        var (agent, pa) = Child(kids, null); var (m, _) = Child(kids, null);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, agent.Pid, agent.StartFileTime, 1, agent: true, image: TestProcessImage.PathOf(pa)!);
        Record(book, m.Pid, m.StartFileTime, 1);
        Record(book, 4, 1, 0, image: "System");
        book.Add(new FileOpen(4, null, Decoy, now.AddMilliseconds(-5), FileOpKind.Delete));
        Through(book, m, nt, now.AddMilliseconds(-10));

        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        var sw = Stopwatch.StartNew();
        var o = responder.Respond(Decoy, now, null, TimeSpan.FromMilliseconds(200));

        Assert.True(sw.ElapsedMilliseconds >= 180, sw.ElapsedMilliseconds + " ms");
        Assert.Equal(AttributionKind.Unknown, o.Kind);
        var party = Assert.Single(o.Parties);
        Assert.Equal((agent.Pid, StopResponder.RegisteredAgentRole, true), (party.Pid, party.Role, party.Frozen));
        Assert.True(o.AckReasons.HasFlag(AckReason.MainUnknown), o.AckReasons.ToString());
    }

    // B60 plan, review finding [2]: one batch with a touch nobody here made (another PC) and one a local process made: the local one decides.
    [Fact]
    public void A_batch_of_a_remote_touch_and_a_local_one_is_decided_by_the_local_one()
    {
        var now = DateTimeOffset.UtcNow;
        long start = now.AddHours(-1).UtcDateTime.ToFileTimeUtc();
        var book = new AttributionBook();
        Record(book, 1000, start, 1);
        Record(book, 4, start, 0, image: "System");
        book.Add(new FileOpen(4, null, @"C:\guard\remote.dat", now, FileOpKind.Delete));
        book.Add(new FileOpen(1000, start, Decoy, now, FileOpKind.Delete));
        var r = book.Attribute(new[] { (@"C:\guard\remote.dat", now), (Decoy, now) });
        Assert.Equal(AttributionKind.Unique, r.Kind);
        Assert.Equal(1000, Assert.Single(r.Candidates).Pid);
    }
}
