using System.IO.Pipes;
using System.Security.Principal;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tests.Ipc;

// 1.4 stage A, T4: which services are asked for the history, and what an old or a false one gets.
[Collection("PipeTiming")]
public class HistoryClientTests
{
    private static string Name(string head = "CcCanaryTest.") => head + Guid.NewGuid().ToString("N");

    private static StatusResponse Sample() => new(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching,
        new[] { new PlaceStatus("C:\\x", PlaceState.P2Watching) }, "1.4.0.0", new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero));

    private static Task<HistoryReadResult> Ask(string name, string? version) =>
        StatusPipeClient.ReadHistoryAsync(name, version, TimeSpan.FromSeconds(5), connectBudget: TimeSpan.FromSeconds(10));

    [Theory]
    [InlineData("1.3.3.0", HistoryReadKind.OldService)]
    [InlineData("0", HistoryReadKind.UnknownVersion)]
    [InlineData("", HistoryReadKind.UnknownVersion)]
    [InlineData(null, HistoryReadKind.UnknownVersion)]
    public async Task T4_an_old_or_unreadable_version_is_not_even_connected_to(string? version, HistoryReadKind expected)
    {
        var name = Name();
        await using var fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = fake.WaitForConnectionAsync();
        Assert.Equal(expected, (await Ask(name, version)).Kind);
        Assert.False(accept.IsCompleted);
    }

    [Theory]
    [InlineData("1.4.0.0")]
    [InlineData("1.4.0")]
    [InlineData("2.0")]
    public async Task T4_a_new_enough_service_answers(string version)
    {
        var name = Name();
        var answer = HistoryResponse.Failed(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)) with { Ok = true, NotShown = 3, WatchedMinutes = new byte[] { 0, 15 } };
        await using var server = new StatusPipeServer(name, Sample, restrictToLogonUsers: false, history: () => Task.FromResult(answer));
        server.Start();
        var r = await Ask(name, version);
        Assert.True(r.IsOk, r.Detail);
        Assert.Equal(3, r.Response!.NotShown);
        Assert.Equal(new byte[] { 0, 15 }, r.Response.WatchedMinutes);
    }

    [Fact]
    public async Task T4_a_server_without_history_closes_and_the_status_goes_on()
    {
        var name = Name();
        await using var server = new StatusPipeServer(name, Sample, restrictToLogonUsers: false);
        server.Start();
        Assert.Equal(HistoryReadKind.BadReply, (await Ask(name, "1.4.0")).Kind);
        Assert.True((await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(5), connectBudget: TimeSpan.FromSeconds(10))).IsOk);
    }

    [Fact]
    public async Task T4_a_pipe_of_another_owner_gets_no_byte()
    {
        using var me = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) return;   // an elevated run makes pipes the product trusts
        var name = Name("CcCanaryUntrusted.");
        await using var fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = fake.WaitForConnectionAsync();   // waiting before the client comes: it leaves at once
        var asked = Ask(name, "1.4.0");
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        var got = fake.ReadAsync(new byte[16]);
        Assert.Equal(HistoryReadKind.NotConnected, (await asked).Kind);
        Assert.Equal(0, await got.AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task T4_an_answer_of_another_form_is_a_bad_reply()
    {
        var name = Name();
        await using var server = new StatusPipeServer(name, Sample, restrictToLogonUsers: false,
            history: () => Task.FromResult(HistoryResponse.Failed(DateTimeOffset.Now) with { Format = 2 }));
        server.Start();
        Assert.Equal(HistoryReadKind.BadReply, (await Ask(name, "1.4.0")).Kind);
    }
}
