using CcCanary.Core.Confirm;
using CcCanary.Core.Ipc;
using CcCanary.Core.Language;
using CcCanary.Core.Password;
using CcCanary.Core.State;

namespace CcCanary.Setup;

public enum GuideStep { Welcome, Password, Places, Done }

/// <summary>
/// The first-run guide without its screen: which step, what to say, what is sent to the service (the same admin pipe and requests as the confirmation window).
/// Nothing is kept on disk: what was done is what the service holds, so the guide can be closed at any point and opened again.
/// The password is held in memory only, from the step that accepts it until the last step or the close.
/// </summary>
public sealed class GuideModel(Func<Task<StatusResponse?>> readStatus, Func<AdminRequest, Task<AdminCallResult>> send)
{
    public static string UnreachableWords => Words.T("CC Canary のサービスに繋がりません（止まっているか、このウィンドウに権限がありません）。PC を再起動してください。直らなければ、インストーラをもう一度実行してください。");
    public static string AlreadySetWords => Words.T("パスワードは、もう決まっています。今のパスワードを入れてください。");

    public static string MaybeSetWords => Words.T("サービスの返事が届きませんでしたが、パスワードは決まりました。いま決めたパスワードを、もう一度入れてください。");

    private string? _password;

    public GuideStep Step { get; private set; } = GuideStep.Welcome;
    /// <summary>True: a password is already set (or an older service does not say), so the present one is asked.</summary>
    public bool AskCurrent { get; private set; }
    public bool Busy { get; private set; }
    public string Message { get; private set; } = "";
    public bool Failed { get; private set; }
    public IReadOnlyList<PlaceStatus> Places { get; private set; } = [];
    public TrayIcon Tray { get; private set; } = TrayIcon.Watching;
    /// <summary>False when the list of places could not be read the last time.</summary>
    public bool PlacesKnown { get; private set; } = true;
    public bool HoldsPassword => _password is not null;
    public event Action? Changed;

    /// <summary>What is wrong with a new password and its second typing, or null when it can be sent.</summary>
    public static string? CheckNew(string first, string second) =>
        first.Length < PasswordStore.MinLength ? Words.T("パスワードを入れてください")
        : first != second ? Words.T("2 つが一致していません")
        : null;

    public Task BeginAsync() => RunAsync(async () =>
    {
        if (await readStatus() is not { } status) { Fail(UnreachableWords); return; }
        Take(status);
        AskCurrent = status.PasswordSet != false;
        Step = GuideStep.Password;
    });

    public Task SetPasswordAsync(string first, string second) => RunAsync(async () =>
    {
        if (CheckNew(first, second) is { } problem) { Fail(problem); return; }
        if (await CallAsync(new AdminRequest(AdminProtocol.SetPasswordKind, null, first)) is not { } res)
        {
            // it may have been set although the answer did not come: then the one just typed is the present one
            if (await readStatus() is { PasswordSet: true }) { AskCurrent = true; Fail(MaybeSetWords); }
            return;
        }
        switch (res.Result)
        {
            case AdminResult.Done: await AcceptAsync(first); break;
            case AdminResult.WrongPassword: AskCurrent = true; Fail(AlreadySetWords); break;   // set meanwhile
            default: Fail(res.Message); break;
        }
    });

    public Task EnterPasswordAsync(string password) => RunAsync(async () =>
    {
        if (password.Length == 0) { Fail(Words.T("パスワードを入れてください")); return; }
        // An acknowledgement with no detection number changes nothing: the service checks the password first and then refuses the shape (ConfirmFlow reads the list the same way).
        if (await CallAsync(new AdminRequest(AdminProtocol.AcknowledgeKind, password)) is not { } res) return;
        switch (res.Result)
        {
            case AdminResult.BadRequest: await AcceptAsync(password); break;
            case AdminResult.PasswordNotSet: AskCurrent = false; Fail(res.Message); break;
            default: Fail(res.Message); break;
        }
    });

    public Task AddPlaceAsync(string folder) => RunAsync(async () =>
    {
        if (Step != GuideStep.Places || _password is null) return;
        if (await CallAsync(new AdminRequest(AdminProtocol.AddPlaceKind, _password, Place: folder)) is not { } res)
        {
            await RefreshAsync();   // it may have been done although the answer did not come
            return;
        }
        if (res.Result is AdminResult.WrongPassword or AdminResult.PasswordNotSet)
        {
            _password = null;
            AskCurrent = res.Result == AdminResult.WrongPassword;
            Step = GuideStep.Password;
            Fail(res.Message);
            return;
        }
        if (res.Result == AdminResult.Done) Message = Words.T("{0}：{1}", folder, res.Message);
        else Fail(Words.T("{0}：{1}", folder, res.Message));   // the service's reason, as it is
        await RefreshAsync();
    });

    /// <summary>Next, or "add later", from the places.</summary>
    public Task FinishAsync() => RunAsync(async () =>
    {
        await RefreshAsync();
        _password = null;
        Step = GuideStep.Done;
    });

    public void Back()
    {
        if (Busy || Step != GuideStep.Password) return;
        Step = GuideStep.Welcome;
        Message = "";
        Failed = false;
        Changed?.Invoke();
    }

    public void Forget() => _password = null;

    private async Task AcceptAsync(string password)
    {
        _password = password;
        Step = GuideStep.Places;
        await RefreshAsync();
    }

    private void Take(StatusResponse status)
    {
        Places = status.Places;
        Tray = status.Tray;
        PlacesKnown = true;
    }

    private async Task RefreshAsync()
    {
        if (await readStatus() is { } status) Take(status);
        else
        {
            // an old list is not shown as the present one
            PlacesKnown = false;
            Places = [];
        }
    }

    /// <summary>How the guide's requests reach the service: the answer is wanted in this screen's language.</summary>
    public static Func<AdminRequest, Task<AdminCallResult>> SendTo(string adminPipe) =>
        request => AdminPipeClient.SendAsync(adminPipe, request with { Lang = Words.Code(Words.Current) }, ConfirmFlow.Timeout);

    private async Task<AdminResponse?> CallAsync(AdminRequest request)
    {
        var call = await send(request);
        if (call.IsOk) return call.Response;
        Fail(call.Kind switch
        {
            AdminCallKind.NotConnected => UnreachableWords,
            AdminCallKind.Untrusted => PipeOwner.UntrustedWords,
            AdminCallKind.Timeout => Words.T("サービスが時間内に答えませんでした。少し待ってから、もう一度確かめてください。"),
            _ => Words.T("サービスの答えが読めませんでした。PC を再起動してから、もう一度開いてください。"),
        });
        return null;
    }

    private void Fail(string words)
    {
        Message = words;
        Failed = true;
    }

    // One thing at a time: a second press while the first is being answered does nothing.
    private async Task RunAsync(Func<Task> work)
    {
        if (Busy) return;
        Busy = true;
        Message = "";
        Failed = false;
        Changed?.Invoke();
        try { await work(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Fail(Words.T("うまくいきませんでした（{0}）。もう一度開いてください。", e.GetType().Name)); }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }
}
