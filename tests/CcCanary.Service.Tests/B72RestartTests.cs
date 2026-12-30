using System.Diagnostics;
using System.Text.Json.Nodes;
using CcCanary.Core.Attribution;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// B72: the service dies (here: the engine is disposed, which closes every job handle) while a process is frozen; a new engine over the same settings folder lists it again,
/// and a person can unfreeze or end it. Only PING and the deleting cmd the test starts itself are touched (MayFreeze lets nothing else be put in a job).
/// </summary>
public class B72RestartTests
{
    private static string Windows => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>One frozen ping and the settings folder it is listed in, with the first engine already gone.</summary>
    private sealed class Scene : IDisposable
    {
        public readonly TempDir Dir = new();
        public readonly ChildSet Kids = new();
        public readonly Process Ping;
        public readonly ProcessIdentity Id;
        public string Cfg => Dir.Sub("cfg");
        public string StoppedFile => Path.Combine(Cfg, "stopped.json");

        public readonly string FirstNotes;

        public Scene(Action<EngineOptions>? beforeRing = null)
        {
            Ping = Kids.Sleeper();
            Id = ProcessProbe.TryGetIdentity(Ping.Id) ?? throw new InvalidOperationException("child not readable");
            var src = new FakeSource();
            var o = Options(src);
            string place = Dir.Sub("place");
            beforeRing?.Invoke(o);
            using var e = new WatchEngine(o);
            e.Load();
            Assert.Equal(AddPlaceResult.Added, e.AddPlace(place));
            e.RunStartupInspection();
            var ledger = LedgerStore.Load(o.LedgerFileFor(place)).Ledger!;
            string decoy = Path.Combine(place, ledger.Entries.First(x => x.Kind == DecoyKind.HeadFile).Rel);
            src.Emit(new ProcessBirth(Id, Environment.ProcessId, "ping.exe", null, null));
            src.Emit(new FileOpen(Ping.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
            Kids.Delete(decoy);
            Assert.True(Wait.Until(() => Status(e).Stopped?.Count > 0 && RestartInP6Tests.RingLines(o).Length >= 1 && !e.AnswersRunning),
                "stopped=" + Status(e).Stopped?.Count + " lines=" + RestartInP6Tests.RingLines(o).Length + " answering=" + e.AnswersRunning + " notes=" + string.Join(" | ", e.Notes));
            Assert.True(Assert.Single(Status(e).Stopped!).Frozen);
            Assert.True(Wait.Until(() => !File.Exists(decoy)));
            Thread.Sleep(400);
            FirstNotes = string.Join(" | ", e.Notes);
        }

        public EngineOptions Options(FakeSource? src) => new(Cfg, TimeSpan.FromSeconds(1), null, src,
            new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Windows, Array.Empty<string>()),
            JobKillOnClose: false, AttributionWait: TimeSpan.FromSeconds(3), MayFreeze: x => x == Id);

        /// <summary>The next run of the service. withHistory=false: the history of processes does not start.</summary>
        public WatchEngine Restart(bool withHistory = true)
        {
            var e = new WatchEngine(Options(new FakeSource { ThrowOnStart = !withHistory }));
            e.Load();
            e.RunStartupInspection();
            return e;
        }

        public bool Frozen()
        {
            Ping.Refresh();
            if (Ping.HasExited) return false;
            foreach (ProcessThread t in Ping.Threads)
                if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
            return true;
        }

        public void Edit(Action<JsonNode> change)
        {
            var n = JsonNode.Parse(File.ReadAllText(StoppedFile))!;
            change(n["Rows"]![0]!);
            File.WriteAllText(StoppedFile, n.ToJsonString());
        }

        public void Dispose() { Kids.Dispose(); Dir.Dispose(); }
    }

    private static StatusResponse Status(WatchEngine e) => e.BuildStatus("t", DateTimeOffset.Now);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_a_restart_the_frozen_process_is_listed_stays_frozen_and_can_be_unfrozen(bool withHistory)
    {
        using var s = new Scene();
        Assert.True(File.Exists(s.StoppedFile));
        Assert.True(s.Frozen());

        using var e = s.Restart(withHistory);
        e.InspectPeriodic();
        var party = Assert.Single(Status(e).Stopped!);
        Assert.Equal(s.Ping.Id, party.Pid);
        Assert.Equal("主", party.Role);
        Assert.True(party.Frozen, party.Note);
        Assert.False(party.TerminateOnly);
        Assert.Equal(PlaceState.P6RangCleaning, Assert.Single(Status(e).Places).State);
        Assert.Equal(ServiceCondition.Alert, Status(e).Condition);
        Thread.Sleep(500);
        Assert.True(s.Frozen(), "a restart alone let it run");

        var report = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(1, report.Resolved);
        Assert.Equal(0, report.Remaining);
        Assert.True(Wait.Until(() => !s.Frozen()), "not running again");
        Assert.False(s.Ping.HasExited);
        Assert.Equal(StoppedParty.ResolvedUnfrozen, Assert.Single(Status(e).Stopped!).Resolution);
        Assert.False(File.Exists(s.StoppedFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_two_restarts_the_frozen_process_can_be_ended(bool withHistory)
    {
        using var s = new Scene();
        using (s.Restart(withHistory)) { }
        using var e = s.Restart(withHistory);
        Assert.True(Assert.Single(Status(e).Stopped!).Frozen);
        Assert.True(s.Frozen());

        var report = e.Resolve(ResolveAction.Terminate);
        Assert.Equal(1, report.Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
        Assert.Equal(StoppedParty.ResolvedTerminated, Assert.Single(Status(e).Stopped!).Resolution);
        Assert.False(File.Exists(s.StoppedFile));
    }

    [Fact]
    public void A_job_that_cannot_be_opened_again_leaves_the_process_endable_but_not_unfreezable()
    {
        using var s = new Scene();
        s.Edit(row => row["Jobs"] = new JsonArray(FreezeJob.NewName()));
        using (var first = s.Restart()) Assert.True(Assert.Single(Status(first).Stopped!).TerminateOnly);
        using var e = s.Restart();   // one service at a time; the row is still one that can only be ended
        var party = Assert.Single(Status(e).Stopped!);
        Assert.True(party.TerminateOnly);

        var unfreeze = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(0, unfreeze.Resolved);
        Assert.Equal(1, unfreeze.Remaining);
        Assert.Null(unfreeze.Unstoppable);   // it can still be ended: not offered as "cannot be stopped"
        Assert.True(s.Frozen());

        var end = e.Resolve(ResolveAction.Terminate);
        Assert.Equal(1, end.Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
        Assert.False(File.Exists(s.StoppedFile));
    }

    [Fact]
    public void A_process_that_can_only_be_ended_is_not_said_to_be_unfrozen_after_it_rings_again_and_joins_a_new_job()
    {
        using var s = new Scene();
        s.Edit(row => row["Jobs"] = new JsonArray(FreezeJob.NewName()));
        var src = new FakeSource();
        var o = s.Options(src);
        using var e = new WatchEngine(o);
        e.Load();
        e.RunStartupInspection();
        string place = Assert.Single(Status(e).Places).Path;
        var ledger = LedgerStore.Load(o.LedgerFileFor(place)).Ledger!;
        string next = ledger.Entries.Where(x => x.Kind == DecoyKind.HeadFile).Select(x => Path.Combine(place, x.Rel)).First(File.Exists);
        Assert.Equal(1, e.Resolve(ResolveAction.Unfreeze).Remaining);   // tried once before the new ring too
        src.Emit(new ProcessBirth(s.Id, Environment.ProcessId, "ping.exe", null, null));
        src.Emit(new FileOpen(s.Ping.Id, null, next, DateTimeOffset.UtcNow, FileOpKind.Delete));
        int before = RestartInP6Tests.RingLines(o).Length;
        s.Kids.Delete(next);
        Assert.True(Wait.Until(() => RestartInP6Tests.RingLines(o).Length > before && !e.AnswersRunning), string.Join(" | ", e.Notes));
        Assert.True(Assert.Single(Status(e).Stopped!).TerminateOnly);

        var report = e.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(0, report.Resolved);
        Assert.Equal(1, report.Remaining);
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
    }

    // The row's own start time may differ a little from the OS's: who is meant is the identity that was put in the job.
    [Fact]
    public void A_process_that_can_only_be_ended_is_ended_also_when_the_start_time_of_its_row_is_a_little_off()
    {
        using var s = new Scene();
        s.Edit(row => { row["Jobs"] = new JsonArray(FreezeJob.NewName()); row["RowStartFileTime"] = (long)row["RowStartFileTime"]! + 20 * TimeSpan.TicksPerMillisecond; });
        using var e = s.Restart();
        Assert.Equal(0, e.Resolve(ResolveAction.Unfreeze).Resolved);
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
        Assert.False(File.Exists(s.StoppedFile));
    }

    // Two jobs hold it and one cannot be opened: letting the other one go must not be called an unfreeze, and the name that could not be opened stays in the file for the next run.
    [Fact]
    public void A_process_held_by_a_job_that_cannot_be_opened_too_is_not_said_to_be_unfrozen_and_the_name_is_kept()
    {
        using var s = new Scene();
        string gone = FreezeJob.NewName();
        s.Edit(row => ((JsonArray)row["Jobs"]!).Add(gone));
        using var e = s.Restart();
        Assert.True(Assert.Single(Status(e).Stopped!).TerminateOnly);
        Assert.Equal(0, e.Resolve(ResolveAction.Unfreeze).Resolved);
        Assert.Contains(gone, File.ReadAllText(s.StoppedFile));
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
    }

    // No name at all: after it joined a new job and the service went down once more, the old job (unknown) still holds it.
    [Fact]
    public void A_process_whose_job_has_no_name_stays_one_that_can_only_be_ended_after_a_new_job_and_another_restart()
    {
        using var s = new Scene();
        s.Edit(row => row["Jobs"] = new JsonArray());
        using (var first = s.Restart()) Assert.Equal(0, first.Resolve(ResolveAction.Unfreeze).Resolved);   // writes the list again
        using var second = FreezeJob.Create(killOnClose: false, FreezeJob.NewName());
        Assert.Equal(AttachResult.Attached, second.Attach(s.Id));
        second.Freeze();
        s.Edit(row => ((JsonArray)row["Jobs"]!).Insert(0, second.Name));   // as a new ring would have written it
        using var e = s.Restart();
        Assert.True(Assert.Single(Status(e).Stopped!).TerminateOnly);
        Assert.Equal(0, e.Resolve(ResolveAction.Unfreeze).Resolved);
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
    }

    // The service went down after the list of frozen processes was written and before the places were.
    [Fact]
    public void A_place_the_list_says_was_on_guard_is_on_guard_also_when_its_own_file_does_not_say_so()
    {
        using var s = new Scene();
        string places = s.Options(null).PlacesFile, text = File.ReadAllText(places);
        Assert.Contains("P6RangCleaning", text);
        File.WriteAllText(places, text.Replace("P6RangCleaning", "P2Watching"));
        using var e = s.Restart();
        Assert.Equal(PlaceState.P6RangCleaning, Assert.Single(Status(e).Places).State);
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
    }

    [Fact]
    public void A_place_name_in_the_list_that_is_not_a_path_is_skipped_and_the_frozen_process_is_still_listed()
    {
        using var s = new Scene();
        var n = JsonNode.Parse(File.ReadAllText(s.StoppedFile))!;
        n["OnGuard"] = new JsonArray("a" + (char)0 + "b", null, "");
        File.WriteAllText(s.StoppedFile, n.ToJsonString());
        using var e = s.Restart();
        Assert.Single(Status(e).Stopped!);
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
    }

    // The list could not be removed after the clean-up and its process has ended since: the place is not put on guard again.
    [Fact]
    public void An_old_list_whose_processes_are_gone_does_not_put_a_place_on_guard()
    {
        using var s = new Scene();
        string places = s.Options(null).PlacesFile;
        File.WriteAllText(places, File.ReadAllText(places).Replace("P6RangCleaning", "P2Watching"));
        s.Edit(row => row["StartFileTime"] = (long)row["StartFileTime"]! + TimeSpan.TicksPerSecond);
        using var e = s.Restart();
        Assert.Empty(Status(e).Stopped ?? []);
        Assert.NotEqual(PlaceState.P6RangCleaning, Assert.Single(Status(e).Places).State);
    }

    // Two jobs hold it and both are opened: it is unfrozen only when neither holds it.
    [Fact]
    public void A_process_held_by_two_jobs_is_not_said_to_be_unfrozen_while_the_second_still_holds_it()
    {
        using var s = new Scene();
        using var second = FreezeJob.Create(killOnClose: false, FreezeJob.NewName());
        Assert.Equal(AttachResult.Attached, second.Attach(s.Id));
        second.Freeze();
        s.Edit(row => ((JsonArray)row["Jobs"]!).Add(second.Name));
        using var e = s.Restart();
        Assert.False(Assert.Single(Status(e).Stopped!).TerminateOnly);
        Assert.Equal(0, e.Resolve(ResolveAction.Unfreeze).Resolved);
        Assert.True(s.Frozen());
        Assert.Contains(second.Name!, File.ReadAllText(s.StoppedFile));
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
    }

    [Fact]
    public void A_job_that_does_not_hold_the_process_is_not_taken_for_its_job()
    {
        using var s = new Scene();
        using var other = FreezeJob.Create(killOnClose: true, FreezeJob.NewName());   // a named job of the test's own, empty
        s.Edit(row => row["Jobs"] = new JsonArray(other.Name));
        using var e = s.Restart();
        Assert.True(Assert.Single(Status(e).Stopped!).TerminateOnly);
        Assert.Equal(0, e.Resolve(ResolveAction.Unfreeze).Resolved);
        Assert.True(s.Frozen());
        Assert.Equal(1, e.Resolve(ResolveAction.Terminate).Resolved);
        Assert.True(s.Ping.WaitForExit(5000));
    }

    [Fact]
    public void A_job_that_was_already_let_go_is_listed_as_not_frozen()
    {
        using var s = new Scene();
        string name = (string)JsonNode.Parse(File.ReadAllText(s.StoppedFile))!["Rows"]![0]!["Jobs"]![0]!;
        using (var job = FreezeJob.Open(name)!) Assert.Equal(UnfreezeOutcome.Unfrozen, job.Unfreeze());   // the service died between the unfreeze and the writing of the list
        using var e = s.Restart();
        var party = Assert.Single(Status(e).Stopped!);
        Assert.False(party.Frozen);
        Assert.False(party.TerminateOnly);
        Assert.Equal(1, e.Resolve(ResolveAction.Unfreeze).Resolved);
    }

    [Fact]
    public void A_row_whose_start_time_is_not_the_one_of_the_process_under_that_pid_is_not_listed_and_nothing_is_touched()
    {
        using var s = new Scene();
        s.Edit(row => row["StartFileTime"] = (long)row["StartFileTime"]! + TimeSpan.TicksPerSecond);
        using var e = s.Restart();
        Assert.Empty(Status(e).Stopped ?? []);
        e.Resolve(ResolveAction.Terminate);
        Assert.False(s.Ping.HasExited);
        Assert.True(s.Frozen());
    }

    [Theory]
    [InlineData("not json {")]
    [InlineData("{\"Format\":1,\"Rows\":[null]}")]
    [InlineData("{\"Format\":9,\"Rows\":[]}")]
    public void A_broken_list_is_set_aside_and_the_service_starts(string content)
    {
        using var s = new Scene();
        File.WriteAllText(s.StoppedFile, content);
        using var e = s.Restart();
        Assert.Empty(Status(e).Stopped ?? []);
        Assert.Contains(e.Notes, n => n.Contains("list of frozen processes is not usable"));
        Assert.True(File.Exists(s.StoppedFile + ".corrupt"));
        Assert.True(s.Frozen());
    }

    [Fact]
    public void A_list_that_cannot_be_written_changes_nothing_but_a_note()
    {
        // a folder where the file should be: every write fails
        using var s = new Scene(o => Directory.CreateDirectory(o.StoppedFile));
        Assert.Contains("could not save the list of frozen processes", s.FirstNotes);
        using var e = s.Restart();
        Assert.Empty(Status(e).Stopped ?? []);
        Assert.True(s.Frozen());
        Assert.True(Directory.Exists(s.StoppedFile));
    }
}
