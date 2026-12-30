using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// B51 fix 4: a birth the source could not confirm (Unconfirmed) is never frozen, even when its made-up pair equals what the OS has for the PID now (a successor inside the tolerance would look the same to the check before freezing).
/// Named as before. A real child of the test only; no window; no load.
/// </summary>
[Collection("RealFreeze")]
public class B51Fix4FreezeTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static FreezeExclusionPolicy Policy() => new(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>());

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

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void B51F4_an_unconfirmed_birth_is_named_but_not_frozen_even_when_its_pair_is_the_os_pair(bool unconfirmed, bool frozen)
    {
        using var t = new TempDir();
        using var kids = new ChildSet();
        var clock = new AttributionClock();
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
        var os = ProcessProbe.TryGetIdentity(culprit.Id) ?? throw new InvalidOperationException("child not readable");
        src.Emit(new ProcessBirth(os, Environment.ProcessId, "ping.exe", null, null, clock.FrameNow - TimeSpan.FromSeconds(1), Unconfirmed: unconfirmed));
        FileOpen Op() => new(culprit.Id, null, decoy, clock.FrameNow, FileOpKind.Delete);
        src.Emit(Op());
        kids.Delete(decoy);

        Assert.True(UntilEmitting(() => e.BuildStatus("t", DateTimeOffset.Now).Stopped?.Count > 0, () => src.Emit(Op())), "nobody was listed: notes=" + string.Join(" | ", e.Notes));
        Assert.True(Wait.Until(() => !e.AnswersRunning));
        var st = e.BuildStatus("t", DateTimeOffset.Now);
        Assert.Equal("Unique", st.Attribution);
        var party = st.Stopped!.Single(p => p.Pid == culprit.Id);
        Assert.Equal(frozen, party.Frozen);
        Assert.Equal(frozen, IsFrozen(culprit));
    }
}
