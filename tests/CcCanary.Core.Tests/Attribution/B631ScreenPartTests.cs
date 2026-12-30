using System.Diagnostics;
using System.Text.Json;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B63-1: the real conhost.exe below the culprit is marked as a part of the console window (the screen does not list it). All four conditions must hold.
// The processes are this test's own cmd.exe waiting on ping; the record says which of them is "conhost.exe" (name and path are what the record says; nothing real is called conhost).
[Collection("RealFreeze")]
public class B631ScreenPartTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b631-test-agent";
    private const string Conhost = @"C:\Windows\System32\conhost.exe";

    private static FreezeExclusionPolicy Policy(params string[] selfDirs) =>
        new(Environment.ProcessId, selfDirs.Length > 0 ? selfDirs : new[] { AppContext.BaseDirectory }, @"C:\Windows", Array.Empty<string>());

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

    private static void Record(AttributionBook book, ProcessIdentity id, int parentPid, string? path, string name = "cmd.exe", string? commandLine = null, bool unconfirmed = false) =>
        book.Add(new ProcessBirth(id, parentPid, name, path, commandLine ?? "cmd /c ping", Unconfirmed: unconfirmed));

    private static StopOutcome Ring(AttributionBook book, ProcessIdentity culprit, FreezeExclusionPolicy? policy = null, AgentRegistry? agents = null, Action<StopResponder>? setup = null, Func<int, string?>? imagePathOf = null)
    {
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(culprit.Pid, culprit.StartFileTime, Decoy, now, FileOpKind.Delete));
        using var responder = new StopResponder(book, policy ?? Policy(), agents ?? new AgentRegistry(Array.Empty<AgentPattern>()), killOnClose: true, imagePathOf: imagePathOf);
        setup?.Invoke(responder);
        return responder.Respond(Decoy, now, null, TimeSpan.Zero);
    }

    private static StoppedParty Party(StopOutcome o, ProcessIdentity id) => Assert.Single(o.Parties, p => p.Pid == id.Pid);

    /// <summary>A culprit with one child that the record calls what the arguments say.</summary>
    private static (StoppedParty Row, StopOutcome O) OneChild(string? path, string name = "conhost.exe", FreezeExclusionPolicy? policy = null, Func<int, string?>? imagePathOf = null)
    {
        using var kids = new SleepyChildren();
        var (_, im) = Born(kids); var (_, ic) = Born(kids, im);
        var book = new AttributionBook();
        Record(book, im, 1, @"C:\x\cmd.exe");
        Record(book, ic, im.Pid, path, name);
        var o = Ring(book, im, policy, imagePathOf: imagePathOf);
        return (Party(o, ic), o);
    }

    [Theory]
    [InlineData(Conhost)]
    [InlineData(@"c:\WINDOWS\system32\CONHOST.EXE")]
    public void The_real_conhost_below_the_culprit_with_nothing_under_it_is_marked_and_still_returned(string path)
    {
        var (row, o) = OneChild(path);
        Assert.True(row.IsScreenPart, row.Note);
        Assert.Equal(StopResponder.DescendantRole, row.Role);
        Assert.False(row.Frozen);
        Assert.Equal("not frozen: ProtectedHostWindow", row.Note);
        Assert.Equal(2, o.Parties.Count);
        Assert.Single(o.Parties, p => !p.IsScreenPart);   // the culprit is not
    }

    [Fact]
    public void The_path_read_from_the_OS_when_the_record_has_none_counts_the_same()
    {
        var (row, _) = OneChild(null, imagePathOf: _ => Conhost);
        Assert.True(row.IsScreenPart, row.Note);
    }

    // condition 1: the verdict is ProtectedHostWindow (here it is "CC Canary itself": the policy's own folder is System32)
    [Fact]
    public void Another_verdict_is_not_marked()
    {
        var (row, _) = OneChild(Conhost, policy: Policy(@"C:\Windows\System32"));
        Assert.Equal("not frozen: ProtectedSelf", row.Note);
        Assert.False(row.IsScreenPart);
    }

    // condition 2: the role is 子孫. The only other role judged like something found on the way is the AI agent above the culprit. It normally has the culprit as its child (condition 4 would hide this one),
    // so both are recorded as born at the same moment of the history's clock: the record still names it as the parent (the origin), and lists no child under it (a child must begin strictly after its parent).
    [Fact]
    public void Another_role_is_not_marked()
    {
        using var kids = new SleepyChildren();
        var (_, io) = Born(kids); var (_, im) = Born(kids, io);
        var book = new AttributionBook();
        var sameMoment = DateTimeOffset.FromFileTime(io.StartFileTime);
        book.Add(new ProcessBirth(io, 1, "conhost.exe", Conhost, "conhost " + Marker, sameMoment));
        book.Add(new ProcessBirth(im, io.Pid, "cmd.exe", @"C:\x\cmd.exe", "cmd /c ping", sameMoment));
        Assert.False(book.Processes.Children().ContainsKey(io));   // condition 4 holds: what follows is condition 2 alone
        var o = Ring(book, im, agents: new AgentRegistry(new[] { new AgentPattern("Test agent", "conhost.exe", Marker) }));
        var row = Party(o, io);
        Assert.Equal("元のエージェント", row.Role);
        Assert.Equal("not frozen: ProtectedHostWindow", row.Note);
        Assert.False(row.IsScreenPart);
    }

    // condition 3: the name is conhost.exe AND the path is System32's own conhost.exe
    [Theory]
    [InlineData("conhost.exe", @"C:\Users\x\conhost.exe")]
    [InlineData("conhost.exe", @"C:\Windows\SysWOW64\conhost.exe")]
    [InlineData("conhost.exe", @"C:\Windows\System32\sub\conhost.exe")]
    [InlineData("conhost.exe", null)]   // the place is not known
    [InlineData("OpenConsole.exe", @"C:\Windows\System32\OpenConsole.exe")]   // another of the host window names
    public void Another_name_or_place_is_not_marked(string name, string? path)
    {
        var (row, _) = OneChild(path, name, imagePathOf: _ => null);
        Assert.Equal("not frozen: ProtectedHostWindow", row.Note);
        Assert.False(row.IsScreenPart);
    }

    // condition 4: the record has no child under it, neither a running one nor one that has ended
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_conhost_with_a_child_in_the_record_is_not_marked(bool childEnded)
    {
        using var kids = new SleepyChildren();
        var (_, im) = Born(kids); var (_, ic) = Born(kids, im); var (g, ig) = Born(kids, ic);
        var book = new AttributionBook();
        Record(book, im, 1, @"C:\x\cmd.exe");
        Record(book, ic, im.Pid, Conhost, "conhost.exe");
        Record(book, ig, ic.Pid, @"C:\x\cmd.exe");
        if (childEnded) { g.Kill(); g.WaitForExit(5000); book.End(new ProcessDeath(ig.Pid, ig.StartFileTime, DateTimeOffset.UtcNow)); }
        var o = Ring(book, im);
        var row = Party(o, ic);
        Assert.Equal("not frozen: ProtectedHostWindow", row.Note);
        Assert.False(row.IsScreenPart);
    }

    // each conhost of one answer is judged by its own children
    [Fact]
    public void Two_conhosts_in_one_answer_are_judged_one_by_one()
    {
        using var kids = new SleepyChildren();
        var (_, im) = Born(kids); var (_, ia) = Born(kids, im); var (_, ib) = Born(kids, ia); var (_, ig) = Born(kids, ib);
        var book = new AttributionBook();
        Record(book, im, 1, @"C:\x\cmd.exe");
        Record(book, ia, im.Pid, Conhost, "conhost.exe");
        Record(book, ib, im.Pid, Conhost, "conhost.exe");
        Record(book, ig, ib.Pid, @"C:\x\cmd.exe");
        var o = Ring(book, im);
        Assert.True(Party(o, ia).IsScreenPart);
        Assert.False(Party(o, ib).IsScreenPart);
    }

    // KnownChildless is Children() for one process: the same answer for every process of a record with PIDs used again, parents that had ended, equal births and ends, births told twice (another parent the second time),
    // and records that were dropped (the retention). A process that is not in the record is never "known".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KnownChildless_answers_as_the_map_of_children_does(bool dropped)
    {
        var rnd = new Random(631);
        int childless = 0, parents = 0, gone = 0;
        for (int round = 0; round < (dropped ? 200 : 2000); round++)
        {
            var table = new ProcessTable();
            var ids = new List<ProcessIdentity>();
            long t0 = DateTime.UtcNow.AddMinutes(-5).ToFileTimeUtc();
            for (int i = 0; i < 25; i++)
            {
                var id = i > 0 && rnd.Next(6) == 0 ? ids[rnd.Next(ids.Count)]   // told twice
                    : new ProcessIdentity(rnd.Next(1, 9), t0 + rnd.Next(0, 6) * 40 * TimeSpan.TicksPerMillisecond);   // few start times: two lives of a PID often share the pair (B51 fix 1 [3])
                DateTimeOffset? frame = rnd.Next(2) == 0 ? DateTimeOffset.FromFileTime(id.StartFileTime + rnd.Next(-3, 20) * 40 * TimeSpan.TicksPerMillisecond) : null;
                table.Add(new ProcessBirth(id, rnd.Next(0, 9), "p.exe", null, null, frame));
                if (rnd.Next(2) == 0) table.End(new ProcessDeath(id.Pid, id.StartFileTime, DateTimeOffset.FromFileTime(id.StartFileTime + rnd.Next(0, 20) * 40 * TimeSpan.TicksPerMillisecond)));
                ids.Add(id);
            }
            if (dropped)
            {
                // an end on the events' clock an hour later moves "now", and the 4096th birth after that makes the table drop what ended long before (the retention)
                var late = new ProcessIdentity(5000, t0 + TimeSpan.TicksPerHour);
                table.Add(new ProcessBirth(late, 0, "late.exe", null, null, DateTimeOffset.FromFileTime(late.StartFileTime)));
                for (int i = 0; i < 4096; i++) table.Add(new ProcessBirth(late, 0, "late.exe", null, null, DateTimeOffset.FromFileTime(late.StartFileTime)));
            }
            ids.Add(new ProcessIdentity(3, 1));   // never in the record
            Assert.True(table.NamedAsParentAgreesForTest());
            var map = table.Children();
            foreach (var id in ids)
            {
                bool known = table.KnownChildless(id), inRecord = table.Find(id) is not null;
                Assert.Equal(inRecord && !map.ContainsKey(id), known);
                if (!inRecord) gone++; else if (known) childless++; else parents++;
            }
        }
        Assert.True(childless > 100 && parents > 100 && gone >= 200, "the records made here do not cover the answers: " + childless + " / " + parents + " / " + gone);
    }

    // another answer holds the record: not waited for (not marked), and told again once it is free
    [Fact]
    public void KnownChildless_does_not_wait_for_a_record_that_is_held()
    {
        var table = new ProcessTable();
        var id = new ProcessIdentity(7, DateTime.UtcNow.AddMinutes(-1).ToFileTimeUtc());
        table.Add(new ProcessBirth(id, 1, "conhost.exe", null, null));
        bool? known = null; bool done = false;
        table.WhileHeldForTest(() =>
        {
            var other = new Thread(() => known = table.KnownChildless(id)); other.Start();
            done = other.Join(5000);   // the record is held all this time
        });
        Assert.True(done, "it waited for the record");
        Assert.False(known);
        Assert.True(table.KnownChildless(id));
    }

    // two lives of one PID with the same OS start time (B51 fix 1 [3]), the later one told again with an earlier frame: a child of the older life is not the later one's
    [Fact]
    public void A_child_of_an_older_life_with_the_same_pair_is_not_counted()
    {
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);
        var pair = new ProcessIdentity(7, t0.UtcDateTime.ToFileTimeUtc());
        ProcessBirth Life(int frameMs) => new(pair, 1, "conhost.exe", null, null, t0.AddMilliseconds(frameMs));
        var table = new ProcessTable();
        table.Add(Life(100)); table.End(new ProcessDeath(7, pair.StartFileTime, t0.AddMilliseconds(150)));
        table.Add(Life(200)); table.Add(Life(50));
        table.Add(new ProcessBirth(new ProcessIdentity(8, pair.StartFileTime + 1), 7, "x.exe", null, null, t0.AddMilliseconds(125)));
        Assert.False(table.Children().ContainsKey(pair));
        Assert.True(table.KnownChildless(pair));
    }

    // the four branches before the verdict: none of their rows is marked
    [Theory]
    [InlineData("unconfirmed", "identity could not be confirmed")]
    [InlineData("ended", "already ended")]
    [InlineData("other start", "(start time differs)")]
    [InlineData("changed since found", "differs from when it was found")]
    public void A_row_that_stops_before_the_verdict_is_not_marked(string how, string note)
    {
        using var kids = new SleepyChildren();
        var (_, im) = Born(kids); var (c, ic) = Born(kids, im);
        var recorded = how == "other start" ? new ProcessIdentity(ic.Pid, ic.StartFileTime + TimeSpan.TicksPerSecond) : ic;
        var book = new AttributionBook();
        Record(book, im, 1, @"C:\x\cmd.exe");
        Record(book, recorded, im.Pid, Conhost, "conhost.exe", unconfirmed: how == "unconfirmed");
        if (how == "ended") { c.Kill(); c.WaitForExit(5000); }
        var o = Ring(book, im, setup: r =>
        {
            // what the walk is told about the child (the freeze then reads the OS itself)
            if (how is "ended" or "other start") r.OsRead = pid => (IdentityCheck.Same, recorded);
            if (how == "changed since found") r.OsRead = pid => (IdentityCheck.Same, new ProcessIdentity(ic.Pid, ic.StartFileTime + 1));
        });
        var row = Party(o, ic);
        Assert.Contains(note, row.Note);
        Assert.False(row.IsScreenPart);
    }

    [Fact]
    public void The_mark_is_neither_in_the_records_nor_on_the_pipe()
    {
        var row = new StoppedParty("conhost.exe", 1, DateTimeOffset.UtcNow, StopResponder.DescendantRole, false, "n") { IsScreenPart = true };
        var status = new StatusResponse(OverallState.S5Alert, ServiceCondition.Alert, TrayIcon.Alert, Array.Empty<PlaceStatus>(), "t", DateTimeOffset.UtcNow, new[] { row });
        foreach (var json in new[] { JsonSerializer.Serialize(row), JsonSerializer.Serialize(status, IpcProtocol.Json) })
        {
            Assert.Contains("conhost.exe", json);
            Assert.DoesNotContain("ScreenPart", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("conhost.exe", Conhost, true)]
    [InlineData("CONHOST.EXE", "c:/windows/SYSTEM32/conhost.exe", true)]
    [InlineData("other.exe", Conhost, false)]
    [InlineData("conhost.exe", @"C:\Windows\System32\other.exe", false)]
    [InlineData("conhost.exe", "conhost.exe", false)]
    [InlineData("conhost.exe", null, false)]
    public void The_policy_knows_the_real_conhost(string name, string? path, bool expected) => Assert.Equal(expected, Policy().IsSystemConhost(name, path));

    [Fact]
    public void This_machines_policy_takes_System32_from_the_OS()
        => Assert.True(FreezeExclusionPolicy.ForThisMachine().IsSystemConhost("conhost.exe", Path.Combine(Environment.SystemDirectory, "conhost.exe")));
}
