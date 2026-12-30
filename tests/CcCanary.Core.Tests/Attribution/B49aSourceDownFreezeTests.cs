using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B49a: when the reader of the history (ETW) is not reading at the start of an answer, the live registered AI agents are frozen as well as whoever the match decided,
// whatever the match says (unique / several / unknown). Written from the design (docs/design/261122_アーキテクチャ設計案.md 171: "記録が欠けた・ETW が死んでいる・不明 -> 登録の AI エージェントを全部", D2, line 84), not from the code.
// The reason the person must acknowledge is MainUnknown, as before. Nothing is added when the reader is reading (the rows keep B44's table).
// The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line. No process of the machine is ever a target.
[Collection("RealFreeze")]
public class B49aSourceDownFreezeTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b49a-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", TestProcessImage.PathOf(c), agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, bool unseen, bool down)
    {
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, unseen, sourceNotReading: down);
    }

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    // row -> (is the unrelated registered agent in the list when the reader reads and nothing is unseen, the reason when the reader reads and nothing is unseen)
    // U1 culprit running, no origin / U4 culprit running, origin ended / U6 culprit ended, no origin / U7 culprit ended, itself a registered agent / U9 culprit and origin ended
    // M1 several, no hole / M3 several, a hole / UK nothing known in the record (the owner is not known)
    private static readonly Dictionary<string, (bool Bystander, AckReason Ack)> Table = new()
    {
        ["U1"] = (false, AckReason.None),
        ["U4"] = (false, AckReason.None),
        ["U6"] = (true, AckReason.MainEndedNoOrigin),
        ["U7"] = (false, AckReason.None),
        ["U9"] = (false, AckReason.None),
        ["M1"] = (false, AckReason.None),
        ["M3"] = (true, AckReason.MainUnknown),
        ["UK"] = (true, AckReason.MainUnknown),
    };

    public static IEnumerable<object[]> Cases() { foreach (var row in Table.Keys) foreach (bool unseen in new[] { false, true }) foreach (bool down in new[] { false, true }) yield return new object[] { row, unseen, down }; }

    [Theory]
    [MemberData(nameof(Cases))]
    public void B49a_1_the_registered_agents_are_added_when_the_reader_is_not_reading_in_every_row_and_the_reason_is_MainUnknown(string row, bool unseen, bool down)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var bystander = kids.Start(); var ib = kids.IdentityOf(bystander);
        Record(book, bystander, ib, true);
        if (row.StartsWith("M"))
        {
            for (int i = 0; i < 2; i++)
            {
                var c = kids.Start(); var ic = kids.IdentityOf(c);
                Record(book, c, ic, false);
                book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
            }
            if (row == "M3") book.AddLoss(new LostInterval(now.AddMilliseconds(-50), now));
        }
        else if (row != "UK")
        {
            var origin = kids.Start(); var culprit = kids.Start();
            var io = kids.IdentityOf(origin); var ic = kids.IdentityOf(culprit);
            bool culpritIsAgent = row == "U7";
            bool hasOrigin = row is "U4" or "U9";
            if (hasOrigin) Record(book, origin, io, true);
            Record(book, culprit, ic, culpritIsAgent, hasOrigin ? io.Pid : 1);
            book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
            if (row is "U6" or "U7" or "U9") KillAndWait(culprit);
            if (row is "U4" or "U9") KillAndWait(origin);
        }

        var o = Ring(book, now, unseen, down);

        var (inList, ack) = Table[row];
        bool expectAgent = inList || unseen || down;
        var agent = o.Parties.FirstOrDefault(p => p.Pid == ib.Pid);
        Assert.Equal(expectAgent, agent is not null);
        if (agent is not null) { Assert.Equal(StopResponder.RegisteredAgentRole, agent.Role); Assert.True(agent.Frozen, agent.Note); }
        Assert.Equal(o.Parties.Count, o.Parties.Select(p => p.Pid).Distinct().Count());   // nobody is listed twice
        Assert.Equal(ack | (down ? AckReason.MainUnknown : AckReason.None) | (unseen ? AckReason.UnseenTouches : AckReason.None), o.AckReasons);
    }

    // a decided culprit that is running: the culprit stays the main party (role), the agents come after it
    [Fact]
    public void B49a_2_a_unique_running_culprit_keeps_its_role_and_the_agents_are_added_after_it_when_the_reader_is_not_reading()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var bystander = kids.Start(); var culprit = kids.Start();
        var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        Record(book, bystander, ib, true); Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, false, true);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        var pids = o.Parties.Select(p => p.Pid).ToList();
        Assert.Equal(new[] { ic.Pid, ib.Pid }, pids);
        Assert.Equal("主", o.Parties[0].Role);
        Assert.Equal(StopResponder.RegisteredAgentRole, o.Parties[1].Role);
        Assert.All(o.Parties, p => Assert.True(p.Frozen, p.Note));
    }

    // no touch at all = no ring to answer: nobody is frozen, whatever the reader does (the other side of the boundary)
    [Fact]
    public void B49a_3_no_touch_and_nothing_unseen_freezes_nobody_even_when_the_reader_is_not_reading()
    {
        using var kids = new SleepyChildren();
        var book = new AttributionBook();
        var bystander = kids.Start(); var ib = kids.IdentityOf(bystander);
        Record(book, bystander, ib, true);
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);

        var o = responder.Respond(Array.Empty<(string Path, DateTimeOffset Time)>(), null, TimeSpan.Zero, sourceNotReading: true);

        Assert.Empty(o.Parties);
    }

    // A4: the agents are found the way they always are: an agent the record says is alive but the OS no longer has is not added; a process that is not a registered agent is not added
    [Fact]
    public void B49a_4_an_agent_that_is_gone_from_the_OS_and_a_process_that_is_not_an_agent_are_not_added()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var live = kids.Start(); var gone = kids.Start(); var plain = kids.Start(); var culprit = kids.Start();
        var il = kids.IdentityOf(live); var ig = kids.IdentityOf(gone); var ip = kids.IdentityOf(plain); var ic = kids.IdentityOf(culprit);
        Record(book, live, il, true); Record(book, gone, ig, true); Record(book, plain, ip, false); Record(book, culprit, ic, false);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(gone);

        var o = Ring(book, now, false, true);

        Assert.Equal(new[] { ic.Pid, il.Pid }.OrderBy(x => x), o.Parties.Select(p => p.Pid).OrderBy(x => x));
    }
}
