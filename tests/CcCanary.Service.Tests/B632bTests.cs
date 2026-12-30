using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using Xunit.Abstractions;

namespace CcCanary.Service.Tests;

// B63-2 stage B: an opponent that cannot be stopped is settled only by the mark of the list the person looked at (plan 3-2b, 3-3).
// Every process here is started by the test itself; "explorer.exe" is only a name and a path written in the fake record.
[Collection("RealFreeze")]
public class B632bTests
{
    private readonly ITestOutputHelper _out;
    public B632bTests(ITestOutputHelper o) => _out = o;

    private const string Go = StoppedParty.ResolvedWithoutStopping;

    private static StoppedParty Row(ProcessIdentity id, long shiftMs = 0, bool unconfirmed = true, string name = "x.exe") =>
        new(name, id.Pid, DateTimeOffset.FromFileTime(id.StartFileTime + shiftMs * TimeSpan.TicksPerMillisecond), "主", false, "n") { IdentityUnconfirmed = unconfirmed };

    private static StopOutcome Outcome(params StoppedParty[] rows) => new(AttributionKind.Unique, "r", rows);

    private static StopResponder Responder(AdminHarness h) =>
        (StopResponder)typeof(WatchEngine).GetField("_responder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(h.Engine)!;

    private static void Ring(AdminHarness h, Process p, string image, string? path, bool unconfirmed = false)
    {
        string decoy = h.FirstHeadFile();
        var id = AdminHarness.Id(p);
        if (unconfirmed) id = new ProcessIdentity(id.Pid, id.StartFileTime - 1);   // the made-up pair the mapper records
        h.Src.Emit(new ProcessBirth(id, 1, image, path, null, null, Unconfirmed: unconfirmed));
        h.Src.Emit(new FileOpen(p.Id, null, decoy, DateTimeOffset.UtcNow, FileOpKind.Delete));
        var del = h.Kids.Delete(decoy);
        Assert.True(Wait.Until(() => h.Status().Stopped?.Count >= 1), "not listed");
        Assert.True(del.WaitForExit(15000));
        Assert.True(Wait.Until(() => !File.Exists(decoy)));
        Assert.True(Wait.Until(() => !h.Engine.AnswersRunning));
    }

    private static List<string> Records(AdminHarness h) =>
        File.ReadAllLines(h.Opt.RingsFile).Where(l => JsonDocument.Parse(l).RootElement.GetProperty("Source").GetString() == WatchEngine.LeftRunningRecord).ToList();

    // ---- the hole of r1 (explorer / refused / unconfirmed x end / unfreeze) ----
    [Theory]
    [InlineData("explorer", AdminProtocol.TerminateKind)]
    [InlineData("explorer", AdminProtocol.UnfreezeKind)]
    [InlineData("refused", AdminProtocol.TerminateKind)]
    [InlineData("refused", AdminProtocol.UnfreezeKind)]
    [InlineData("unconfirmed", AdminProtocol.TerminateKind)]
    [InlineData("unconfirmed", AdminProtocol.UnfreezeKind)]
    public async Task A_live_opponent_that_cannot_be_stopped_is_listed_and_only_the_mark_of_that_list_lets_the_places_be_cleaned(string why, string kind)
    {
        using var h = new AdminHarness(tweak: why == "refused" ? o => o with { MayFreeze = _ => false } : null);
        var p = h.Kids.Sleeper();
        if (why == "explorer") Ring(h, p, "explorer.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        else Ring(h, p, "ping.exe", null, why == "unconfirmed");
        Assert.False(h.Status().Stopped!.Single().Frozen);

        AdminResponse first = null!;
        for (int i = 0; i < 2; i++)   // the password alone never settles it
        {
            first = (await h.Send(new AdminRequest(kind, AdminHarness.Pw))).Response!;
            Assert.Equal(AdminResult.Incomplete, first.Result);
            Assert.Equal((0, 1, 0, 1), (first.Resolved, first.Remaining, first.LeftRunning, first.UnstoppableCount));
            Assert.Equal(p.Id, Assert.Single(first.Unstoppable!).Pid);
            Assert.Contains("1 件のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません", first.Message);
            Assert.DoesNotContain("と確かめられませんでした", first.Message);
            Assert.Null(h.Status().Stopped!.Single().Resolution);
            Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
        }
        Assert.Empty(Records(h));
        foreach (var d in first.Detections ?? Array.Empty<DetectionAckInfo>())
            Assert.Equal(AdminResult.Done, (await h.Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: d.Id, Mark: d.Mark))).Response!.Result);

        var done = (await h.Send(new AdminRequest(kind, AdminHarness.Pw, GoOnMark: first.UnstoppableMark))).Response!;
        Assert.Equal(AdminResult.Done, done.Result);
        Assert.Equal((0, 0, 1, 0), (done.Resolved, done.Remaining, done.LeftRunning, done.UnstoppableCount));
        Assert.Null(done.Unstoppable);
        Assert.StartsWith("1 件は、フリーズしないまま進めました。", done.Message);
        Assert.Equal(Go, h.Status().Stopped!.Single().Resolution);
        Assert.Equal(PlaceState.P2Watching, h.PlaceState);
        Assert.False(p.HasExited);
        Assert.False(AdminHarness.IsFrozen(p));
        string line = Assert.Single(Records(h));
        var row = JsonDocument.Parse(line).RootElement.GetProperty("Stopped")[0];
        Assert.Equal(p.Id, row.GetProperty("Pid").GetInt32());
        Assert.Equal(why == "explorer" ? "explorer.exe" : "ping.exe", row.GetProperty("Name").GetString());
        Assert.True(row.TryGetProperty("StartedAt", out _));
    }

    // ---- the mark ----
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0000")]
    public void Without_the_right_mark_no_row_that_cannot_be_stopped_is_settled_but_gone_ones_are(string? mark)
    {
        using var h = new AdminHarness();
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Row(id), Row(new ProcessIdentity(0x7FFFFFE1, id.StartFileTime))));   // the second does not exist
        var r = h.Engine.Resolve(ResolveAction.Terminate, mark);
        Assert.Equal((1, 1, 0, 1), (r.Resolved, r.Remaining, r.LeftRunning, r.UnstoppableCount));
        Assert.NotNull(r.UnstoppableMark);
        Assert.Equal(new[] { null, StoppedParty.ResolvedGone }, h.Status().Stopped!.Select(p => p.Resolution).ToArray());
    }

    [Theory]
    [InlineData("same opponent again")]
    [InlineData("a new one among the first 50")]
    public void A_list_that_changed_after_it_was_shown_settles_nothing_and_a_new_list_comes_back(string what)
    {
        using var h = new AdminHarness();
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Row(id, 100)));
        var first = h.Engine.Resolve(ResolveAction.Unfreeze);
        h.Engine.Absorb(Outcome(what == "same opponent again" ? Row(id, 100) : Row(id, 200)));
        var second = h.Engine.Resolve(ResolveAction.Unfreeze, first.UnstoppableMark);
        Assert.Equal(0, second.LeftRunning);
        Assert.Equal(what == "same opponent again" ? 1 : 2, second.Remaining);
        Assert.Equal(second.Remaining, second.Unstoppable!.Count);
        Assert.NotEqual(first.UnstoppableMark, second.UnstoppableMark);
        var third = h.Engine.Resolve(ResolveAction.Unfreeze, second.UnstoppableMark);
        Assert.Equal((second.Remaining, 0), (third.LeftRunning, third.Remaining));
    }

    [Fact]
    public void Only_the_fifty_that_were_shown_are_settled_and_a_row_added_behind_them_does_not_void_the_mark()
    {
        using var h = new AdminHarness();
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Enumerable.Range(100, 50).Reverse().Select(i => Row(id, i)).ToArray()));
        var first = h.Engine.Resolve(ResolveAction.Terminate);
        Assert.Equal((50, 50), (first.Unstoppable!.Count, first.UnstoppableCount));
        Assert.Equal(first.Unstoppable.Select(u => u.StartedAt).OrderBy(x => x), first.Unstoppable.Select(u => u.StartedAt));
        h.Engine.Absorb(Outcome(Row(id, 500)));   // the 51st in the order
        var second = h.Engine.Resolve(ResolveAction.Terminate, first.UnstoppableMark);
        Assert.Equal((50, 1, 1, 0), (second.LeftRunning, second.Remaining, second.UnstoppableCount, second.Resolved));
        Assert.Equal(DateTimeOffset.FromFileTime(id.StartFileTime + 500 * TimeSpan.TicksPerMillisecond), Assert.Single(second.Unstoppable!).StartedAt);
        Assert.Null(h.Status().Stopped!.Single(p => p.Resolution is null).Resolution);
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Terminate, second.UnstoppableMark).Remaining);
    }

    // ---- a detection that comes in during the operation: after the entry, and after the OS reads of the deciding section ----
    [Theory]
    [InlineData("after the operation")]
    [InlineData("after the OS reads")]
    [InlineData("after the list was made")]
    [InlineData("after the deciding section")]
    [InlineData("after the deciding section, the mark matched")]
    [InlineData("after the operation, and over before the deciding section")]
    [InlineData("after the operation, no mark, and over before the deciding section")]
    public void A_ring_that_comes_in_after_the_entry_keeps_the_go_on_part_and_the_list_back(string at)
    {
        Action? mark = null;
        var made = new ManualResetEventSlim();
        using var h = new AdminHarness(tweak: o => o with
        {
            AfterOperation = () => { if (at.StartsWith("after the operation")) mark?.Invoke(); },
            AfterPartiesRead = () => { if (at == "after the OS reads") mark?.Invoke(); },
            AfterListMade = () => { if (at == "after the list was made") mark?.Invoke(); },
            AfterSettle = () => { if (at.StartsWith("after the deciding section")) mark?.Invoke(); },
            AfterRingMade = (_, _) => made.Set(),
        });
        var p = h.Kids.Sleeper();
        Ring(h, p, "ping.exe", null, unconfirmed: true);
        var first = h.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.NotNull(first.UnstoppableMark);
        made.Reset();
        mark = () =>
        {
            mark = null;
            var ledger = CcCanary.Core.Decoys.LedgerStore.Load(h.Opt.LedgerFileFor(h.Place)).Ledger!;
            string other = ledger.Entries.Where(e => e.Kind == CcCanary.Core.Decoys.DecoyKind.HeadFile).Select(e => Path.Combine(h.Place, e.Rel)).First(File.Exists);
            h.Kids.Delete(other);   // a real ring; the engine's own handling of it may wait for the lock the caller holds, so only its making is awaited
            Assert.True(made.Wait(15000), "no ring");
            // over = nothing is being judged when the deciding section reads it: only the tally says that something came in
            if (at.EndsWith("over before the deciding section")) Assert.True(Wait.Until(() => !File.Exists(other) && h.Engine.QuietForTest(rearm: false), 20000), "not quiet");
        };

        // a ring after the section is a later one: there the mark is not sent, and only the list it would have carried is looked at
        var r = h.Engine.Resolve(ResolveAction.Unfreeze, at == "after the deciding section" || at.Contains("no mark") ? null : first.UnstoppableMark);

        Assert.Null(mark);
        Assert.True(r.Busy);
        bool matched = at.EndsWith("the mark matched");   // settled in the section; the ring after it still keeps the place
        Assert.Equal(matched ? 1 : 0, r.LeftRunning);
        Assert.Null(r.Unstoppable);
        Assert.Null(r.UnstoppableMark);
        Assert.Equal(matched ? 0 : 1, r.UnstoppableCount);   // no list to answer to, but how many cannot be stopped is still said
        if (!matched) Assert.Contains("1 件のプロセスは、CC Canary ではフリーズできず", AdminCommands.SettleResponse(r, ResolveAction.Unfreeze).Message);
        if (!matched) Assert.Contains(h.Status().Stopped!, x => x.Pid == p.Id && x.Resolution is null);   // (a later answer makes a new list once all were settled)
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
    }

    // A listed row that came in again and was answered between the deciding section and the last reading: the number is of now, so the list made before does not go with it.
    [Fact]
    public void A_listed_row_that_came_in_again_meanwhile_takes_the_list_back()
    {
        Action? again = null;
        using var h = new AdminHarness(tweak: o => o with { AfterSettle = () => again?.Invoke() });
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Row(id)));
        again = () => h.Engine.Absorb(Outcome(Row(id)));
        var r = h.Engine.Resolve(ResolveAction.Terminate);
        Assert.Equal((1, 0, false), (r.Remaining, r.UnstoppableCount, r.Busy));
        Assert.Null(r.Unstoppable);
        Assert.Null(r.UnstoppableMark);
        again = null;
        var next = h.Engine.Resolve(ResolveAction.Terminate);
        Assert.Equal((1, 1), (next.Unstoppable!.Count, next.UnstoppableCount));
    }

    // ---- what we hold is never on the list ----
    [Fact]
    public void A_child_born_in_a_frozen_job_is_not_settled_by_any_mark_until_the_job_is_let_go()
    {
        using var h = new AdminHarness();
        var jobs = new List<FreezeJob>();
        Responder(h).JobSetup = jobs.Add;
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        var child = h.Kids.Sleeper();
        var childId = AdminHarness.Id(child);
        // the job is read as it would be with the child born inside it
        var responder = Responder(h);
        var real = responder.ReadJob;
        responder.ReadJob = j => { var (ids, frozen) = real(j); return (ids is null ? null : ids.Append(child.Id).ToList(), frozen); };
        h.Engine.Absorb(Outcome(Row(childId, unconfirmed: false)));
        var listed = h.Status().Stopped!.Single(p => p.Pid == child.Id);
        var other = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Row(other)));

        // the mark a list would have if the child were on it beside the other one
        var mark = h.Engine.UnstoppableMarkForTest(new ProcessIdentity(listed.Pid, listed.StartedAt.ToFileTime()), other);
        Assert.NotNull(mark);
        // the job is read as still frozen after the operation on the culprit (a child the operation did not let go)
        responder.ReadJob = _ => (new[] { child.Id }, true);
        var r = h.Engine.Resolve(ResolveAction.Unfreeze, mark);
        Assert.Equal(0, r.LeftRunning);
        Assert.Null(h.Status().Stopped!.Single(p => p.Pid == child.Id).Resolution);
        Assert.DoesNotContain(r.Unstoppable!, u => u.Pid == child.Id);

        responder.ReadJob = real;
        var after = h.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.Contains(after.Unstoppable!, u => u.Pid == child.Id);
        Assert.Equal(mark, after.UnstoppableMark);   // what was sent above was the mark of a list with the child on it
        Assert.Equal(0, h.Engine.Resolve(ResolveAction.Unfreeze, after.UnstoppableMark).Remaining);
        Assert.False(child.HasExited);
    }

    // ---- "unfreeze" of a job that already runs ----
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unfreeze_of_a_job_the_OS_shows_running_counts_as_confirmed_unless_another_job_still_holds_it(bool anotherHolds)
    {
        using var h = new AdminHarness();
        var jobs = new List<FreezeJob>();
        var responder = Responder(h);
        responder.JobSetup = jobs.Add;
        var culprit = h.Kids.Sleeper();
        string decoy = h.RingWith(culprit);
        Assert.Equal(UnfreezeOutcome.Unfrozen, jobs[0].Unfreeze());
        if (anotherHolds)
        {
            var now = DateTimeOffset.UtcNow;
            h.Src.Emit(new FileOpen(culprit.Id, null, decoy, now, FileOpKind.Delete));
            responder.Respond(decoy, now, null, TimeSpan.Zero);   // a second job; the member moves to it, and it is the one the operation is made on
            Assert.Equal(2, jobs.Count);
            Assert.Equal(UnfreezeOutcome.Unfrozen, jobs[1].Unfreeze());   // that one runs already too
            var real = responder.ReadJob;
            responder.ReadJob = j => ReferenceEquals(j, jobs[0]) ? (new[] { culprit.Id }, true) : real(j);
        }
        var r = h.Engine.Resolve(ResolveAction.Unfreeze);
        Assert.Equal(anotherHolds ? 1 : 0, r.Remaining);
        Assert.Equal(anotherHolds ? null : StoppedParty.ResolvedUnfrozen, h.Status().Stopped!.Single().Resolution);
        Assert.Equal(0, r.UnstoppableCount);
    }

    // ---- the guard lines and the acknowledgement: both are needed ----
    [Fact]
    public async Task With_a_detection_that_waits_for_the_acknowledgement_the_mark_alone_does_not_clean_the_place()
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        Ring(h, p, "ping.exe", null, unconfirmed: true);
        h.Engine.Absorb(new StopOutcome(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: AckReason.UnseenTouches));
        var first = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw))).Response!;
        Assert.NotNull(first.Detections);
        Assert.NotNull(first.Unstoppable);
        var second = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw, GoOnMark: first.UnstoppableMark))).Response!;
        Assert.Equal(AdminResult.Incomplete, second.Result);
        Assert.Equal(1, second.LeftRunning);
        Assert.NotNull(second.Detections);
        Assert.Contains("1 件は、フリーズしないまま進めました。", second.Message);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
    }

    [Fact]
    public async Task The_acknowledgement_alone_does_not_clean_the_place_while_one_cannot_be_stopped()
    {
        using var h = new AdminHarness();
        var p = h.Kids.Sleeper();
        Ring(h, p, "ping.exe", null, unconfirmed: true);
        h.Engine.Absorb(new StopOutcome(AttributionKind.Unknown, "r", Array.Empty<StoppedParty>(), AckReasons: AckReason.UnseenTouches));
        var first = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw))).Response!;
        foreach (var d in first.Detections!)
            Assert.Equal(AdminResult.Done, (await h.Send(new AdminRequest(AdminProtocol.AcknowledgeKind, AdminHarness.Pw, DetectionId: d.Id, Mark: d.Mark))).Response!.Result);
        var second = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw))).Response!;
        Assert.Equal(AdminResult.Incomplete, second.Result);
        Assert.Equal((1, 0), (second.Remaining, second.LeftRunning));
        Assert.Null(second.Detections);
        Assert.Equal(PlaceState.P6RangCleaning, h.PlaceState);
    }

    // A closed job cannot be asked: a query with no handle would read the job of this process.
    [Fact]
    public void Unfreeze_after_the_jobs_were_closed_is_not_confirmed()
    {
        using var h = new AdminHarness();
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        var rows = h.Status().Stopped!.ToList();
        var responder = Responder(h);
        responder.Dispose();
        Assert.False(Assert.Single(responder.Unfreeze(rows)).Done);
    }

    // ---- the numbers of one answer: ended, gone, left running, held and still there ----
    [Fact]
    public void One_call_with_every_kind_of_row_tells_them_apart()
    {
        using var h = new AdminHarness();
        var responder = Responder(h);
        var culprit = h.Kids.Sleeper();
        h.RingWith(culprit);
        var held = AdminHarness.Id(h.Kids.Sleeper());
        var free = AdminHarness.Id(h.Kids.Sleeper());
        var real = responder.ReadJob;
        responder.ReadJob = _ => (new[] { held.Pid }, true);
        h.Engine.Absorb(Outcome(Row(held), Row(free), Row(new ProcessIdentity(0x7FFFFFE1, held.StartFileTime))));
        var mark = h.Engine.UnstoppableMarkForTest(free);

        var r = h.Engine.Resolve(ResolveAction.Terminate, mark);
        var a = AdminCommands.SettleResponse(r, ResolveAction.Terminate);

        Assert.Equal((2, 1, 1, 0), (r.Resolved, r.Remaining, r.LeftRunning, r.UnstoppableCount));
        Assert.Equal((2, 1, 1), (a.Resolved, a.Remaining, a.LeftRunning));
        Assert.StartsWith("2 件のプロセスが済みました。ほかに 1 件は、フリーズしないまま進めました。", a.Message);
        Assert.Contains("1 件のプロセスを終了したと確かめられませんでした", a.Message);
        Assert.DoesNotContain("ではフリーズできず", a.Message);
        var how = h.Status().Stopped!.ToDictionary(p => p.Pid, p => p.Resolution);
        Assert.Equal(StoppedParty.ResolvedTerminated, how[culprit.Id]);
        Assert.Null(how[held.Pid]);
        Assert.Equal(Go, how[free.Pid]);
        Assert.Equal(StoppedParty.ResolvedGone, how[0x7FFFFFE1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_words_split_the_rest_into_those_that_cannot_be_stopped_and_the_others(bool busy)
    {
        var rep = new ResolveReport(ResolveAction.Unfreeze, 2, 5, 0, busy, LeftRunning: 4, UnstoppableCount: 3);
        var a = AdminCommands.SettleResponse(rep, ResolveAction.Unfreeze);
        Assert.Contains("3 件のプロセスは、CC Canary ではフリーズできず、もう居ないことも確かめられません。", a.Message);
        Assert.Contains("2 件のプロセスのフリーズを解除したと確かめられませんでした。", a.Message);
        Assert.StartsWith("2 件のプロセスが済みました。ほかに 4 件は、フリーズしないまま進めました。", a.Message);
        Assert.StartsWith("4 件は、フリーズしないまま進めました。", AdminCommands.SettleResponse(rep with { Resolved = 0 }, ResolveAction.Unfreeze).Message);
        Assert.DoesNotContain("済みました", AdminCommands.SettleResponse(rep with { LeftRunning = 0 }, ResolveAction.Unfreeze).Message);   // as before B63-2
        Assert.Equal((2, 4, 3), (a.Resolved, a.LeftRunning, a.UnstoppableCount));
        var done = AdminCommands.SettleResponse(new ResolveReport(ResolveAction.Unfreeze, 2, 0, 1, false, LeftRunning: 4), ResolveAction.Unfreeze);
        Assert.StartsWith("2 件のプロセスのフリーズを解除しました。ほかに 4 件は、フリーズしないまま進めました。守る場所 1 か所", done.Message);
    }

    // ---- the list fits in one message ----
    [Theory]
    [InlineData(10, 10)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    [InlineData(400, 60)]
    public void A_long_name_is_cut_to_its_head_and_its_end(int length, int shown)
    {
        string name = new string('a', Math.Max(0, length - 19)) + new string('z', Math.Min(length, 19));
        string cut = WatchEngine.ShortName(name);
        Assert.Equal(shown, cut.Length);
        if (length > 60) Assert.Equal(new string('a', 40) + "…" + new string('z', 19), cut);
        else Assert.Equal(name, cut);
    }

    [Fact]
    public void A_surrogate_pair_is_not_cut_in_two()
    {
        string pair = "\U0001F600";
        string cut = WatchEngine.ShortName(new string('a', 39) + pair + new string('b', 40) + pair + new string('c', 18));
        Assert.Equal(new string('a', 39) + "…" + new string('c', 18), cut);
    }

    [Fact]
    public async Task Three_hundred_long_Japanese_names_answer_within_one_message()
    {
        using var h = new AdminHarness();
        var id = AdminHarness.Id(h.Kids.Sleeper());
        h.Engine.Absorb(Outcome(Enumerable.Range(100, 300).Select(i => Row(id, i, name: new string('長', 300) + ".exe")).ToArray()));
        var sw = Stopwatch.StartNew();
        var reply = (await h.Send(new AdminRequest(AdminProtocol.TerminateKind, AdminHarness.Pw))).Response!;
        _out.WriteLine("300 rows, no job: " + sw.ElapsedMilliseconds + " ms (password check included)");
        Assert.Equal((50, 300), (reply.Unstoppable!.Count, reply.UnstoppableCount));
        int bytes = JsonSerializer.SerializeToUtf8Bytes(reply, IpcProtocol.Json).Length;
        _out.WriteLine("answer bytes: " + bytes);
        Assert.True(bytes < IpcProtocol.MaxMessageBytes);
    }
}
