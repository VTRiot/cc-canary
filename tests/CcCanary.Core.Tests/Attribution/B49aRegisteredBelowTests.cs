using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// B49a fix 1: a live registered AI agent that is put in the list in the registered-agent role first (the source of the history is not reading, unseen touches,
// or the owner has ended and the record names no origin) hid what lies below it from the walk below the owner / the origin: the walk skipped it as "already in the list" and, when it was its turn, did not walk below it.
// The design (docs/design/261122_アーキテクチャ設計案.md 166, 168, 171, 176): the live descendants of the owner and of its origin are frozen whatever else is added; an agent that is below the owner or the origin in the record is one of them
// (judged as a descendant, walked below as one); an agent that is not below them is only the registered-agent addition (its own children are not looked at: "do not widen by guessing").
// The tree labels: P = the owner (running or ended), O = the origin AI agent, A = a registered agent below, D = a plain process below, C = a plain process below A, B = an unrelated registered agent, CB = a plain process below B.
// The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in the record. No process of the machine is ever a target.
[Collection("RealFreeze")]
public class B49aRegisteredBelowTests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "b49af1-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });
    private const string HostImage = @"C:\Windows\System32\conhost.exe";   // the record's image path decides the name the policy and the registry see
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

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    private static StopOutcome Ring(AttributionBook book, DateTimeOffset at, bool unseen, bool down, AgentRegistry? registry = null)
    {
        using var responder = new StopResponder(book, Policy(), registry ?? TestRegistry, killOnClose: true);
        return responder.Respond(new[] { (Decoy, at) }, null, TimeSpan.Zero, unseen, sourceNotReading: down);
    }

    public enum Shape { OwnerRunning, OriginKnownOwnerEnded, OwnerEndedNoOrigin, DescendantFirst }

    /// <summary>Builds the same process tree for a shape (the labels above), rings once with the given state of the source, and returns the labels listed, with their party.</summary>
    private static (StopOutcome O, Dictionary<string, StoppedParty> ByLabel) Run(Shape shape, bool unseen, bool down)
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var ids = new Dictionary<string, ProcessIdentity>();
        var procs = new Dictionary<string, Process>();
        void Make(string label, ProcessIdentity? after, int parentPid, bool agent = false)
        {
            var (p, id) = Born(kids, after);
            procs[label] = p; ids[label] = id; Record(book, p, id, parentPid, agent);
        }
        // the unrelated registered agent and what is under it (not below the owner or the origin in the record)
        Make("B", null, 1, true); Make("CB", ids["B"], ids["B"].Pid);
        switch (shape)
        {
            case Shape.OwnerRunning:             // P -> A -> C
                Make("P", null, 1); Make("A", ids["P"], ids["P"].Pid, true); Make("C", ids["A"], ids["A"].Pid);
                break;
            case Shape.OriginKnownOwnerEnded:    // O -> P (ended), O -> A -> C
                Make("O", null, 1, true); Make("P", ids["O"], ids["O"].Pid); Make("A", ids["O"], ids["O"].Pid, true); Make("C", ids["A"], ids["A"].Pid);
                KillAndWait(procs["P"]);
                break;
            case Shape.OwnerEndedNoOrigin:       // P (ended, no agent above) -> A -> C
                Make("P", null, 1); Make("A", ids["P"], ids["P"].Pid, true); Make("C", ids["A"], ids["A"].Pid);
                KillAndWait(procs["P"]);
                break;
            case Shape.DescendantFirst:          // P -> D -> A -> C (D is found by the walk after A was put in the list as a registered agent)
                Make("P", null, 1); Make("D", ids["P"], ids["P"].Pid); Make("A", ids["D"], ids["D"].Pid, true); Make("C", ids["A"], ids["A"].Pid);
                break;
        }
        book.Add(new FileOpen(ids["P"].Pid, ids["P"].StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, unseen, down);
        var by = new Dictionary<string, StoppedParty>();
        foreach (var (label, id) in ids) { var p = o.Parties.FirstOrDefault(x => x.Pid == id.Pid); if (p is not null) by[label] = p; }
        return (o, by);
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (Shape s in Enum.GetValues<Shape>())
            foreach (bool unseen in new[] { false, true })
                foreach (bool down in new[] { false, true })
                    yield return new object[] { s, unseen, down };
    }

    // H1-H4, H5 (the shapes: owner running / origin known and owner ended / owner ended with no origin (the registry is added even when the source reads) / the registered agent put in before the descendant that leads to it)
    // x unseen x source not reading: the plain process under the registered agent that is below the owner (or the origin) is frozen as a descendant; so is the agent; the unrelated agent is frozen only as the registered-agent addition and nothing under it is looked at.
    [Theory]
    [MemberData(nameof(Cases))]
    public void H1_to_H5_what_is_below_a_registered_agent_that_is_below_the_owner_or_origin_is_frozen_whatever_the_state_of_the_source(Shape shape, bool unseen, bool down)
    {
        var (o, by) = Run(shape, unseen, down);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        Assert.True(by.TryGetValue("A", out var a), "A is a party");
        Assert.Equal(StopResponder.DescendantRole, a!.Role);
        Assert.True(a.Frozen, a.Note);
        Assert.True(by.TryGetValue("C", out var c), "C (below A) is a party");
        Assert.Equal(StopResponder.DescendantRole, c!.Role);
        Assert.True(c.Frozen, c.Note);
        Assert.False(by.ContainsKey("CB"), "what is below an unrelated registered agent is never looked at");
        bool registryAdded = unseen || down || shape == Shape.OwnerEndedNoOrigin;
        Assert.Equal(registryAdded, by.ContainsKey("B"));
        if (registryAdded) { Assert.Equal(StopResponder.RegisteredAgentRole, by["B"].Role); Assert.True(by["B"].Frozen, by["B"].Note); }
        Assert.Equal(o.Parties.Count, o.Parties.Select(p => p.Pid).Distinct().Count());   // nobody is listed twice
    }

    // The plan item 4: the same tree, only the state of the source changed: whoever is frozen when the source reads is frozen when it does not, and the registered agent (the unrelated one) is added.
    [Theory]
    [InlineData(Shape.OwnerRunning)]
    [InlineData(Shape.OriginKnownOwnerEnded)]
    [InlineData(Shape.DescendantFirst)]
    public void H1_the_parties_when_the_source_is_not_reading_contain_the_parties_when_it_reads_and_the_registered_agent_is_added(Shape shape)
    {
        var (reading, byReading) = Run(shape, false, false);
        var (down, byDown) = Run(shape, false, true);

        var readLabels = byReading.Where(kv => kv.Value.Frozen).Select(kv => kv.Key).ToHashSet();
        var downLabels = byDown.Where(kv => kv.Value.Frozen).Select(kv => kv.Key).ToHashSet();
        Assert.Contains("C", readLabels);
        Assert.True(readLabels.IsSubsetOf(downLabels), "reading: " + string.Join(",", readLabels) + " / not reading: " + string.Join(",", downLabels));
        Assert.True(downLabels.Contains("B") && !readLabels.Contains("B"));
    }

    // H5: more than one candidate (not unique): the walk below is not made, and so nothing below a registered agent is added (unchanged).
    // H6: the registered agent below the owner is judged as a descendant: a host window (not frozen as something found on the way) that is a registered agent under the owner is not frozen; the same one that is not under the owner is.
    [Fact]
    public void H6_a_registered_agent_below_the_owner_is_judged_as_a_descendant_and_an_unrelated_one_as_the_registered_agent_addition()
    {
        using var kids = new SleepyChildren();
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        var (b, ib) = Born(kids); var (cb, icb) = Born(kids, ib);
        var (p, ip) = Born(kids); var (h, ih) = Born(kids, ip); var (c, ic) = Born(kids, ih);
        Record(book, b, ib, 1, true, HostImage); Record(book, cb, icb, ib.Pid);
        Record(book, p, ip, 1); Record(book, h, ih, ip.Pid, true, HostImage); Record(book, c, ic, ih.Pid);
        book.Add(new FileOpen(ip.Pid, ip.StartFileTime, Decoy, now, FileOpKind.Delete));

        var o = Ring(book, now, false, true, HostRegistry);

        var below = Assert.Single(o.Parties, x => x.Pid == ih.Pid);
        Assert.Equal(StopResponder.DescendantRole, below.Role);
        Assert.False(below.Frozen);
        Assert.Contains("ProtectedHostWindow", below.Note);
        Assert.DoesNotContain(o.Parties, x => x.Pid == ic.Pid);   // nothing is looked below one that is not frozen
        var unrelated = Assert.Single(o.Parties, x => x.Pid == ib.Pid);
        Assert.Equal(StopResponder.RegisteredAgentRole, unrelated.Role);
        Assert.True(unrelated.Frozen, unrelated.Note);
        Assert.DoesNotContain(o.Parties, x => x.Pid == icb.Pid);
    }
}
