using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// B51 (F4, F8): the wall clock the engine reads has jumped (or not) while the source stamps its requests on its own clock (the same QPC as the ring's tick). The ring is asked about on the source's clock,
/// so the one who deleted the decoy is still named uniquely and frozen. The tests start their own children only; no window; no load.
/// </summary>
[Collection("RealFreeze")]
public class B51EngineClockJumpTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());
    private static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");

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

    // Acceptance 3 on the real path (fix 1 [6]): the births and requests come from the MAPPER (the ETW session's own time is 3.4 s off, the QPC is the real one), the identity is the real OS's, and the real StopResponder's check before freezing
    // (its own reading of the child, |OS - recorded| <= 50 ms) decides. The jump is in the mapper's wall clock after the birth moment (a birth told after a jump, B4). A real child of the test only; no window.
    // jumpMs 0 / 20: the pair is the OS's (within the tolerance) -> frozen; 3400 / -3400: a made-up pair -> named, not frozen (the safe side)
    [Theory]
    [InlineData(0, true)]
    [InlineData(20, true)]
    [InlineData(3400, false)]
    [InlineData(-3400, false)]
    public void B51_acc3_a_birth_from_the_mapper_passes_or_fails_the_real_check_before_freezing_as_the_promise_says(int jumpAfterBirthMs, bool frozen)
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var jump = TimeSpan.Zero;
        var clock = new AttributionClock(wall: () => DateTimeOffset.UtcNow + jump);   // the real QPC; the wall clock jumps when the test says
        var mapper = new EtwEventMapper(clock, ProcessProbe.TryGetIdentity);
        var src = new FakeSource { AttributionTimeFunc = q => clock.FrameOf(q) };
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(3));
        string place = t.Sub("place");
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        string decoy = Path.Combine(place, l.Ledger!.Entries.First(x => x.Kind == DecoyKind.HeadFile).Rel);

        var culprit = kids.Sleeper();
        var os = Id(culprit);
        // the birth's QPC: the moment the OS stamped (what the kernel's event carries), made from the start time and the real clocks read together
        long nowFt = DateTime.UtcNow.ToFileTimeUtc(); long q = clock.QpcNow;
        long birthQpc = q - (long)((nowFt - os.StartFileTime) * (double)clock.Frequency / TimeSpan.TicksPerSecond);
        jump = TimeSpan.FromMilliseconds(jumpAfterBirthMs);   // the wall clock jumps after the birth, before it is told
        var etwSessionTime = DateTime.UtcNow.AddSeconds(3.4);   // the session's own pairing: off
        var birth = mapper.Birth(culprit.Id, Environment.ProcessId, "ping.exe", null, etwSessionTime, birthQpc, rundown: false)!;
        Assert.Equal(frozen, birth.Identity == os);
        Assert.Equal(frozen ? 0 : 1, mapper.MismatchCount);
        src.Emit(birth);
        FileOpen Op() => mapper.File(culprit.Id, decoy, etwSessionTime, clock.QpcNow, FileOpKind.Delete);
        src.Emit(Op());
        kids.Delete(decoy);

        Assert.True(UntilEmitting(() => e.BuildStatus("t", DateTimeOffset.Now).Stopped?.Count > 0, () => src.Emit(Op())), "nobody was listed (jump " + jumpAfterBirthMs + " ms): notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        var st = e.BuildStatus("t", DateTimeOffset.Now);
        Assert.Equal("Unique", st.Attribution);   // named either way
        var party = st.Stopped!.Single(p => p.Pid == culprit.Id);
        Assert.Equal(frozen, party.Frozen);
        Assert.Equal(frozen, IsFrozen(culprit));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3400)]
    [InlineData(3400)]
    [InlineData(300000)]
    public void B51_F4_F8_a_ring_after_a_jump_of_the_wall_clock_still_names_and_freezes_the_one_who_deleted_the_decoy(int jumpMs)
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var clock = new AttributionClock();   // the source's own clock (the real one: the same QPC as the watchers' ticks)
        var src = new FakeSource { AttributionTimeFunc = q => clock.FrameOf(q) };
        var jump = TimeSpan.FromMilliseconds(jumpMs);
        var o = new EngineOptions(t.Sub("cfg"), TimeSpan.FromSeconds(1), null, src, Policy(), JobKillOnClose: true, AttributionWait: TimeSpan.FromSeconds(3));
        string place = t.Sub("place");
        using var e = new WatchEngine(o, () => DateTimeOffset.UtcNow + jump);   // the wall clock the engine reads is jumped from the start
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
        e.RunStartupInspection();
        var l = LedgerStore.Load(o.LedgerFileFor(place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        string decoy = Path.Combine(place, l.Ledger!.Entries.First(x => x.Kind == DecoyKind.HeadFile).Rel);

        var culprit = kids.Sleeper();
        src.Emit(new ProcessBirth(Id(culprit), Environment.ProcessId, "ping.exe", null, null));
        FileOpen Op() => new(culprit.Id, null, decoy, clock.FrameNow, FileOpKind.Delete);   // the request, stamped on the source's clock
        src.Emit(Op());
        kids.Delete(decoy);

        Assert.True(UntilEmitting(() => e.BuildStatus("t", DateTimeOffset.Now).Stopped?.Count > 0, () => src.Emit(Op())), "nobody was stopped (jump " + jumpMs + " ms): notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => IsFrozen(culprit)));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        Assert.Equal("Unique", e.BuildStatus("t", DateTimeOffset.Now).Attribution);
    }
}
