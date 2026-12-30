using System.Buffers.Binary;
using System.IO.Pipes;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;
using CcCanary.Core.Tray;

namespace CcCanary.Core.Tests.Ipc;

[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class IpcTests
{
    private static string UniqueName() => "CcCanaryTest." + Guid.NewGuid().ToString("N");

    private static StatusResponse Sample(string version = "1.2.3") =>
        new(OverallState.S3Watching, ServiceCondition.Watching, TrayIcon.Watching,
            new[] { new PlaceStatus("C:\\x", PlaceState.P2Watching) }, version, new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero));

    [Fact]
    public async Task Client_reads_status_from_server()
    {
        var name = UniqueName();
        await using var server = new StatusPipeServer(name, () => Sample(), restrictToLogonUsers: false);
        server.Start();
        var r = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(5));
        Assert.True(r.IsOk, r.Detail);
        Assert.Equal(Sample(), r.Response! with { Places = r.Response.Places }, new ResponseComparer());
        Assert.Equal(OverallState.S3Watching, r.Response!.Overall);
        Assert.Equal("1.2.3", r.Response.ServiceVersion);
        Assert.Equal(PlaceState.P2Watching, Assert.Single(r.Response.Places).State);
    }

    [Fact]
    public async Task Server_answers_many_times()
    {
        var name = UniqueName();
        var n = 0;
        await using var server = new StatusPipeServer(name, () => Sample("v" + Interlocked.Increment(ref n)), false);
        server.Start();
        for (var i = 0; i < 5; i++)
            Assert.True((await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(5))).IsOk);
        Assert.Equal(5, n);
    }

    [Fact]
    public async Task No_server_means_NotConnected_within_limit()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await StatusPipeClient.ReadStatusAsync(UniqueName(), TimeSpan.FromMilliseconds(500));
        Assert.Equal(StatusReadKind.NotConnected, r.Kind);
        Assert.Null(r.Response);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "must not hang: " + sw.Elapsed);
    }

    [Fact]
    public async Task Silent_server_means_Timeout_not_a_hang()
    {
        var name = UniqueName();
        await using var fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var accept = fake.WaitForConnectionAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // The connect has a budget of its own (10 s: a slow connect while the whole suite starts at once must not end as NotConnected); the wait for the answer has 500 ms from the connect.
        var r = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromMilliseconds(500), connectBudget: TimeSpan.FromSeconds(10));
        Assert.Equal(StatusReadKind.Timeout, r.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), "the answer budget (500 ms) must start after the connect and end the wait, not the connect's 10 s: " + sw.Elapsed);
        await accept;
    }

    // t32: the flaky one made deterministic. The service appears 400 ms after the client began to connect (a slow connect: no load, the time is a real wait of the pipe's own),
    // longer than the 150 ms the answer is given. The connect has its own 10 s, so this is a silent server's Timeout, never NotConnected. (With one budget of 150 ms the connect itself ends as NotConnected.)
    [Fact]
    public async Task A_connect_slower_than_the_answer_budget_is_not_charged_to_it()
    {
        var name = UniqueName();
        NamedPipeServerStream? fake = null;
        Task? accept = null;
        var appears = Task.Run(async () =>
        {
            await Task.Delay(400);
            fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            accept = fake.WaitForConnectionAsync();
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var r = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromMilliseconds(150), connectBudget: TimeSpan.FromSeconds(10));
            Assert.Equal(StatusReadKind.Timeout, r.Kind);
            Assert.InRange(sw.Elapsed.TotalMilliseconds, 350, 6000);   // after the connect (400 ms), the answer waited its own 150 ms, not the connect's 10 s
            await appears;
            await accept!;
        }
        finally { if (fake is not null) await fake.DisposeAsync(); }
    }

    [Fact]
    public async Task Client_refuses_answer_longer_than_limit()
    {
        var name = UniqueName();
        await using var fake = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serving = Task.Run(async () =>
        {
            await fake.WaitForConnectionAsync();
            await IpcCodec.ReadAsync<StatusRequest>(fake, CancellationToken.None);
            var head = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(head, IpcProtocol.MaxMessageBytes + 1); // announces too much; sends none
            await fake.WriteAsync(head);
            await fake.FlushAsync();
            await Task.Delay(1500);
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(5));
        Assert.Equal(StatusReadKind.BadReply, r.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.4), "refused at once, did not wait for the body: " + sw.Elapsed);
        await serving;
    }

    [Fact]
    public async Task Codec_refuses_oversize_on_both_sides()
    {
        using var ms = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IpcCodec.WriteAsync(ms, Sample(new string('a', 200)), CancellationToken.None, maxBytes: 100));
        var head = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(head, -1);
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcCodec.ReadAsync<StatusResponse>(new MemoryStream(head), CancellationToken.None));
        BinaryPrimitives.WriteInt32LittleEndian(head, 101);
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcCodec.ReadAsync<StatusResponse>(new MemoryStream(head), CancellationToken.None, 100));
    }

    [Fact]
    public async Task Codec_roundtrips_and_rejects_garbage()
    {
        using var ms = new MemoryStream();
        await IpcCodec.WriteAsync(ms, Sample(), CancellationToken.None);
        ms.Position = 0;
        var back = await IpcCodec.ReadAsync<StatusResponse>(ms, CancellationToken.None);
        Assert.Equal(TrayIcon.Watching, back.Tray);

        var junk = new byte[] { 3, 0, 0, 0, (byte)'x', (byte)'y', (byte)'z' };
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcCodec.ReadAsync<StatusResponse>(new MemoryStream(junk), CancellationToken.None));
        await Assert.ThrowsAsync<EndOfStreamException>(() => IpcCodec.ReadAsync<StatusResponse>(new MemoryStream(new byte[] { 9, 0, 0, 0, 1 }), CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_request_kind_gets_no_answer()
    {
        var name = UniqueName();
        await using var server = new StatusPipeServer(name, () => Sample(), false);
        server.Start();
        await using var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await c.ConnectAsync(5000);
        await IpcCodec.WriteAsync(c, new StatusRequest("DeleteEverything"), CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => IpcCodec.ReadAsync<StatusResponse>(c, new CancellationTokenSource(3000).Token));
    }

    [Fact]
    public async Task Second_server_on_same_name_is_refused()
    {
        var name = UniqueName();
        await using var a = new StatusPipeServer(name, () => Sample(), false);
        a.Start();
        await using var b = new StatusPipeServer(name, () => Sample(), false);
        Assert.ThrowsAny<SystemException>(() => b.Start()); // squatting refused (UnauthorizedAccess or IO)
    }

    [Fact]
    public async Task Logon_users_acl_server_still_answers_same_user()
    {
        var name = UniqueName();
        await using var server = new StatusPipeServer(name, () => Sample(), restrictToLogonUsers: true);
        server.Start();
        Assert.True((await StatusPipeClient.ReadStatusAsync(name, TimeSpan.FromSeconds(5))).IsOk);
    }

    [Theory]
    [InlineData(ServiceCondition.Watching, "見張り中")]
    [InlineData(ServiceCondition.Partial, "一部見張れていない")]
    [InlineData(ServiceCondition.Alert, "警戒中")]
    [InlineData(ServiceCondition.Disconnected, "止まっている")]
    public void Tray_wording(ServiceCondition c, string expected) => Assert.Equal(expected, TrayWording.For(c));

    [Fact]
    public void Every_condition_has_wording_within_tooltip_limit()
    {
        foreach (var c in Enum.GetValues<ServiceCondition>())
            Assert.InRange(TrayWording.TooltipFor(c).Length, 1, 127);
    }

    private sealed class ResponseComparer : IEqualityComparer<StatusResponse>
    {
        public bool Equals(StatusResponse? x, StatusResponse? y) =>
            x != null && y != null && x.Overall == y.Overall && x.Condition == y.Condition && x.Tray == y.Tray
            && x.ServiceVersion == y.ServiceVersion && x.AnsweredAt == y.AnsweredAt && x.Places.Count == y.Places.Count;
        public int GetHashCode(StatusResponse o) => 0;
    }
}
