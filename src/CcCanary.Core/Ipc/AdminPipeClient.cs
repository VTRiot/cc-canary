using System.IO.Pipes;
using System.Security.Principal;

namespace CcCanary.Core.Ipc;

public enum AdminCallKind { Ok, NotConnected, Timeout, BadReply, Untrusted }

public sealed record AdminCallResult(AdminCallKind Kind, AdminResponse? Response, string Detail)
{
    public bool IsOk => Kind == AdminCallKind.Ok;
}

public static class AdminPipeClient
{
    /// <summary>Sends one request and waits for the answer, at most about <paramref name="timeout"/>. The absence of the service is a normal answer (NotConnected), not an exception.</summary>
    /// <param name="connectTimeout">How long to wait for the service's pipe to appear (default 5 s): a missing service is told at once, not after the whole <paramref name="timeout"/>.</param>
    public static async Task<AdminCallResult> SendAsync(string pipeName, AdminRequest request, TimeSpan timeout, CancellationToken ct = default, TimeSpan? connectTimeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(connectTimeout is { } c && c < timeout ? c : (connectTimeout is null && TimeSpan.FromSeconds(5) < timeout ? TimeSpan.FromSeconds(5) : timeout));
        var stage = "connect";
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            stage = "talk";
            // before anything is sent: the request carries the password
            if (!PipeOwner.Check(pipe, pipeName)) return new AdminCallResult(AdminCallKind.Untrusted, null, "the pipe is not owned by SYSTEM or Administrators");
            cts.CancelAfter(timeout);   // the time for the talk itself starts now
            await IpcCodec.WriteAsync(pipe, request, cts.Token).ConfigureAwait(false);
            var res = await IpcCodec.ReadAsync<AdminResponse>(pipe, cts.Token).ConfigureAwait(false);
            return new AdminCallResult(AdminCallKind.Ok, res, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return stage == "connect"
                ? new AdminCallResult(AdminCallKind.NotConnected, null, "no service on the admin pipe")
                : new AdminCallResult(AdminCallKind.Timeout, null, "the service did not answer in time");
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException or UnauthorizedAccessException)
        {
            return stage == "connect"
                ? new AdminCallResult(AdminCallKind.NotConnected, null, e.Message)
                : new AdminCallResult(AdminCallKind.BadReply, null, e.Message);
        }
    }
}
