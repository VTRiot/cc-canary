using CcCanary.Core.Confirm;

namespace CcCanary.Setup;

/// <summary>Secret: a password field. YesNo: go on / stop. Menu: which of the three things to do.</summary>
public enum AskKind { Secret, YesNo, Menu }

/// <summary>One question of the flow. The first answer counts; null means "no answer" (the flow then does not go on).</summary>
public sealed class Ask(AskKind kind, string text, string? action = null)
{
    private readonly TaskCompletionSource<string?> _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AskKind Kind { get; } = kind;
    public string Text { get; } = text;
    /// <summary>1.5.1: what the button that sends this password does (null: "次へ").</summary>
    public string? Action { get; } = action;
    public Task<string?> Reply => _reply.Task;
    public void Answer(string? value) => _reply.TrySetResult(value);
}

/// <summary>
/// The console of <see cref="ConfirmFlow"/> as a window: what is asked and sent stays in the flow, this only carries the lines and the answers.
/// The flow runs on its own thread and waits here; <paramref name="say"/> and <paramref name="ask"/> are called on that thread.
/// </summary>
public sealed class DialogConsole(Action<string> say, Action<Ask> ask) : IConfirmConsole
{
    private readonly object _gate = new();
    private Ask? _open;
    private bool _closed;

    /// <summary>The person gave up (or the window closed): the waiting question and every later one get no answer.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _open?.Answer(null);
        }
    }

    public void WriteLine(string text) => say(text);

    // The flow reads answers through ReadFreshLine and ReadSecret only. A plain read is a question this window does not know: no answer.
    public string? ReadLine(string prompt) => null;

    public string? ReadSecret(string prompt) => Wait(AskKind.Secret, prompt.TrimEnd(' ', ':'));
    public string? ReadSecret(string prompt, string action) => Wait(AskKind.Secret, prompt.TrimEnd(' ', ':'), action);

    public string? ReadFreshLine(string prompt)
    {
        if (prompt is ConfirmFlow.GoOnQuestion or ConfirmFlow.TerminateChangedQuestion or ConfirmFlow.UnfreezeChangedQuestion || prompt.Contains("承知して進めますか", StringComparison.Ordinal))
        {
            // the keys of the black window are the buttons here
            int keys = prompt.LastIndexOf("（y・", StringComparison.Ordinal);
            return Wait(AskKind.YesNo, keys > 0 ? prompt[..keys] : prompt);
        }
        if (prompt.StartsWith("番号", StringComparison.Ordinal)) return Wait(AskKind.Menu, "どれを行いますか");
        return null;
    }

    private string? Wait(AskKind kind, string text, string? action = null)
    {
        var question = new Ask(kind, text, action);
        lock (_gate)
        {
            if (_closed) return null;
            _open = question;
        }
        ask(question);
        var answer = question.Reply.GetAwaiter().GetResult();
        lock (_gate) _open = null;
        return answer;
    }
}
