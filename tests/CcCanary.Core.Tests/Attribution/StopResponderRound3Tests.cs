using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Tests.Freeze;

namespace CcCanary.Core.Tests.Attribution;

// Review round 3, (d) and (e). The children are light ones this test starts itself (cmd.exe waiting on ping); the registry matches only a marker in their command line.
[Collection("RealFreeze")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class StopResponderRound3Tests
{
    private const string Decoy = @"C:\guard\1000c000\a.dat";
    private const string Marker = "round3-test-agent";
    private static readonly AgentRegistry TestRegistry = new(new[] { new AgentPattern("Test agent", "cmd.exe", Marker) });

    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, @"C:\NoSuchWindowsForTest", Array.Empty<string>());

    private static void Record(AttributionBook book, Process c, ProcessIdentity id, bool agent, int parentPid = 1, bool withImage = true) =>
        book.Add(new ProcessBirth(id, parentPid, "cmd.exe", withImage ? TestProcessImage.PathOf(c) : null, agent ? "cmd /c ping " + Marker : "cmd /c ping"));

    private static void KillAndWait(Process p) { p.Kill(); p.WaitForExit(5000); }

    // (d) the culprit is decided and ended; its origin agent is in the record but ended too. B44: the origin IS known (design 168: 元が分かっていて元も終了 -> the origin's live descendants only),
    // so the unrelated live registered agents are NOT added (before B44 this test expected them frozen; that was the wider guess of the old code). The origin's live descendants: B44FreezeTargetsTests T1/T2.
    [Fact]
    public void Ended_culprit_whose_origin_agent_has_ended_too_does_not_freeze_the_unrelated_registered_agents()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var bystander = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, bystander, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(culprit); KillAndWait(origin);

        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

        Assert.Equal(AttributionKind.Unique, o.Kind);
        // B36 diagnosis (2026-12-16): when this fails, say what the record held (the start times and the parent the table finds)
        string Diag() => "origin " + io.Pid + "@" + io.StartFileTime + " culprit " + ic.Pid + "@" + ic.StartFileTime + " bystander " + ib.Pid + "@" + ib.StartFileTime
            + " | culprit record " + (book.Processes.Find(ic) is { } cr ? "found, parent " + (book.Processes.ParentOf(cr)?.Identity.ToString() ?? "none") : "NOT found")
            + " | ancestors " + string.Join(",", book.Processes.Ancestors(ic).Select(a => a.Pid + "@" + a.Start))
            + " | parties " + string.Join(";", o.Parties.Select(p => p.Pid + ":" + p.Role + ":" + p.Frozen + ":" + p.Note));
        Assert.False(o.Parties.Any(p => p.Pid == ib.Pid || p.Role == StopResponder.RegisteredAgentRole), Diag());   // the unrelated registered agent is not a party
        Assert.False(Assert.Single(o.Parties, p => p.Pid == io.Pid).Frozen);   // the ended origin is listed, not frozen
        Assert.False(Assert.Single(o.Parties, p => p.Pid == ic.Pid).Frozen);
        Assert.Equal(2, o.Parties.Count);
        Assert.Equal(AckReason.None, o.AckReasons);
    }

    // (d) negative: the culprit is still running, only its origin has ended: never widened
    [Fact]
    public void A_running_culprit_with_an_ended_origin_does_not_widen_to_the_agents()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var bystander = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ib = kids.IdentityOf(bystander); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true); Record(book, bystander, ib, true); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));
        KillAndWait(origin);

        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true);
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

        Assert.DoesNotContain(o.Parties, p => p.Pid == ib.Pid);
        Assert.True(Assert.Single(o.Parties, p => p.Pid == ic.Pid).Frozen);
    }

    // (e) the answer fails midway (reading the origin's image path throws): who was frozen before it is still in the outcome, and so is the one it did not reach
    [Fact]
    public void An_error_midway_still_lists_the_ones_already_frozen_and_the_ones_not_reached()
    {
        using var kids = new SleepyChildren();
        var origin = kids.Start(); var culprit = kids.Start();
        var io = kids.IdentityOf(origin); var ic = kids.IdentityOf(culprit);
        var now = DateTimeOffset.UtcNow;
        var book = new AttributionBook();
        Record(book, origin, io, true, withImage: false); Record(book, culprit, ic, false, io.Pid);
        book.Add(new FileOpen(ic.Pid, ic.StartFileTime, Decoy, now, FileOpKind.Delete));

        using var responder = new StopResponder(book, Policy(), TestRegistry, killOnClose: true,
            imagePathOf: pid => pid == io.Pid ? throw new InvalidOperationException("image path unreadable (test)") : null);
        var o = responder.Respond(Decoy, now, null, TimeSpan.Zero);

        Assert.NotNull(o.Error);
        Assert.Contains("image path unreadable", o.Error);
        var c = Assert.Single(o.Parties, p => p.Pid == ic.Pid);
        Assert.True(c.Frozen, c.Note);                       // frozen before the error: it is in the list, with the freeze confirmed
        var og = Assert.Single(o.Parties, p => p.Pid == io.Pid);
        Assert.False(og.Frozen);                             // the one the error stopped at: listed, never claimed frozen
        Assert.False(string.IsNullOrEmpty(og.Note));
        // and the person can settle the one that was frozen (it is a member of a job of the responder)
        var ended = responder.Terminate(new[] { new ProcessIdentity(ic.Pid, ic.StartFileTime) });
        Assert.True(Assert.Single(ended).Done);
    }
}
