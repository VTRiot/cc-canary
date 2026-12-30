using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B93: looking for the children reads the whole record (about 140 ms for 90,000 records, Debug). It is made once everybody already known (the culprit and its origin) is frozen, not before:
// the culprit waits on the decoy's lock, but what it and the agent run beside it does not.
// Only light processes the test starts itself (cmd.exe waiting on ping) are ever targets.
[Collection("RealFreeze")]
public class B93FreezeFirstTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b93-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static ProcessIdentity Born(SleepyChildren kids, AttributionBook book, ProcessIdentity? parent, bool agent = false)
    {
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(30);
            var p = kids.Start();
            var id = kids.IdentityOf(p);
            if (parent is not null && id.StartFileTime <= parent.Value.StartFileTime) continue;
            book.Add(new ProcessBirth(id, parent?.Pid ?? 1, "cmd.exe", TestProcessImage.PathOf(p), agent ? "cmd /c ping " + Marker : "cmd /c ping"));
            return id;
        }
        throw new InvalidOperationException("could not start a process later than its parent (test setup)");
    }

    [Fact]
    public void The_culprit_and_its_agent_are_frozen_before_anybody_below_them_is_looked_for()
    {
        using var kids = new SleepyChildren();
        var book = new AttributionBook();
        var agent = Born(kids, book, null, agent: true);
        var culprit = Born(kids, book, agent);
        var below = Born(kids, book, culprit);
        var beside = Born(kids, book, agent);
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(culprit.Pid, culprit.StartFileTime, Decoy, now, FileOpKind.Delete));
        var jobs = new List<FreezeJob>();
        HashSet<int>? frozenAtFirstLook = null;
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true) { JobSetup = jobs.Add };
        responder.OsRead = pid =>
        {
            frozenAtFirstLook ??= jobs.Where(j => j.IsFrozenPerOs() == true).SelectMany(j => j.ProcessIds() ?? Array.Empty<int>()).ToHashSet();
            return ProcessProbe.Read(pid);
        };

        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero);

        Assert.NotNull(frozenAtFirstLook);
        Assert.Contains(culprit.Pid, frozenAtFirstLook!);
        Assert.Contains(agent.Pid, frozenAtFirstLook!);
        // the same people in the same order as before
        Assert.Equal(new[] { culprit.Pid, agent.Pid, below.Pid, beside.Pid }, o.Parties.Select(p => p.Pid));
        Assert.All(o.Parties, p => Assert.True(p.Frozen, p.Name + ": " + p.Note));
    }

    // An error stops the answer at the culprit, before anybody was looked for: those below are listed all the same (as not frozen), or the person would not know of them.
    [Fact]
    public void After_an_error_those_below_are_still_listed_as_not_frozen()
    {
        using var kids = new SleepyChildren();
        var book = new AttributionBook();
        var culprit = Born(kids, book, null);
        var below = Born(kids, book, culprit);
        var now = DateTimeOffset.UtcNow;
        book.Add(new FileOpen(culprit.Pid, culprit.StartFileTime, Decoy, now, FileOpKind.Delete));
        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true) { JobSetup = _ => throw new InvalidOperationException("test") };

        var o = responder.Respond(new[] { (Decoy, now) }, null, TimeSpan.Zero);

        Assert.NotNull(o.Error);
        Assert.Equal(new[] { culprit.Pid, below.Pid }, o.Parties.Select(p => p.Pid));
        Assert.All(o.Parties, p => Assert.False(p.Frozen));
    }
}
