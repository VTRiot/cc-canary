using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// B49a: an answer made while the reader of the history (ETW) is not reading freezes the live registered AI agents as well as the owner the match decided (design 171, D2), at both entrances:
/// the ring of a decoy and the notice of an ordinary file deleted in a place in P6. While the reader reads, nobody is added. "Not reading" is made with FakeSource.EndedWhyValue; the registered agent is a real child
/// of the test that the record says is claude.exe. The tests start their own children only.
/// </summary>
[Collection("RealFreeze")]
public class B49aEngineSourceDownTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

    private static EngineOptions Opt(TempDir t, FakeSource src)
        => new(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(3));

    private static WatchEngine Started(EngineOptions o, string place)
    {
        var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        return e;
    }

    private static string HeadFile(EngineOptions o, string place, int n)
    {
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(place, l.Ledger!.Entries.Where(e => e.Kind == DecoyKind.HeadFile).ElementAt(n).Rel);
    }

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);
    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");
    private static ProcessBirth Born(Process p, string image = "ping.exe") => new(Id(p), Environment.ProcessId, image, null, null);
    private static FileOpen Op(Process p, string path, DateTimeOffset t) => new(p.Id, null, path, t, FileOpKind.Delete);

    private static bool IsFrozen(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    private static bool UntilEmitting(Func<bool> cond, Action emit, int ms = 15000)
    {
        var sw = Stopwatch.StartNew();
        long last = -1000;
        while (sw.ElapsedMilliseconds < ms)
        {
            if (sw.ElapsedMilliseconds - last >= 50) { last = sw.ElapsedMilliseconds; emit(); }
            if (cond()) return true;
            Thread.Sleep(10);
        }
        return cond();
    }

    // ---- entrance 1: the ring of a decoy ----
    [Theory]
    [InlineData(true)]    // the reader is not reading when the answer begins: the registered agent is frozen with the unique owner
    [InlineData(false)]   // the reader reads: only the owner (A3)
    public void B49a_S1_a_ring_answered_while_the_reader_is_not_reading_freezes_the_registered_agent_with_the_unique_owner(bool down)
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource { EndedWhyValue = down ? "reader ended (test)" : null };
        var o = Opt(t, src);
        string place = t.Sub("place");
        using var e = Started(o, place);
        string decoy = HeadFile(o, place, 0);
        var agent = kids.Sleeper();
        var culprit = kids.Sleeper();
        src.Emit(Born(agent, "claude.exe"));      // a registered AI agent, alive, unrelated to the culprit
        src.Emit(Born(culprit));
        src.Emit(Op(culprit, decoy, DateTimeOffset.UtcNow));
        kids.Delete(decoy);

        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count > 0, () => src.Emit(Op(culprit, decoy, DateTimeOffset.UtcNow))), "nobody was stopped: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => IsFrozen(culprit)));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.Equal("Unique", Status(e).Attribution);
        if (down)
        {
            Assert.True(Wait.Until(() => IsFrozen(agent)), "the registered agent was not frozen although the reader was not reading");
            var listed = Status(e).Stopped!;
            Assert.Equal(StopResponder.RegisteredAgentRole, Assert.Single(listed, p => p.Pid == agent.Id).Role);
            Assert.Equal("主", Assert.Single(listed, p => p.Pid == culprit.Id).Role);
            Assert.Contains("主が分からない", string.Join("|", e.DetectionsAwaitingAck().Select(d => d.Reasons)));
        }
        else
        {
            Thread.Sleep(500);
            Assert.False(IsFrozen(agent), "the agent was frozen although the reader was reading");
            Assert.Single(Status(e).Stopped!);
            Assert.Empty(e.DetectionsAwaitingAck());
        }
    }

    // ---- entrance 2: an ordinary file deleted while the place is P6 (the reader stops after the first ring has been settled) ----
    [Fact]
    public void B49a_S2_a_deletion_answered_in_P6_while_the_reader_is_not_reading_freezes_the_registered_agent_with_its_owner()
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var src = new FakeSource();
        var o = Opt(t, src);
        string place = t.Sub("place");
        string bulk = Path.Combine(place, "zz_bulk");
        Directory.CreateDirectory(bulk);
        string file = Path.Combine(bulk, "zz_f.txt");
        File.WriteAllText(file, "x");
        using var e = Started(o, place);
        string decoy = HeadFile(o, place, 0);
        var agent = kids.Sleeper();
        src.Emit(Born(agent, "claude.exe"));
        var first = kids.Sleeper();
        src.Emit(Born(first));
        src.Emit(Op(first, decoy, DateTimeOffset.UtcNow));
        kids.Delete(decoy);
        Assert.True(UntilEmitting(() => Status(e).Stopped?.Count == 1 && Status(e).Places[0].State == PlaceState.P6RangCleaning, () => src.Emit(Op(first, decoy, DateTimeOffset.UtcNow))), "the ring did not make the place P6: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Thread.Sleep(1500);   // the notices of the ring's own delete come in this time and are answered (the reader reads)
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.False(IsFrozen(agent), "the agent was frozen while the reader was reading");

        src.EndedWhyValue = "reader ended (test)";
        var culprit = kids.Sleeper();
        src.Emit(Born(culprit));
        src.Emit(Op(culprit, file, DateTimeOffset.UtcNow));
        File.Delete(file);

        Assert.True(Wait.Until(() => IsFrozen(culprit)), "the owner of the deletion was not frozen");
        Assert.True(Wait.Until(() => IsFrozen(agent), 20000), "the registered agent was not frozen although the reader was not reading");
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.Equal(StopResponder.RegisteredAgentRole, Assert.Single(Status(e).Stopped!, p => p.Pid == agent.Id).Role);
    }
}
