using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using CcCanary.Core.Ipc;

namespace CcCanary.Core.Tests.Ipc;

[Collection("PipeTiming")]   // B36 (2026-12-16): the tests that start real processes / time a pipe run alone; in parallel they disturbed each other (1-5 failures a run, 0 when not parallel)
public class AdminPipeTests
{
    private static string UniqueName() => "CcCanaryAdminTest." + Guid.NewGuid().ToString("N");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_request_reaches_the_handler_with_its_values_and_the_answer_comes_back()
    {
        var name = UniqueName();
        AdminRequest? seen = null;
        await using var server = new AdminPipeServer(name, r => { seen = r; return new AdminResponse(AdminResult.Done, "ok", 2, 0); }, adminsOnly: false);
        server.Start();
        var call = await AdminPipeClient.SendAsync(name, new AdminRequest(AdminProtocol.TerminateKind, "pw-for-test"), Limit);
        Assert.True(call.IsOk, call.Detail);
        Assert.Equal(AdminResult.Done, call.Response!.Result);
        Assert.Equal(2, call.Response.Resolved);
        Assert.Equal(AdminProtocol.TerminateKind, seen!.Kind);
        Assert.Equal("pw-for-test", seen.Password);
    }

    [Fact]
    public async Task A_handler_that_throws_gives_a_Failed_answer_not_a_dead_server()
    {
        var name = UniqueName();
        int n = 0;
        await using var server = new AdminPipeServer(name, _ => Interlocked.Increment(ref n) == 1 ? throw new InvalidOperationException("boom") : new AdminResponse(AdminResult.Done, "ok"), false);
        server.Start();
        var first = await AdminPipeClient.SendAsync(name, new AdminRequest("x"), Limit);
        Assert.Equal(AdminResult.Failed, first.Response!.Result);
        Assert.DoesNotContain("boom", first.Response.Message);   // no internal text goes out
        var second = await AdminPipeClient.SendAsync(name, new AdminRequest("x"), Limit);
        Assert.Equal(AdminResult.Done, second.Response!.Result);
    }

    [Fact]
    public async Task No_server_is_NotConnected_within_the_limit()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var call = await AdminPipeClient.SendAsync(UniqueName(), new AdminRequest("x"), TimeSpan.FromMilliseconds(500));
        Assert.Equal(AdminCallKind.NotConnected, call.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_missing_service_is_told_after_the_connect_wait_not_after_the_whole_talk_time()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var call = await AdminPipeClient.SendAsync(UniqueName(), new AdminRequest("x"), TimeSpan.FromSeconds(60), default, TimeSpan.FromMilliseconds(400));
        Assert.Equal(AdminCallKind.NotConnected, call.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "waited " + sw.Elapsed);
        sw.Restart();
        var def = await AdminPipeClient.SendAsync(UniqueName(), new AdminRequest("x"), TimeSpan.FromSeconds(60));   // default: about 5 s
        Assert.Equal(AdminCallKind.NotConnected, def.Kind);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "waited " + sw.Elapsed);
    }

    [Fact]
    public async Task A_length_over_the_limit_is_refused_and_the_handler_is_never_called()
    {
        var name = UniqueName();
        int called = 0;
        await using var server = new AdminPipeServer(name, _ => { Interlocked.Increment(ref called); return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        using (var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await c.ConnectAsync(5000);
            var head = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(head, IpcProtocol.MaxMessageBytes + 1);
            await c.WriteAsync(head);
            await c.FlushAsync();
            var buf = new byte[16];
            int n = await c.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, n);   // closed without an answer
        }
        Assert.Equal(0, called);
        // and it still serves
        Assert.True((await AdminPipeClient.SendAsync(name, new AdminRequest("x"), Limit)).IsOk);
    }

    [Fact]
    public async Task A_body_that_is_not_a_request_is_dropped_without_calling_the_handler()
    {
        var name = UniqueName();
        int called = 0;
        await using var server = new AdminPipeServer(name, _ => { Interlocked.Increment(ref called); return new AdminResponse(AdminResult.Done, "ok"); }, false);
        server.Start();
        using (var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await c.ConnectAsync(5000);
            var body = System.Text.Encoding.UTF8.GetBytes("this is not json");
            var buf = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(buf, body.Length);
            body.CopyTo(buf, 4);
            await c.WriteAsync(buf);
            await c.FlushAsync();
            Assert.Equal(0, await c.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(0, called);
    }

    [Fact]
    public async Task A_second_server_on_the_same_name_fails_at_start()
    {
        var name = UniqueName();
        await using var a = new AdminPipeServer(name, _ => new AdminResponse(AdminResult.Done, ""), false);
        a.Start();
        await using var b = new AdminPipeServer(name, _ => new AdminResponse(AdminResult.Done, ""), false);
        var e = Record.Exception(() => b.Start());   // the OS refuses a second first-instance: an access or an IO error
        Assert.True(e is UnauthorizedAccessException or IOException, e?.GetType().Name ?? "no error");
    }

    [Fact]
    public async Task The_status_pipe_does_not_take_an_admin_request()
    {
        // An admin request (right shape, any kind) sent to the status pipe is closed without an answer and never reaches anything.
        var name = UniqueName();
        int provided = 0;
        await using var status = new StatusPipeServer(name, () => { Interlocked.Increment(ref provided); throw new InvalidOperationException("must not be asked"); }, false);
        status.Start();
        using var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await c.ConnectAsync(5000);
        await IpcCodec.WriteAsync(c, new AdminRequest(AdminProtocol.TerminateKind, "pw-for-test"), CancellationToken.None);
        Assert.Equal(0, await c.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, provided);
    }

    [Fact]
    public void The_service_access_list_names_only_system_administrators_and_the_running_account_and_denies_the_network()
    {
        var sec = AdminPipeServer.AdminsOnlySecurity();
        var rules = sec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        var allowed = rules.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => (SecurityIdentifier)r.IdentityReference).ToList();
        var denied = rules.Where(r => r.AccessControlType == AccessControlType.Deny).Select(r => (SecurityIdentifier)r.IdentityReference).ToList();
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), allowed);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), allowed);
        foreach (var bad in new[] { WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.WorldSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.AnonymousSid })
            Assert.DoesNotContain(new SecurityIdentifier(bad, null), allowed);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), denied);
    }

    [Fact]
    public async Task The_service_mode_pipe_works_for_the_account_that_runs_it()
    {
        // The administrators-only list also names the running account (an explicit list replaces the default one), so a console test can talk to it.
        // Whether another ordinary user is refused is not tried here (it needs a second account).
        var name = UniqueName();
        await using var server = new AdminPipeServer(name, _ => new AdminResponse(AdminResult.Done, "ok"), adminsOnly: true);
        server.Start();
        var call = await AdminPipeClient.SendAsync(name, new AdminRequest("x"), Limit);
        Assert.True(call.IsOk, call.Detail);
    }
}
