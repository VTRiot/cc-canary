using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

public class StopTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static FreezeExclusionPolicy Policy(int selfPid) => new(selfPid, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private static EngineOptions Opt(TempDir t, FakeSource src, FreezeExclusionPolicy? pol = null, TimeSpan? wait = null)
        => new(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, pol ?? Policy(Environment.ProcessId), JobKillOnClose: true, AttributionWait: wait ?? TimeSpan.FromSeconds(3));

    private static WatchEngine Started(EngineOptions o, string place)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        return e;
    }

    private static string FirstHeadFile(EngineOptions o, string place)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel);
    }

    private static string NthHeadFile(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    private static int RingCount(EngineOptions o) =>
        RestartInP6Tests.RingLines(o).Length;   // read with sharing allowed: the service may be appending at this moment

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);

    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");

    private static ProcessBirth Born(ProcessIdentity id, int parent, string image) => new(id, parent, image, null, null);

    private static FileOpen Del(Process p, string decoy) => new(p.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete);

    /// <summary>True when every thread of the process is seen stopped (suspended).</summary>
    private static bool IsFrozen(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    [Fact]
    public void A_ring_with_one_culprit_in_the_record_freezes_that_child_and_the_status_and_ring_line_say_so()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);

        var sleeper = kids.Sleeper();
        var id = Id(sleeper);
        src.Emit(Born(id, Environment.ProcessId, "ping.exe"));
        src.Emit(Del(sleeper, decoy));
        kids.Delete(decoy);   // what really rings the decoy; the record says it was the sleeper (the test's own account of the history)

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0), "nobody was stopped");
        var s = Status(e);
        var party = Assert.Single(s.Stopped!);
        Assert.Equal("Unique", s.Attribution);
        Assert.Equal(sleeper.Id, party.Pid);
        Assert.Equal("主", party.Role);
        Assert.True(party.Frozen, party.Note);
        Assert.Equal(DateTimeOffset.FromFileTime(id.StartFileTime), party.StartedAt);
        Assert.Equal("PING.EXE", party.Name, ignoreCase: true);
        Assert.True(IsFrozen(sleeper), "the OS does not show the child stopped");

        Assert.True(Wait.Until(() => RestartInP6Tests.RingLines(o).Length > 0));   // RingLines gives only lines that reached the writer's newline
        var rec = System.Text.Json.JsonSerializer.Deserialize<RingRecord>(RestartInP6Tests.RingLines(o).First())!;
        Assert.Equal("Unique", rec.Attribution);
        Assert.Equal(sleeper.Id, Assert.Single(rec.Stopped!).Pid);
    }

    [Fact]
    public void A_later_ring_of_the_same_frozen_culprit_is_recorded_but_not_listed_twice_and_a_new_culprit_is_added()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string a = NthHeadFile(o, place, 0), b = NthHeadFile(o, place, 1), c = NthHeadFile(o, place, 2);

        var first = kids.Sleeper();
        src.Emit(Born(Id(first), Environment.ProcessId, "ping.exe"));
        src.Emit(Del(first, a));
        kids.Delete(a);
        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0), "nobody was stopped: attribution=" + Status(e).Attribution + " rings=" + RingCount(o) + " notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => RingCount(o) == 1));
        Assert.True(IsFrozen(first));

        // The same culprit goes on to the next decoy: a second ring line, the same single entry in the list, still frozen.
        src.Emit(Del(first, b));
        kids.Delete(b);
        Assert.True(Wait.Until(() => RingCount(o) == 2), "the second decoy did not ring while the place was P6");
        Thread.Sleep(300);
        var one = Assert.Single(Status(e).Stopped!);
        Assert.Equal(first.Id, one.Pid);
        Assert.True(one.Frozen, one.Note);
        Assert.True(IsFrozen(first));

        // Somebody else goes on: added to the list and frozen; the first one is still listed once.
        var second = kids.Sleeper();
        src.Emit(Born(Id(second), Environment.ProcessId, "ping.exe"));
        src.Emit(Del(second, c));
        kids.Delete(c);
        Assert.True(Wait.Until(() => Status(e).Stopped?.Count == 2), "the new culprit was not added: attribution=" + Status(e).Attribution + " listed=" + string.Join(",", Status(e).Stopped!.Select(p => p.Pid + (p.Frozen ? "F" : "-") + p.Note)) + " rings=" + RingCount(o) + " notes=" + string.Join(" | ", e.Notes));
        var parties = Status(e).Stopped!;
        Assert.Equal(new[] { first.Id, second.Id }, parties.Select(p => p.Pid));
        Assert.All(parties, p => Assert.True(p.Frozen, p.Note));
        Assert.True(IsFrozen(second));
        Assert.True(Wait.Until(() => RingCount(o) == 3));
    }

    [Fact]
    public void The_origin_agent_above_the_culprit_is_frozen_too_but_a_terminal_is_not_taken()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);

        var agent = kids.Sleeper();      // stands for claude.exe in the record
        var culprit = kids.Sleeper();
        var bystander = kids.Sleeper();  // stands for a terminal above the agent
        src.Emit(Born(Id(bystander), 1, "WindowsTerminal.exe"));
        src.Emit(Born(Id(agent), bystander.Id, "claude.exe"));
        src.Emit(Born(Id(culprit), agent.Id, "rm.exe"));
        src.Emit(Del(culprit, decoy));
        kids.Delete(decoy);

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count >= 2), "the culprit and the agent were not both listed");
        var parties = Status(e).Stopped!;
        Assert.Equal(new[] { "主", "元のエージェント" }, parties.Select(p => p.Role));
        Assert.All(parties, p => Assert.True(p.Frozen, p.Note));
        Assert.True(IsFrozen(culprit));
        Assert.True(IsFrozen(agent));
        Assert.False(IsFrozen(bystander));
    }

    [Fact]
    public void A_culprit_the_policy_protects_is_listed_but_never_frozen()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var sleeper = kids.Sleeper();
        var o = Opt(t, src, Policy(Environment.ProcessId));   // the culprit is named like a system part (csrss.exe) that the policy protects; CC Canary's own requests are left out earlier, so "protected" is tested with another kind
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);

        src.Emit(Born(Id(sleeper), 1, "csrss.exe"));
        src.Emit(Del(sleeper, decoy));
        kids.Delete(decoy);

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0));
        var party = Assert.Single(Status(e).Stopped!);
        Assert.False(party.Frozen);
        Assert.Contains("ProtectedSystem", party.Note);
        Assert.False(IsFrozen(sleeper));
        Assert.False(sleeper.HasExited);
    }

    [Fact]
    public void A_record_that_arrives_late_still_names_the_culprit()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);
        var sleeper = kids.Sleeper();
        src.Emit(Born(Id(sleeper), 1, "ping.exe"));

        var when = DateTimeOffset.UtcNow;  // the time the request happened; the record about it reaches us later
        kids.Delete(decoy);
        Thread.Sleep(400);                 // the ring is already waiting for the record
        src.Emit(new FileOpen(sleeper.Id, null, decoy, when, FileOpKind.Delete));

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0), "the late record was not used");
        Assert.True(Assert.Single(Status(e).Stopped!).Frozen);
        Assert.True(IsFrozen(sleeper));
    }

    [Fact]
    public void When_the_record_never_names_anyone_the_result_is_unknown_and_nobody_is_frozen()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, wait: TimeSpan.FromMilliseconds(300));
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);
        var bystander = kids.Sleeper();
        src.Emit(Born(Id(bystander), 1, "ping.exe"));

        kids.Delete(decoy);
        Assert.True(Wait.Until(() => Status(e).Attribution == "Unknown"), "the ring was not answered as unknown");
        Assert.Empty(Status(e).Stopped!);
        Assert.False(IsFrozen(bystander));
        Assert.Equal(OverallState.S5Alert, Status(e).Overall);   // still an alert
    }

    [Fact]
    public void A_hole_in_the_history_over_the_ring_is_unknown_at_once_and_nobody_is_frozen_but_a_hole_far_away_changes_nothing()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src, wait: TimeSpan.FromSeconds(8));   // a long deadline: an answer well before it shows the hole was not waited for
        string place = t.Sub("place");
        using var e = Started(o, place);
        string a = NthHeadFile(o, place, 0), b = NthHeadFile(o, place, 1);
        var bystander = kids.Sleeper();
        var culprit = kids.Sleeper();
        src.Emit(Born(Id(bystander), 1, "ping.exe"));
        src.Emit(Born(Id(culprit), 1, "ping.exe"));

        // A stretch the source may have missed (it covers the ring's window) while one request is seen: without the hole this is "unique" and the culprit would be frozen.
        var now = DateTimeOffset.UtcNow;
        src.Emit(new LostInterval(now.AddSeconds(-5), now.AddSeconds(60)));
        src.Emit(Del(culprit, a));
        kids.Delete(a);

        Assert.True(Wait.Until(() => Status(e).Attribution == "Unknown", 3000), "the ring was not answered as unknown at once (attribution=" + Status(e).Attribution + ")");
        Assert.Empty(Status(e).Stopped!);
        Assert.False(IsFrozen(culprit));
        Assert.False(IsFrozen(bystander));
        Assert.True(Wait.Until(() => RingCount(o) == 1));
        var rec = System.Text.Json.JsonSerializer.Deserialize<RingRecord>(RestartInP6Tests.RingLines(o).First())!;   // RingCount == 1 above counted only complete lines
        Assert.Equal("Unknown", rec.Attribution);
        Assert.Null(rec.Stopped);
    }

    [Fact]
    public void A_hole_that_ended_long_before_the_ring_leaves_the_culprit_unique_and_frozen()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);
        var sleeper = kids.Sleeper();
        src.Emit(Born(Id(sleeper), Environment.ProcessId, "ping.exe"));
        var now = DateTimeOffset.UtcNow;
        src.Emit(new LostInterval(now.AddMinutes(-30), now.AddMinutes(-29)));   // far before the window
        src.Emit(Del(sleeper, decoy));
        kids.Delete(decoy);

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0), "nobody was stopped: attribution=" + Status(e).Attribution);
        Assert.Equal("Unique", Status(e).Attribution);
        Assert.True(Assert.Single(Status(e).Stopped!).Frozen);
        Assert.True(IsFrozen(sleeper));
    }

    [Fact]
    public void What_the_source_says_in_words_is_kept_among_the_notes()
    {
        using var t = new TempDir();
        var src = new FakeSource();
        var o = Opt(t, src);
        using var e = Started(o, t.Sub("place"));
        src.EmitProblem("the OS dropped 3 event(s) (test)");
        Assert.Contains(e.Notes, n => n.Contains("the OS dropped 3 event(s) (test)"));
    }

    [Fact]
    public void A_pid_whose_start_time_is_not_the_recorded_one_is_not_touched()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = FirstHeadFile(o, place);
        var sleeper = kids.Sleeper();
        var real = Id(sleeper);
        // The record says: this PID, but a process that started an hour earlier (the PID was reused by the sleeper since).
        var other = new ProcessIdentity(real.Pid, real.StartFileTime - TimeSpan.FromHours(1).Ticks);
        src.Emit(Born(other, 1, "old.exe"));
        src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        kids.Delete(decoy);

        Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0));
        var party = Assert.Single(Status(e).Stopped!);
        Assert.False(party.Frozen);
        Assert.Contains("PID", party.Note);
        Assert.False(IsFrozen(sleeper));
    }

    [Fact]
    public void A_source_that_cannot_start_is_noted_and_the_service_goes_on_without_freezing()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource { ThrowOnStart = true };
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        Assert.Contains(e.Notes, n => n.Contains("cannot be read"));
        string decoy = FirstHeadFile(o, place);
        kids.Delete(decoy);
        Assert.True(Wait.Until(() => Status(e).Overall == OverallState.S5Alert));
        Assert.Empty(Status(e).Stopped!);
        Assert.Null(Status(e).Attribution);
    }
}
