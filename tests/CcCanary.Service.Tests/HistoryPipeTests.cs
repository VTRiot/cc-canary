using System.Reflection;
using CcCanary.Core.Ipc;

namespace CcCanary.Service.Tests;

// 1.4 stage A, T3: reading the history takes none of the engine's locks and never holds up the watching, the status or the admin pipe. Every pipe name is a new one.
[Collection("RealFreeze")]
public class HistoryPipeTests
{
    private static string Name() => "CcCanaryHistoryTest." + Guid.NewGuid().ToString("N");

    private static AdminHarness Harness() => new(tweak: o => o with { HistoryPeriod = Timeout.InfiniteTimeSpan });

    private static Task<HistoryReadResult> Ask(string pipe) =>
        StatusPipeClient.ReadHistoryAsync(pipe, "1.4.0", TimeSpan.FromSeconds(8), connectBudget: TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData("_state")]
    [InlineData("_io")]
    [InlineData("_historyTick")]
    public async Task T3_history_answers_while_an_engine_lock_is_held(string field)
    {
        using var h = Harness();
        h.RingWith(h.Kids.Sleeper());
        h.Engine.HistoryTickForTest();
        h.Engine.PublishWatchedForTest();
        object gate = typeof(WatchEngine).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(h.Engine)!;
        var reader = new HistoryReader(() => h.Engine.ReadHistory(DateTimeOffset.Now), wait: TimeSpan.FromSeconds(20));   // nothing to reuse: it really reads
        using var held = new ManualResetEventSlim();
        using var let = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (gate) { held.Set(); let.Wait(30000); } });
        holder.Start();
        try
        {
            Assert.True(held.Wait(10000));
            var r = await reader.AnswerAsync();
            Assert.True(r.Ok, "not answered while " + field + " was held");
            Assert.Single(r.Items);
            Assert.NotNull(r.WatchedMinutes);
        }
        finally { let.Set(); holder.Join(); }
    }

    // The order is fixed by the answer the test holds back, not by a clock: the first request keeps its place until the test gives the answer.
    [Fact]
    public async Task T3_a_history_request_that_waits_holds_up_nothing_and_a_second_one_is_dropped()
    {
        using var h = Harness();
        var answer = new TaskCompletionSource<HistoryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        string pipe = Name();
        await using var server = new StatusPipeServer(pipe, h.Status, restrictToLogonUsers: false, perClientLimit: TimeSpan.FromSeconds(60), history: () =>
        {
            if (Interlocked.Increment(ref asked) == 1) { entered.SetResult(); return answer.Task; }
            return Task.FromResult(HistoryResponse.Failed(DateTimeOffset.Now));
        });
        server.Start();
        var first = StatusPipeClient.ReadHistoryAsync(pipe, "1.4.0", TimeSpan.FromSeconds(50), connectBudget: TimeSpan.FromSeconds(10));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HistoryReadKind.BadReply, (await Ask(pipe)).Kind);
        Assert.Equal(1, asked);
        var status = await StatusPipeClient.ReadStatusAsync(pipe, TimeSpan.FromSeconds(8), connectBudget: TimeSpan.FromSeconds(10));
        Assert.True(status.IsOk, status.Detail);
        var admin = await AdminPipeClient.SendAsync(h.AdminPipe, new AdminRequest(AdminProtocol.GetAttributionSettingsKind), TimeSpan.FromSeconds(8));
        Assert.True(admin.IsOk, admin.Detail);
        var sleeper = h.Kids.Sleeper();
        h.RingWith(sleeper);
        Assert.True(AdminHarness.IsFrozen(sleeper));

        answer.SetResult(HistoryResponse.Failed(DateTimeOffset.Now));
        Assert.True((await first).IsOk);
        // the place is free again
        Assert.True(Wait.Until(() => Ask(pipe).GetAwaiter().GetResult().IsOk, 20000));
    }

    // The provider never answers: the limit of the client gives the place back, and the next request is served.
    [Fact]
    public async Task T3_a_provider_that_does_not_answer_gives_the_place_back_at_the_limit_of_the_client()
    {
        int asked = 0;
        string pipe = Name();
        using var h = Harness();
        await using var server = new StatusPipeServer(pipe, h.Status, restrictToLogonUsers: false, perClientLimit: TimeSpan.FromMilliseconds(500), history: () =>
            Interlocked.Increment(ref asked) == 1 ? new TaskCompletionSource<HistoryResponse>().Task : Task.FromResult(HistoryResponse.Failed(DateTimeOffset.Now)));
        server.Start();
        Assert.Equal(HistoryReadKind.BadReply, (await Ask(pipe)).Kind);
        Assert.True(Wait.Until(() => Ask(pipe).GetAwaiter().GetResult().IsOk, 20000), "the place was not given back");
    }

    [Fact]
    public async Task T3_a_stuck_read_is_answered_as_not_ok_and_is_not_started_again()
    {
        using var release = new ManualResetEventSlim();
        int reads = 0;
        var reader = new HistoryReader(() =>
        {
            Interlocked.Increment(ref reads);
            release.Wait(60000);
            return HistoryResponse.Failed(DateTimeOffset.Now) with { Ok = true };
        }, wait: TimeSpan.FromMilliseconds(50));
        try
        {
            Assert.False((await reader.AnswerAsync()).Ok);
            Assert.False((await reader.AnswerAsync()).Ok);
            Assert.True(Volatile.Read(ref reads) <= 1);
            release.Set();
            Assert.True(Wait.Until(() => reader.AnswerAsync().GetAwaiter().GetResult().Ok));
            Assert.Equal(1, reads);
        }
        finally { release.Set(); }
    }

    [Fact]
    public void T3_the_waits_of_the_product_are_two_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), HistoryReader.WaitDefault);
        Assert.Equal(TimeSpan.FromSeconds(2), HistoryReader.ReuseDefault);
    }

    [Fact]
    public async Task T3_an_answer_is_given_again_for_two_seconds()
    {
        int reads = 0;
        var now = TimeSpan.Zero;
        var reader = new HistoryReader(() => { reads++; return HistoryResponse.Failed(DateTimeOffset.Now); }, clock: () => now);
        await reader.AnswerAsync();
        now = TimeSpan.FromSeconds(2);
        await reader.AnswerAsync();
        Assert.Equal(1, reads);
        now = TimeSpan.FromSeconds(2.001);
        await reader.AnswerAsync();
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task T3_a_read_that_throws_is_not_ok_and_the_next_one_reads()
    {
        int reads = 0;
        var now = TimeSpan.Zero;
        var reader = new HistoryReader(() => ++reads == 1 ? throw new InvalidOperationException("test") : HistoryResponse.Failed(DateTimeOffset.Now) with { Ok = true }, clock: () => now);
        Assert.False((await reader.AnswerAsync()).Ok);
        now = TimeSpan.FromSeconds(3);
        Assert.True((await reader.AnswerAsync()).Ok);
    }
}
