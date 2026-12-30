using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace CcCanary.Core.Ipc;

// Takes the requests of the confirmation exe on a named pipe of its own (the "管理の口"). The handler is called once per request.
// A request is read (limited in time and size) and answered; anything unreadable only loses its own connection.
public sealed class AdminPipeServer : IAsyncDisposable
{
    private const int MaxParallel = 4;   // few: every request may cost a slow password check
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Func<AdminRequest, AdminResponse> _handler;
    private readonly bool _adminsOnly;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(MaxParallel);
    private Task? _loop;

    /// <param name="adminsOnly">true (the service): SYSTEM and Administrators (and the running account) only; everyone else, and the network, is refused. false: the default access list (tests, console runs).</param>
    public AdminPipeServer(string pipeName, Func<AdminRequest, AdminResponse> handler, bool adminsOnly)
    {
        _name = pipeName;
        _handler = handler;
        _adminsOnly = adminsOnly;
    }

    public void Start()
    {
        if (_loop != null) throw new InvalidOperationException("already started");
        var first = Create(first: true);   // made here so a second server on the same name fails here
        _loop = Task.Run(() => AcceptLoop(first));
    }

    /// <summary>The access list of the pipe in the service. The running account is added because an explicit list replaces the default one and the server must be able to make further instances.</summary>
    public static PipeSecurity AdminsOnlySecurity()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var self = WindowsIdentity.GetCurrent().User;
        if (self != null) sec.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return sec;
    }

    private NamedPipeServerStream Create(bool first)
    {
        var opts = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        if (!_adminsOnly)
            return new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, opts);
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, opts, 0, 0, AdminsOnlySecurity());
    }

    private async Task AcceptLoop(NamedPipeServerStream pipe)
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { pipe.Dispose(); return; }
            catch (IOException) { pipe.Dispose(); pipe = Create(first: false); continue; }

            var current = pipe;
            pipe = Create(first: false);
            if (!_gate.Wait(0)) { current.Dispose(); continue; }   // too many at once: drop, never queue
            _ = Task.Run(async () =>
            {
                try { await Serve(current, ct).ConfigureAwait(false); }
                finally { _gate.Release(); }
            }, CancellationToken.None);
        }
        pipe.Dispose();
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using (pipe)
        {
            try
            {
                AdminRequest req;
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    cts.CancelAfter(ReadLimit);
                    req = await IpcCodec.ReadAsync<AdminRequest>(pipe, cts.Token).ConfigureAwait(false);
                }
                AdminResponse res;
                try { res = _handler(req); }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    res = new AdminResponse(AdminResult.Failed, "the service failed on the request: " + e.GetType().Name);
                }
                // The answer is not limited by the read limit: a termination may take a few seconds.
                await IpcCodec.WriteAsync(pipe, res, stop).ConfigureAwait(false);
                pipe.WaitForPipeDrain();
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidDataException or EndOfStreamException or IOException)
            {
                // A broken or slow client only loses its own connection.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loop != null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        _cts.Dispose();
    }
}
