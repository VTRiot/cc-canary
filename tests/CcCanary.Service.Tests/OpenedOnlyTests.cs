using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>1.4.1: "the decoy was only opened for writing" is said only while nothing else has happened; and the history names the one opponent it could not call AI or a script.
/// The openers here are this process (never frozen: the policy leaves it out); nothing feeds the history, so the owner is not known.</summary>
public class OpenedOnlyTests
{
    private static EngineOptions Opt(TempDir t) =>
        new(t.Sub("cfg"), null, null, new FakeSource(), new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>()),
            JobKillOnClose: true, AttributionWait: TimeSpan.FromMilliseconds(200));

    private sealed class Bench : IDisposable
    {
        public TempDir Dir { get; } = new();
        public EngineOptions Options { get; }
        public WatchEngine Engine { get; private set; } = null!;
        public string Place { get; }
        public string[] Decoys { get; private set; } = [];
        public Bench()
        {
            Options = Opt(Dir);
            Place = Dir.Sub("place");
            Start(add: true);
            Decoys = LedgerStore.Load(Options.LedgerFileFor(Place)).Ledger!.Entries.Where(e => !e.IsDirectory).Select(e => Path.Combine(Place, e.Rel)).ToArray();
        }
        public void Start(bool add = false)
        {
            Engine = new WatchEngine(Options);
            Engine.Load();
            if (add) Assert.Equal(AddPlaceResult.Added, Engine.AddPlace(Place));
            Engine.RunStartupInspection();
        }
        public bool? Said => Engine.BuildStatus("t", DateTimeOffset.Now).OpenedOnly;
        public void Settle() => Assert.True(Wait.Until(() => Engine.QuietForTest(rearm: true), 20000), "the engine did not become quiet");
        /// <summary>Opened for reading and writing, nothing written (what an editor does).</summary>
        public void Open(int i) { using (new FileStream(Decoys[i], FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { } Settle(); }
        public void Delete(int i) { File.Delete(Decoys[i]); Thread.Sleep(300); Settle(); }
        public void Dispose() { Engine.Dispose(); Dir.Dispose(); }
    }

    [Fact]
    public void Only_opened_for_writing_is_said_and_more_of_the_same_keeps_it()
    {
        using var b = new Bench();
        Assert.Null(b.Said);
        b.Open(0);
        Assert.True(b.Said);
        b.Open(1);
        b.Open(0);
        Assert.True(b.Said);
    }

    [Fact]
    public void A_delete_after_the_open_takes_it_back_for_good()
    {
        using var b = new Bench();
        b.Open(0);
        b.Delete(1);
        Assert.Null(b.Said);
        b.Open(2);
        Assert.Null(b.Said);
    }

    [Fact]
    public void A_detection_that_began_with_a_delete_is_never_called_only_opened()
    {
        using var b = new Bench();
        b.Delete(0);
        Assert.Null(b.Said);
        b.Open(1);
        Assert.Null(b.Said);
    }

    [Theory]
    [InlineData("write")]
    [InlineData("rename")]
    [InlineData("ordinary")]
    [InlineData("multiple")]
    public void What_else_happens_takes_it_back(string what)
    {
        using var b = new Bench();
        string ordinary = Path.Combine(b.Place, "zz_real.txt");
        File.WriteAllText(ordinary, "x");
        b.Open(0);
        Assert.True(b.Said);
        switch (what)
        {
            case "write": File.AppendAllText(b.Decoys[1], "more"); break;
            case "rename": File.Move(b.Decoys[1], b.Decoys[1] + ".x"); break;
            case "ordinary": File.Delete(ordinary); break;
            case "multiple": b.Engine.Absorb(new StopOutcome(AttributionKind.Multiple, "two", [])); break;
        }
        Assert.True(Wait.Until(() => b.Said is null, 10000), "still said after: " + what);
        b.Settle();
        Assert.Null(b.Said);
    }

    [Fact]
    public void A_detection_taken_over_after_a_restart_is_not_known()
    {
        using var b = new Bench();
        b.Open(0);
        Assert.True(b.Said);
        b.Engine.Dispose();
        b.Start();
        b.Settle();
        Assert.Null(b.Said);
        b.Open(1);
        Assert.Null(b.Said);
    }

    [Fact]
    public void The_next_detection_after_the_clean_up_can_be_only_opened_again()
    {
        using var b = new Bench();
        b.Delete(0);
        foreach (var d in b.Engine.DetectionsAwaitingAck()) Assert.Equal(AcknowledgeKind.Acked, b.Engine.Acknowledge(d.Id, d.Mark));
        b.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.True(Wait.Until(() => b.Engine.BuildStatus("t", DateTimeOffset.Now).Places.Single().State == PlaceState.P2Watching, 20000), "not cleaned up");
        b.Settle();
        b.Open(1);
        Assert.True(b.Said);
    }

    // a delete on one place is rung and not yet handled when an open on another place is handled first
    [Fact]
    public void A_delete_of_another_place_still_in_hand_counts()
    {
        using var t = new TempDir();
        using var gate = new ManualResetEventSlim(false);
        using var held = new ManualResetEventSlim(false);
        string a = t.Sub("a"), c = t.Sub("c");
        var o = Opt(t) with { AfterRingMade = (place, _) => { if (place.EndsWith("a", StringComparison.OrdinalIgnoreCase)) { held.Set(); gate.Wait(15000); } } };
        using var e = new WatchEngine(o);
        e.Load();
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(a));
        Assert.Equal(AddPlaceResult.Added, e.AddPlace(c));
        e.RunStartupInspection();
        string First(string place) => Path.Combine(place, LedgerStore.Load(o.LedgerFileFor(place)).Ledger!.Entries.First(x => !x.IsDirectory).Rel);
        string da = First(a), dc = First(c);
        var del = new Thread(() => File.Delete(da));
        del.Start();
        Assert.True(held.Wait(15000), "no ring for the delete");
        Thread.Sleep(2000);   // the delete's own change notices are counted before the open (they would otherwise hide what the open's ring reads from the other place)
        using (new FileStream(dc, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
        Assert.True(Wait.Until(() => e.BuildStatus("t", DateTimeOffset.Now).Attribution is not null, 15000), "the open was not answered");
        Assert.Null(e.BuildStatus("t", DateTimeOffset.Now).OpenedOnly);
        gate.Set();
        Assert.True(del.Join(15000));
        Assert.True(Wait.Until(() => e.QuietForTest(rearm: true), 20000));
        Assert.Null(e.BuildStatus("t", DateTimeOffset.Now).OpenedOnly);
    }

    private static Lineage One(string? name, bool unconfirmed = false, bool wsl = false)
    {
        var id = new ProcessIdentity(100, 1);
        return new Lineage(id, name is null ? null : new ProcessRecord(id, 4, name, null, null, null, null, unconfirmed), [], wsl);
    }

    [Theory]
    [InlineData(AttributionKind.Unique, AckReason.None, "powershell.exe", false, false, 1, "powershell.exe")]
    [InlineData(AttributionKind.Unique, AckReason.LeftUnstopped, "powershell.exe", false, false, 1, "powershell.exe")]
    [InlineData(AttributionKind.Multiple, AckReason.None, "powershell.exe", false, false, 1, null)]
    [InlineData(AttributionKind.Unknown, AckReason.None, "powershell.exe", false, false, 1, null)]
    [InlineData(AttributionKind.Unique, AckReason.MainUnknown, "powershell.exe", false, false, 1, null)]
    [InlineData(AttributionKind.Unique, AckReason.None, "powershell.exe", true, false, 1, null)]
    [InlineData(AttributionKind.Unique, AckReason.None, "powershell.exe", false, true, 1, null)]
    [InlineData(AttributionKind.Unique, AckReason.None, "powershell.exe", false, false, 2, null)]
    [InlineData(AttributionKind.Unique, AckReason.None, null, false, false, 1, null)]
    public void The_record_names_the_one_opponent_it_cannot_judge(AttributionKind kind, AckReason reasons, string? name, bool unconfirmed, bool wsl, int count, string? expected)
    {
        var lineages = Enumerable.Range(0, count).Select(_ => One(name, unconfirmed, wsl)).ToList();
        var outcome = new StopOutcome(kind, "r", [], AckReasons: reasons, Lineages: lineages);
        var facts = HistoryFacts.Of(outcome, AgentRegistry.Default());
        Assert.Equal(new HistoryVerdict("Unknown", expected), facts.Verdict);
    }
}
