using System.IO.Pipes;
using System.Security.Principal;

namespace CcCanary.Core.Ipc;

public enum StatusReadKind { Ok, NotConnected, Timeout, BadReply }

public sealed record StatusReadResult(StatusReadKind Kind, StatusResponse? Response, string Detail)
{
    public bool IsOk => Kind == StatusReadKind.Ok;
}

public enum HistoryReadKind { Ok, NotConnected, Timeout, BadReply, OldService, UnknownVersion }

public sealed record HistoryReadResult(HistoryReadKind Kind, HistoryResponse? Response, string Detail)
{
    public bool IsOk => Kind == HistoryReadKind.Ok;
}

public static class StatusPipeClient
{
    // Never blocks longer than about `timeout`. Absence of the service is a normal answer (NotConnected), not an exception.
    // connectBudget (null = none: every product caller): when given, the connect has that budget of its own and `timeout` is the wait for the answer, counted from the moment the connect is done
    // (the whole call can then take up to the two). Without it one budget (`timeout`) covers the connect and the answer together, as before. A slow connect (a loaded machine) is then not charged
    // to the answer, and does not end as NotConnected for a service that is there.
    public static async Task<StatusReadResult> ReadStatusAsync(string pipeName, TimeSpan timeout, CancellationToken ct = default, TimeSpan? connectBudget = null)
    {
        var (kind, response, detail) = await AskAsync<StatusResponse>(pipeName, IpcProtocol.ReadStatusKind, timeout, ct, connectBudget).ConfigureAwait(false);
        return new StatusReadResult(kind, response, detail);
    }

    /// <summary>1.4: the history, asked only of a service whose version (from the status answer) has it: otherwise nothing is connected or sent. The owner of the pipe is checked again.</summary>
    public static async Task<HistoryReadResult> ReadHistoryAsync(string pipeName, string? serviceVersion, TimeSpan timeout, CancellationToken ct = default, TimeSpan? connectBudget = null)
    {
        var support = HistoryVersions.Of(serviceVersion);
        if (support == HistorySupport.TooOld) return new(HistoryReadKind.OldService, null, "the service is older than 1.4.0");
        if (support == HistorySupport.VersionUnreadable) return new(HistoryReadKind.UnknownVersion, null, "the service version cannot be read");
        var (kind, response, detail) = await AskAsync<HistoryResponse>(pipeName, IpcProtocol.ReadHistoryKind, timeout, ct, connectBudget).ConfigureAwait(false);
        if (kind == StatusReadKind.Ok && (response!.Format != HistoryResponse.CurrentFormat || response.Items is null))
            return new(HistoryReadKind.BadReply, null, "the answer has another form");
        return new(kind switch
        {
            StatusReadKind.Ok => HistoryReadKind.Ok,
            StatusReadKind.NotConnected => HistoryReadKind.NotConnected,
            StatusReadKind.Timeout => HistoryReadKind.Timeout,
            _ => HistoryReadKind.BadReply,
        }, response, detail);
    }

    private static async Task<(StatusReadKind Kind, T? Response, string Detail)> AskAsync<T>(string pipeName, string request, TimeSpan timeout, CancellationToken ct, TimeSpan? connectBudget) where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(connectBudget ?? timeout);
        var stage = "connect";
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            // a pipe the service did not make is no service: its "watching" is not believed
            if (!PipeOwner.Check(pipe, pipeName)) return (StatusReadKind.NotConnected, null, "the pipe is not owned by SYSTEM or Administrators");
            stage = "talk";
            if (connectBudget is not null) cts.CancelAfter(timeout);   // the answer's budget starts now (replaces the connect's)
            await IpcCodec.WriteAsync(pipe, new StatusRequest(request), cts.Token).ConfigureAwait(false);
            var res = await IpcCodec.ReadAsync<T>(pipe, cts.Token).ConfigureAwait(false);
            return (StatusReadKind.Ok, res, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return stage == "connect"
                ? (StatusReadKind.NotConnected, null, "no service on the pipe")
                : (StatusReadKind.Timeout, null, "the service did not answer in time");
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException or UnauthorizedAccessException)
        {
            return stage == "connect"
                ? (StatusReadKind.NotConnected, null, e.Message)
                : (StatusReadKind.BadReply, null, e.Message);
        }
    }
}
