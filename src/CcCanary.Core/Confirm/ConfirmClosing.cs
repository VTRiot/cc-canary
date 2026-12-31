using CcCanary.Core.Language;

namespace CcCanary.Core.Confirm;

// Whether the confirmation exe should wait for Enter before it ends (so the person can read the last line).
// Wait only when the exe owns its console window (started by the tray: it is the only process attached) and a person is typing.
public static class ConfirmClosing
{
    public static string Message => Words.T("Enter で閉じます。");

    // consoleProcessCount: GetConsoleProcessList result (1 = only this process; 0 = failed / no console).
    public static bool ShouldWait(int consoleProcessCount, bool inputRedirected) =>
        consoleProcessCount == 1 && !inputRedirected;
}
