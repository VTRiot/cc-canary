using System.Globalization;
using System.Security.Principal;
using CcCanary.Core.Confirm;
using CcCanary.Core.Elevation;
using CcCanary.Core.Language;

namespace CcCanary.Confirm;

// The small confirmation exe (design doc "パスワード" / "誤検知からの戻り道"). Started elevated (the tray asks Windows for it: runas / UAC), it asks for the password
// on the console and sends the request to the service's admin pipe; the service checks the password and acts.
//   CcCanary.Confirm.exe [終了 | 解凍 | パスワード | 場所を足す <フォルダ> | 場所を外す <フォルダ> | 照合の幅を変える <前の幅> <後の幅> | 照合の幅を戻す | 残る危険を承知で進める] [--pipe-name <name>] [--no-elevation-check]
// With no word it asks which one. The password is never taken from the command line.
// PROVISIONAL (development): a console, not the design's window; no one-time number from the service; the elevation check can be skipped with --no-elevation-check.
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var (language, rest) = LanguageChoice.TakeArgument(args);   // first: the words that follow are read as before
        Words.Set(LanguageChoice.Decide(language, LanguageChoice.ReadFile(LanguageChoice.DefaultFilePath()), CultureInfo.CurrentUICulture));
        args = rest;
        var code = await RunAsync(args);
        WaitForEnterIfOwnWindow();
        return code;
    }

    // When started by the tray the exe has its own console window that closes the moment the process ends; keep it so the answer can be read.
    // Not waiting (shared console, redirected input, count unavailable) keeps tests and scripted calls from hanging.
    private static void WaitForEnterIfOwnWindow()
    {
        try
        {
            var list = new uint[2];
            var n = GetConsoleProcessList(list, (uint)list.Length);   // 0 = failed; > buffer size = more than we asked for
            var count = (int)Math.Min(n, int.MaxValue);
            if (!ConfirmClosing.ShouldWait(count, Console.IsInputRedirected)) return;
            Console.WriteLine(ConfirmClosing.Message);
            Console.ReadLine();
        }
        catch { /* never block or crash the exit */ }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

    private static async Task<int> RunAsync(string[] args)
    {
        var opt = ConfirmFlow.Parse(args);
        var console = new RealConsole();
#if DEBUG
        // the benches start this exe against a pipe of their own, made by the same account (PipeOwner; compiled out of the shipped exe)
        CcCanary.Core.Ipc.PipeOwner.OwnAccountAllowed = name => name == opt.PipeName;
#endif
        if (opt.Error is null && !opt.SkipElevationCheck && !IsElevated())
        {
            console.WriteLine(Words.T("昇格していません。管理者として起動してください（画面のボタンから起動すると、管理者の権限を求めます）。"));
            return 4;
        }
        return await ConfirmFlow.RunAsync(opt, console, readElevation: ElevationCheck.ReadCurrent);
    }

    private static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

internal sealed class RealConsole : IConfirmConsole
{
    public void WriteLine(string text) => Console.WriteLine(text);

    public string? ReadLine(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine();
    }

    // B63-2: a pipe or a file is not a person at the keyboard: nothing to throw away there.
    public string? ReadFreshLine(string prompt) => ConfirmFlow.ReadFresh(prompt, Console.Write, () => Console.IsInputRedirected || FlushConsoleInputBuffer(GetStdHandle(StdInputHandle)), Console.ReadLine, WriteLine);

    private const int StdInputHandle = -10;
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool FlushConsoleInputBuffer(IntPtr input);

    public string? ReadSecret(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine();   // a pipe or a file (not a person at the keyboard)
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);   // no echo
            if (k.Key == ConsoleKey.Enter) { Console.WriteLine(); return sb.ToString(); }
            if (k.Key == ConsoleKey.Escape) { Console.WriteLine(); return null; }
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
    }
}
