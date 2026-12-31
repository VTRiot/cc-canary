using System.Runtime.InteropServices;
using System.Security.Principal;
using CcCanary.Core.Language;
using Microsoft.Win32.SafeHandles;

namespace CcCanary.Core.Elevation;

/// <summary>Can a program in an administrator's account get administrator rights on this PC without the confirmation screen? (B57)
/// Prompts means only "the setting asks for a confirmation"; it does NOT mean an AI cannot stop CC Canary.</summary>
public enum ElevationVerdict { NoPrompt, Prompts, Unknown }

/// <summary>The kind of this process's own token (TOKEN_ELEVATION_TYPE, or not readable).</summary>
public enum TokenKind { Unreadable, Default, Full, Limited }

/// <summary>A verdict and when it was read.</summary>
public sealed record ElevationReading(ElevationVerdict Verdict, DateTimeOffset At);

/// <summary>
/// Reads (never writes) the three machine values and this process's token, and judges them. The tray and the confirmation exe use this one place.
/// Table: plan 20261222_2320_B57 section 1-1; the token rule: section 10-2 item 2.
/// </summary>
public static class ElevationCheck
{
    public const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    public const string EnableLua = "EnableLUA";
    public const string ConsentPrompt = "ConsentPromptBehaviorAdmin";
    public const string AdminApprovalMode = "TypeOfAdminApprovalMode";

    /// <param name="readValue">The value of one name under PolicyKey: null only when the value is absent; throws when it cannot be read (also when the key cannot be opened).</param>
    public static ElevationVerdict JudgeMachine(Func<string, object?> readValue)
    {
        // null = "X" of the table: absent, not a DWORD, out of range or unreadable.
        int? lua = Dword(readValue, EnableLua, 1);
        int? consent = Dword(readValue, ConsentPrompt, 5);
        // T alone tells "absent" (the mechanism of today) from "unreadable" (the other side).
        bool todays;
        try { todays = readValue(AdminApprovalMode) is null or 1; }
        catch { todays = false; }

        if (lua == 0) return ElevationVerdict.NoPrompt;                    // UAC off: rows 1-6
        if (todays && consent == 0) return ElevationVerdict.NoPrompt;      // rows 7, 13
        if (lua == 1 && todays && consent is >= 1) return ElevationVerdict.Prompts;   // row 8
        return ElevationVerdict.Unknown;
    }

    /// <summary>A token that is not split and already has the administrator role (UAC off, or the built-in Administrator) asks nothing, whatever the values say.
    /// Full (a window elevated through a confirmation) and an unreadable kind do not raise.</summary>
    public static ElevationVerdict WithToken(ElevationVerdict machine, TokenKind kind, bool hasAdminRole) =>
        kind == TokenKind.Default && hasAdminRole ? ElevationVerdict.NoPrompt : machine;

    /// <summary>This PC, now: the values are read at every call, the token once (it does not change while the process runs). Never throws.</summary>
    public static ElevationVerdict ReadCurrent()
    {
        var (kind, admin) = OwnToken.Value;
        return WithToken(JudgeMachine(ReadPolicyValue), kind, admin);
    }

    // One call gives the kind and the number together, so a value that changes meanwhile cannot mix the two. A value of another kind is an error of the call (RRF_RT_REG_DWORD).
    private static object? ReadPolicyValue(string name)
    {
        int size = sizeof(int);
        return FromQuery(RegGetValueW(HkeyLocalMachine, PolicyKey, name, RrfDword64View, IntPtr.Zero, out int data, ref size), size, data);
    }

    /// <summary>The answer of the call: 0 = the DWORD (only with all 4 bytes: a value stored short is not a number); 2 (file not found) = the value or the key is absent; anything else = it cannot be read, which is never "absent".</summary>
    internal static object? FromQuery(int error, int size, int data) => error switch
    {
        0 when size == sizeof(int) => data,
        2 => null,
        _ => throw new IOException("the value is not a readable DWORD (error " + error + ", " + size + " bytes)"),
    };

    private static readonly IntPtr HkeyLocalMachine = unchecked((int)0x80000002);
    private const int RrfDword64View = 0x10 | 0x10000;   // RRF_RT_REG_DWORD | RRF_SUBKEY_WOW6464KEY

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(IntPtr key, string subKey, string value, int flags, IntPtr type, out int data, ref int size);

    private static int? Dword(Func<string, object?> readValue, string name, int max)
    {
        try { return readValue(name) is int v && v >= 0 && v <= max ? v : null; }
        catch { return null; }
    }

    private static readonly Lazy<(TokenKind Kind, bool Admin)> OwnToken = new(ReadOwnToken);

    internal static (TokenKind Kind, bool Admin) ReadOwnToken()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            var kind = GetTokenInformation(id.AccessToken, TokenElevationTypeClass, out int type, sizeof(int), out _)
                ? type switch { 1 => TokenKind.Default, 2 => TokenKind.Full, 3 => TokenKind.Limited, _ => TokenKind.Unreadable }
                : TokenKind.Unreadable;
            return (kind, admin);
        }
        catch { return (TokenKind.Unreadable, false); }
    }

    private const int TokenElevationTypeClass = 18;   // TOKEN_INFORMATION_CLASS.TokenElevationType

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, out int info, int length, out int returned);
}

/// <summary>The words of the notice (plan section 5). Prompts and "nothing read" say nothing at all.</summary>
public static class ElevationWording
{
    // One sentence each (1.4.2, the owner's wish): what is so, and what can happen. The screens put the buttons beside it.
    public static string NoPromptHeadline => Words.T("UAC の確認が無効になっています。この PC では、管理者の権限を持った AI が、CC Canary を止めてファイルを削除する可能性があります。");
    public static string UnknownHeadline => Words.T("UAC の設定を確かめられません。この PC では、管理者の権限を持った AI が、CC Canary を止めてファイルを削除する可能性があります。");
    /// <summary>Said after the sentence where there is no button (the password flow).</summary>
    public static string HowToFix => Words.T("対策する時は、Windows の「ユーザー アカウント制御設定の変更」で、確認が出る設定にします。");

    public static string? Headline(ElevationVerdict? v) => v switch
    {
        ElevationVerdict.NoPrompt => NoPromptHeadline,
        ElevationVerdict.Unknown => UnknownHeadline,
        _ => null,
    };

    public static string? Detail(ElevationVerdict? v) => Headline(v) is null ? null : HowToFix;
}
