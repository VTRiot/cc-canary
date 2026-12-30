using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace CcCanary.Core.Ipc;

// Answers "read the status" on a named pipe. The provider is called per request.
public sealed class StatusPipeServer : IAsyncDisposable
{
    private const int MaxParallel = 16;
    private static readonly TimeSpan DefaultPerClientLimit = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _perClientLimit;
    private readonly string _name;
    private readonly Func<StatusResponse> _provider;
    private readonly bool _restrictToLogonUsers;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(MaxParallel);
    private Task? _loop;
    private readonly Func<Task<HistoryResponse>>? _history;
    private readonly SemaphoreSlim _historyGate = new(1);   // one history request holds a place at a time: the others are dropped, never queued

    // restrictToLogonUsers=true: SYSTEM/Administrators full control, logged-on (authenticated) users read+write the pipe, network denied.
    // (The server only ever answers status reads, so write access is just the request channel.) false: default ACL (tests).
    // perClientLimit: the longest one client can hold one of the places, from its connect to the end (null = 5 s; tests give a short one).
    // history (1.4, null = none: that kind gets no answer): it must not block the caller and must answer within the limit of one client.
    public StatusPipeServer(string pipeName, Func<StatusResponse> provider, bool restrictToLogonUsers, TimeSpan? perClientLimit = null, Func<Task<HistoryResponse>>? history = null)
    {
        _history = history;
        _perClientLimit = perClientLimit ?? DefaultPerClientLimit;
        _name = pipeName;
        _provider = provider;
        _restrictToLogonUsers = restrictToLogonUsers;
    }

    public void Start()
    {
        if (_loop != null) throw new InvalidOperationException("already started");
        // First instance is created synchronously so a second server on the same name fails here, not silently.
        var first = Create(first: true);
        _loop = Task.Run(() => AcceptLoop(first));
    }

    private NamedPipeServerStream Create(bool first)
    {
        var opts = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        if (!_restrictToLogonUsers)
            return new NamedPipeServerStream(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, opts);
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // The process's own account must be able to create further instances (an explicit ACL replaces the default one).
        var self = WindowsIdentity.GetCurrent().User;
        if (self != null)
            sec.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, opts, 0, 0, sec);
    }

    private async Task AcceptLoop(NamedPipeServerStream pipe)
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { pipe.Dispose(); return; }
            catch (IOException) { pipe.Dispose(); pipe = Create(first: false); continue; }

            var current = pipe;
            pipe = Create(first: false);
            if (!_gate.Wait(0)) { current.Dispose(); continue; } // too many at once: drop, never queue
            var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_perClientLimit);   // from the connect: a late start of the task below is inside the limit too
            _ = Task.Run(async () =>
            {
                try { using (limit) await Serve(current, limit).ConfigureAwait(false); }
                finally { _gate.Release(); }
            }, CancellationToken.None);
        }
        pipe.Dispose();
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationTokenSource cts)
    {
        using (pipe)
        {
            try
            {
                var req = await IpcCodec.ReadAsync<StatusRequest>(pipe, cts.Token).ConfigureAwait(false);
                // Unknown kinds get no answer: closing is the refusal.
                if (req.Kind == IpcProtocol.ReadStatusKind)
                {
                    await IpcCodec.WriteAsync(pipe, StatusFit.Fit(_provider()), cts.Token).ConfigureAwait(false);
                    await ClientCloses(pipe, cts.Token).ConfigureAwait(false);
                }
                else if (req.Kind == IpcProtocol.ReadHistoryKind && _history is not null)
                {
                    if (!_historyGate.Wait(0)) return;
                    try
                    {
                        var answer = await _history().WaitAsync(cts.Token).ConfigureAwait(false);   // inside the limit of this client; the reading itself goes on for the next one
                        await IpcCodec.WriteAsync(pipe, answer, cts.Token, json: IpcProtocol.HistoryJson).ConfigureAwait(false);
                        await ClientCloses(pipe, cts.Token).ConfigureAwait(false);
                    }
                    finally { _historyGate.Release(); }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidDataException or EndOfStreamException or IOException)
            {
                // A broken or slow client only loses its own connection.
            }
        }
    }

    // Closing now could throw away what the client has not read yet. The client closes when it has the whole answer: wait for that, inside the same limit
    // (WaitForPipeDrain takes no limit; measured, the write above already ends only when all is read, but Windows does not promise that).
    private static async Task ClientCloses(NamedPipeServerStream pipe, CancellationToken ct) => await pipe.ReadAsync(new byte[1], ct).ConfigureAwait(false);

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
