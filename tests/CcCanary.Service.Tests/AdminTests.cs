using System.Diagnostics;
using CcCanary.Core.Attribution;
using CcCanary.Core.Confirm;
using CcCanary.Core.Decoys;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.Password;
using CcCanary.Core.State;

namespace CcCanary.Service.Tests;

/// <summary>
/// A running engine with a fake history, a password store and an admin pipe, in a temporary folder. The tests start their own child processes
/// (ChildSet) and only those are ever frozen, ended or unfrozen. The password values exist only in these tests.
/// </summary>
internal sealed class AdminHarness : IDisposable
{
    public const string Pw = "test-pw-1234";
    public readonly TempDir T = new();
    public readonly ChildSet Kids = new();
    public readonly FakeSource Src = new();
    public readonly EngineOptions Opt;
    public readonly WatchEngine Engine;
    public readonly string Place;
    public readonly PasswordStore Password;
    public readonly AdminCommands Commands;
    public readonly string AdminPipe = "CcCanaryAdminSvcTest." + Guid.NewGuid().ToString("N");
    private readonly AdminPipeServer _server;
    public DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    public AdminHarness(Func<int, FreezeExclusionPolicy>? policy = null, TimeSpan? attributionWait = null, bool setPassword = true, int? placeLimit = null, bool settingsDeadline = false, Func<EngineOptions, EngineOptions>? tweak = null)
    {
        var pol = policy?.Invoke(Environment.ProcessId)
            ?? new FreezeExclusionPolicy(Environment.ProcessId, new[] { AppContext.BaseDirectory }, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Array.Empty<string>());
        Opt = new EngineOptions(T.Sub("cfg"), TimeSpan.FromSeconds(1), null, Src, pol, JobKillOnClose: true, AttributionWait: settingsDeadline ? null : attributionWait ?? TimeSpan.FromSeconds(3), PlaceLimit: placeLimit);
        if (tweak is not null) Opt = tweak(Opt);   // N4 fix 2: a test adds its marks to the options (a record: `o with { ... }`)
        Place = T.Sub("place");
        Engine = new WatchEngine(Opt);
        Engine.Load();
        Assert.Equal(AddPlaceResult.Added, Engine.AddPlace(Place));
        Engine.RunStartupInspection();
        Password = new PasswordStore(Opt.PasswordFile, () => Now, 1000);
        if (setPassword) Assert.Equal(PasswordSetResult.Set, Password.Set(Pw));
        Commands = new AdminCommands(Password, Engine);
        _server = new AdminPipeServer(AdminPipe, Commands.Handle, adminsOnly: false);
        _server.Start();
    }

    public StatusResponse Status() => Engine.BuildStatus("t", DateTimeOffset.Now);

    public string FirstHeadFile()
    {
        var l = LedgerStore.Load(Opt.LedgerFileFor(Place));
        Assert.Equal(LedgerLoadStatus.Ok, l.Status);
        return Path.Combine(Place, l.Ledger!.Entries.First(e => e.Kind == DecoyKind.HeadFile).Rel);
    }

    public static ProcessIdentity Id(Process p) => ProcessProbe.TryGetIdentity(p.Id) ?? throw new InvalidOperationException("child not readable");

    public static bool IsFrozen(Process p)
    {
        p.Refresh();
        if (p.HasExited) return false;
        foreach (ProcessThread t in p.Threads)
            if (t.ThreadState != System.Diagnostics.ThreadState.Wait || t.WaitReason != ThreadWaitReason.Suspended) return false;
        return true;
    }

    /// <summary>A ring caused by a real delete of the first head decoy; the history names <paramref name="culprit"/>. Waits until the delete is over and the opponent is listed.</summary>
    public string RingWith(Process culprit, string image = "ping.exe", int parent = 1, int expectedParties = 1, FileOpKind kind = FileOpKind.Delete)
    {
        string decoy = FirstHeadFile();
        Src.Emit(new ProcessBirth(Id(culprit), parent, image, null, null));
        Src.Emit(new FileOpen(culprit.Id, null, decoy, DateTimeOffset.UtcNow, kind));
        var del = Kids.Delete(decoy);   // the real thing that rings the decoy
        Assert.True(Wait.Until(() => Status().Stopped?.Count >= expectedParties), "the opponent was not listed");
        Assert.True(del.WaitForExit(15000), "the delete did not finish");
        Assert.True(Wait.Until(() => !File.Exists(decoy)), "the decoy is still there");   // the deletion really happened: there is something to put back
        // The notices that follow the delete are answered too (not dropped any more): a settlement asked for while they are being answered is "busy" by design, so wait until the answers are over.
        Assert.True(Wait.Until(() => !Engine.AnswersRunning), "the answers to the ring did not finish");
        return decoy;
    }

    public Task<AdminCallResult> Send(AdminRequest r) => AdminPipeClient.SendAsync(AdminPipe, r, TimeSpan.FromSeconds(30));

    public PlaceState PlaceState => Status().Places.Single().State;

    public void Dispose()
    {
        _server.DisposeAsync().AsTask().Wait(5000);
        Engine.Dispose();
        Kids.Dispose();
        T.Dispose();
    }
}

public class AdminTests
{
    private static AdminRequest Terminate(string? pw = AdminHarness.Pw) => new(AdminProtocol.TerminateKind, pw);
    private static AdminRequest Unfreeze(string? pw = AdminHarness.Pw) => new(AdminProtocol.UnfreezeKind, pw);

    // 1.3.1: the status answer may leave opponents out to fit. Ending and unfreezing work on the service's own list, not on the answer.
    [Theory]
    [InlineData(AdminProtocol.TerminateKind)]
    [InlineData(AdminProtocol.UnfreezeKind)]
    public async Task An_opponent_left_out_of_the_answer_is_still_ended_or_unfrozen(string kind)
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.True(AdminHarness.IsFrozen(sleeper));
        var full = h.Status();
        var cut = StatusFit.Fit(full, maxBytes: System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(full with { Stopped = [] }, IpcProtocol.Json).Length + 100);
        Assert.Empty(cut.Stopped!);
        Assert.Equal(1, cut.StoppedTotals!.Omitted);

        var res = (await h.Send(new AdminRequest(kind, AdminHarness.Pw))).Response!;

        Assert.Equal(AdminResult.Done, res.Result);
        Assert.Equal(1, res.Resolved);
        if (kind == AdminProtocol.TerminateKind) Assert.True(sleeper.WaitForExit(10000), "the opponent is still running");
        else Assert.True(Wait.Until(() => !AdminHarness.IsFrozen(sleeper)), "the opponent is still frozen");
    }

    /// <summary>N4 first slice: writes the acknowledgement ("残る危険を承知で進める") of every detection that needs one and has none, as the person's confirmation would, over the pipe.</summary>
    private static async Task AcknowledgeAll(AdminHarness h)
    {
        var awaiting = h.Engine.DetectionsAwaitingAck();
        Assert.NotEmpty(awaiting);
        foreach (var d in awaiting)
            Assert.Equal(AdminResult.Done, (await h.Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: d.Id, Mark: d.Mark))).Response!.Result);
    }

    [Fact]
    public async Task The_right_password_ends_the_frozen_opponent_and_the_place_goes_P6_to_P1_to_P2_with_the_decoy_back()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        Assert.True(AdminHarness.IsFrozen(sleeper));
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        Assert.Equal(OverallState.S5Alert, h.Status().Overall);

        var call = await h.Send(Terminate());

        Assert.True(call.IsOk, call.Detail);
        Assert.Equal(AdminResult.Done, call.Response!.Result);
        Assert.Equal(1, call.Response.Resolved);
        Assert.True(sleeper.WaitForExit(10000), "the opponent is still running");
        var s = h.Status();
        var party = Assert.Single(s.Stopped!);
        Assert.Equal("終了した", party.Resolution);
        Assert.False(party.Frozen);
        Assert.True(File.Exists(decoy), "the decoy was not put back");
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.Equal(OverallState.S3Watching, s.Overall);
        Assert.Equal(PoolSetup.Heads, s.Places.Single().UsableDecoys);   // every head decoy is usable again: back, matching the record, locked
        // the transitions went through the table: P6 -> P1 (decoys replaced), then P1 -> P2 (inspection passed)
        var moves = h.Engine.Changes.Select(c => (c.From, c.To)).ToList();
        int i = moves.IndexOf((PlaceState.P6RangCleaning, PlaceState.P1Inspecting));
        Assert.True(i >= 0, "no P6 -> P1");
        Assert.Equal((PlaceState.P1Inspecting, PlaceState.P2Watching), moves[i + 1]);
        Assert.Equal(PlaceEvent.DecoysReplaced, h.Engine.Changes.First(c => c.From == PlaceState.P6RangCleaning).Event);
    }

    [Fact]
    public async Task The_right_password_for_a_false_alarm_lets_the_opponent_run_again_and_the_place_returns()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        Assert.True(AdminHarness.IsFrozen(sleeper));

        var call = await h.Send(Unfreeze());

        Assert.Equal(AdminResult.Done, call.Response!.Result);
        Assert.True(Wait.Until(() => { sleeper.Refresh(); return !sleeper.HasExited && !AdminHarness.IsFrozen(sleeper); }), "the opponent does not run");
        Assert.False(sleeper.HasExited);
        var party = Assert.Single(h.Status().Stopped!);
        Assert.Equal("解凍した", party.Resolution);
        Assert.True(File.Exists(decoy));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.Equal(OverallState.S3Watching, h.Status().Overall);
    }

    [Fact]
    public async Task A_wrong_password_changes_nothing()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        string decoy = h.RingWith(sleeper);
        var before = h.Status().Stopped!.Single();

        foreach (var req in new[] { Terminate("wrong-pw-0000"), Unfreeze("wrong-pw-0000"), Terminate(null), Terminate("") })
        {
            var call = await h.Send(req);
            Assert.Equal(AdminResult.WrongPassword, call.Response!.Result);
        }

        Assert.True(AdminHarness.IsFrozen(sleeper));
        Assert.Equal(before, h.Status().Stopped!.Single());
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        Assert.Equal(OverallState.S5Alert, h.Status().Overall);
        Assert.False(File.Exists(decoy));
        Assert.DoesNotContain(h.Engine.Changes, c => c.From == PlaceState.P6RangCleaning);
    }

    [Fact]
    public async Task Five_wrong_tries_make_the_service_wait_and_the_right_password_is_refused_until_it_ends()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        for (int i = 0; i < 5; i++) Assert.Equal(AdminResult.WrongPassword, (await h.Send(Terminate("wrong-pw-0000"))).Response!.Result);

        var locked = (await h.Send(Terminate())).Response!;
        Assert.Equal(AdminResult.Locked, locked.Result);
        Assert.InRange(locked.WaitSeconds, 1, PasswordStore.LockSeconds);
        Assert.True(AdminHarness.IsFrozen(sleeper), "a refused request changed something");
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        h.Now += TimeSpan.FromSeconds(PasswordStore.LockSeconds + 1);
        Assert.Equal(AdminResult.Done, (await h.Send(Terminate())).Response!.Result);
        Assert.True(sleeper.WaitForExit(10000));
    }

    [Fact]
    public async Task Without_a_password_set_nothing_is_done()
    {
        using var h = new AdminHarness(setPassword: false);
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.Equal(AdminResult.PasswordNotSet, (await h.Send(Terminate())).Response!.Result);
        Assert.Equal(AdminResult.PasswordNotSet, (await h.Send(Unfreeze(""))).Response!.Result);
        Assert.True(AdminHarness.IsFrozen(sleeper));
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
    }

    [Fact]
    public async Task The_status_pipe_does_not_take_a_request_to_end_and_the_admin_pipe_does_not_answer_a_status_read()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        string statusName = "CcCanaryStatusSvcTest." + Guid.NewGuid().ToString("N");
        await using var statusServer = new StatusPipeServer(statusName, () => h.Status(), restrictToLogonUsers: false);
        statusServer.Start();

        // the right request with the right password, sent to the status pipe: closed without an answer, nothing changes
        using (var c = new System.IO.Pipes.NamedPipeClientStream(".", statusName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous))
        {
            await c.ConnectAsync(5000);
            await IpcCodec.WriteAsync(c, Terminate(), CancellationToken.None);
            Assert.Equal(0, await c.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.True(AdminHarness.IsFrozen(sleeper));
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        // a status read sent to the admin pipe is not a request it takes
        var read = await h.Send(new AdminRequest(IpcProtocol.ReadStatusKind));
        Assert.Equal(AdminResult.BadRequest, read.Response!.Result);
        Assert.True(AdminHarness.IsFrozen(sleeper));
    }

    [Fact]
    public async Task A_protected_opponent_that_was_never_frozen_is_not_assumed_gone_so_nothing_is_cleaned_up()
    {
        using var kids0 = new ChildSet();
        var protectedOne = kids0.Sleeper();
        using var h = new AdminHarness();   // the opponent is named like a system part the policy protects (CC Canary's own requests are left out of the attribution earlier)
        string decoy = h.RingWith(protectedOne, image: "csrss.exe");
        Assert.False(Assert.Single(h.Status().Stopped!).Frozen);

        var res = (await h.Send(Terminate())).Response!;

        Assert.Equal(AdminResult.Incomplete, res.Result);
        Assert.Equal(1, res.Remaining);
        Assert.False(protectedOne.HasExited, "a process the policy protects was ended");
        Assert.Null(h.Status().Stopped!.Single().Resolution);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        Assert.Equal(OverallState.S5Alert, h.Status().Overall);
        Assert.False(File.Exists(decoy));
    }

    [Fact]
    public async Task An_opponent_that_is_verified_gone_or_replaced_by_another_process_is_settled_and_the_clean_up_goes_on_after_the_acknowledgement()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        var real = AdminHarness.Id(sleeper);
        // the record names this PID with a start time an hour earlier: the PID now belongs to another process (the sleeper), which must stay untouched
        var other = new ProcessIdentity(real.Pid, real.StartFileTime - TimeSpan.FromHours(1).Ticks);
        h.Src.Emit(new ProcessBirth(other, 1, "old.exe", null, null));
        string decoy = h.FirstHeadFile();
        h.Src.Emit(new FileOpen(sleeper.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count > 0));
        Assert.True(del.WaitForExit(15000));
        Assert.True(Wait.Until(() => !File.Exists(decoy)));

        // N4 first slice: the record named a process that is not the one under this PID, so the owner is not known: a detection that needs the acknowledgement. The opponent is settled as before, the clean-up waits for it.
        var first = (await h.Send(Unfreeze())).Response!;
        Assert.Equal(AdminResult.Incomplete, first.Result);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        await AcknowledgeAll(h);
        var res = (await h.Send(Unfreeze())).Response!;

        Assert.Equal(AdminResult.Done, res.Result);
        Assert.Equal("もう居ない", h.Status().Stopped!.Single().Resolution);
        Assert.False(sleeper.HasExited);
        Assert.False(AdminHarness.IsFrozen(sleeper));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
    }

    [Fact]
    public async Task A_detection_that_names_nobody_can_be_cleaned_up_after_the_password_and_the_acknowledgement()
    {
        using var h = new AdminHarness(attributionWait: TimeSpan.FromMilliseconds(300));
        string decoy = h.FirstHeadFile();
        h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Attribution == "Unknown"));
        Assert.True(Wait.Until(() => !File.Exists(decoy)));
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning), "the answers to the ring did not finish");   // the follow-up notices are answered too (each waits the 300 ms for a record)
        Assert.Empty(h.Status().Stopped!);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);

        Assert.Equal(AdminResult.WrongPassword, (await h.Send(Unfreeze("wrong-pw-0000"))).Response!.Result);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        // N28: a place that has an answer running is Busy (the clean-up waits): the follow-up notices may still be answered here, so the end of the answers is awaited before the clean-up is asked for
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning), "the answers to the ring did not finish");
        // N4 first slice: the password alone no longer lets it go on (the owner is not known: the person's acknowledgement comes first)
        Assert.Equal(AdminResult.Incomplete, (await h.Send(Unfreeze())).Response!.Result);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        await AcknowledgeAll(h);
        Assert.Equal(AdminResult.Done, (await h.Send(Unfreeze())).Response!.Result);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
    }

    [Fact]
    public async Task The_agent_and_the_culprit_are_ended_together_and_another_process_is_not()
    {
        using var h = new AdminHarness();
        var agent = h.Kids.Sleeper();
        var culprit = h.Kids.Sleeper();
        var bystander = h.Kids.Sleeper();
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(bystander), 1, "WindowsTerminal.exe", null, null));
        h.Src.Emit(new ProcessBirth(AdminHarness.Id(agent), bystander.Id, "claude.exe", null, null));
        h.RingWith(culprit, "rm.exe", agent.Id, expectedParties: 2);
        Assert.True(AdminHarness.IsFrozen(agent) && AdminHarness.IsFrozen(culprit));

        var res = (await h.Send(Terminate())).Response!;

        Assert.Equal(AdminResult.Done, res.Result);
        Assert.Equal(2, res.Resolved);
        Assert.True(agent.WaitForExit(10000));
        Assert.True(culprit.WaitForExit(10000));
        Assert.False(bystander.HasExited);
        Assert.All(h.Status().Stopped!, p => Assert.Equal("終了した", p.Resolution));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
    }

    [Fact]
    public async Task After_a_false_alarm_the_same_process_ringing_again_is_frozen_again()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.Equal(AdminResult.Done, (await h.Send(Unfreeze())).Response!.Result);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);

        // it deletes a decoy again (a second history line for the same process)
        string decoy2 = h.FirstHeadFile();
        Assert.True(File.Exists(decoy2));
        h.Src.Emit(new FileOpen(sleeper.Id, null, decoy2, DateTimeOffset.UtcNow, FileOpKind.Delete));
        h.Kids.Delete(decoy2);

        Assert.True(Wait.Until(() => h.Status().Stopped!.Any(p => !p.IsSettled)), "no new detection");
        Assert.True(Wait.Until(() => AdminHarness.IsFrozen(sleeper)), "the process was not frozen the second time");
        var fresh = Assert.Single(h.Status().Stopped!);   // the old, settled list was replaced by the new detection
        Assert.True(fresh.Frozen, fresh.Note);
    }

    [Fact]
    public async Task Setting_the_first_password_needs_none_changing_it_needs_the_old_one_and_an_empty_one_is_refused()
    {
        using var h = new AdminHarness(setPassword: false);
        Assert.Equal(AdminResult.BadRequest, (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, null, ""))).Response!.Result);
        Assert.False(h.Password.IsSet);
        var first = (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, null, "first-pw-1234"))).Response!;
        Assert.Equal(AdminResult.Done, first.Result);
        Assert.DoesNotContain("first-pw-1234", first.Message);
        Assert.Equal(PasswordCheck.Ok, h.Password.Verify("first-pw-1234").Check);

        Assert.Equal(AdminResult.WrongPassword, (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, "not-the-one", "second-pw-1234"))).Response!.Result);
        Assert.Equal(AdminResult.WrongPassword, (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, null, "second-pw-1234"))).Response!.Result);
        Assert.Equal(PasswordCheck.Ok, h.Password.Verify("first-pw-1234").Check);   // unchanged

        Assert.Equal(AdminResult.Done, (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, "first-pw-1234", "second-pw-1234"))).Response!.Result);
        Assert.Equal(PasswordCheck.Ok, h.Password.Verify("second-pw-1234").Check);
        Assert.Equal(PasswordCheck.Wrong, h.Password.Verify("first-pw-1234").Check);
    }

    [Fact]
    public async Task No_message_the_service_sends_contains_the_password_tried()
    {
        using var h = new AdminHarness();
        var r1 = (await h.Send(Terminate("tried-secret-0000"))).Response!;
        var r2 = (await h.Send(new AdminRequest(AdminProtocol.SetPasswordKind, "tried-secret-0000", "new-secret-1234"))).Response!;
        foreach (var r in new[] { r1, r2 }) { Assert.DoesNotContain("tried-secret", r.Message); Assert.DoesNotContain("new-secret", r.Message); }
        Assert.DoesNotContain(h.Engine.Notes, n => n.Contains("tried-secret") || n.Contains(AdminHarness.Pw));
    }

    private sealed class FakeConsole : IConfirmConsole
    {
        public readonly List<string> Said = new();
        private readonly Queue<string?> _secrets;
        public FakeConsole(params string?[] secrets) => _secrets = new Queue<string?>(secrets);
        public void WriteLine(string text) => Said.Add(text);
        public string? ReadLine(string prompt) => null;
        public string? ReadSecret(string prompt) => _secrets.Count > 0 ? _secrets.Dequeue() : null;
    }

    [Fact]
    public async Task The_confirmation_flow_end_to_end_ends_the_opponent_through_the_real_pipe()
    {
        using var h = new AdminHarness();
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        var console = new FakeConsole("wrong-pw-0000");
        Assert.Equal(1, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", h.AdminPipe]), console));
        Assert.True(AdminHarness.IsFrozen(sleeper));

        console = new FakeConsole(AdminHarness.Pw);
        Assert.Equal(0, await ConfirmFlow.RunAsync(ConfirmFlow.Parse(["終了", "--pipe-name", h.AdminPipe]), console));
        Assert.True(sleeper.WaitForExit(10000));
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.DoesNotContain(console.Said, s => s.Contains(AdminHarness.Pw));
    }
}
