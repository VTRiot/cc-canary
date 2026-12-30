using CcCanary.Core.Elevation;

namespace CcCanary.Core.Tests.Elevation;

// B57. The expectations are the 18 rows of the plan's table 1-1, written here apart from the code. No test reads the real values except the last one.
public class ElevationCheckTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const object? Absent = null;
    private static readonly object Fails = new();   // "reading this value throws"

    // L: "0" "1" "X" / C: "0" "M" (1-5) "X" / T: "old" (absent, 1) "other"
    private static readonly (string L, string C, string T, ElevationVerdict V)[] Table =
    [
        ("0", "0", "old", ElevationVerdict.NoPrompt),     // 1
        ("0", "M", "old", ElevationVerdict.NoPrompt),     // 2
        ("0", "X", "old", ElevationVerdict.NoPrompt),     // 3
        ("0", "0", "other", ElevationVerdict.NoPrompt),   // 4
        ("0", "M", "other", ElevationVerdict.NoPrompt),   // 5
        ("0", "X", "other", ElevationVerdict.NoPrompt),   // 6
        ("1", "0", "old", ElevationVerdict.NoPrompt),     // 7
        ("1", "M", "old", ElevationVerdict.Prompts),      // 8
        ("1", "X", "old", ElevationVerdict.Unknown),      // 9
        ("1", "0", "other", ElevationVerdict.Unknown),    // 10
        ("1", "M", "other", ElevationVerdict.Unknown),    // 11
        ("1", "X", "other", ElevationVerdict.Unknown),    // 12
        ("X", "0", "old", ElevationVerdict.NoPrompt),     // 13
        ("X", "M", "old", ElevationVerdict.Unknown),      // 14
        ("X", "X", "old", ElevationVerdict.Unknown),      // 15
        ("X", "0", "other", ElevationVerdict.Unknown),    // 16
        ("X", "M", "other", ElevationVerdict.Unknown),    // 17
        ("X", "X", "other", ElevationVerdict.Unknown),    // 18
    ];

    // Raw registry answers and the class each belongs to. -1 is what a DWORD 0xFFFFFFFF reads as; "0" / "1" are REG_SZ; 0L is REG_QWORD.
    private static readonly (object? Raw, string Class)[] Luas =
        [(0, "0"), (1, "1"), (2, "X"), (-1, "X"), (Absent, "X"), ("0", "X"), ("1", "X"), (0L, "X"), (Fails, "X")];
    private static readonly (object? Raw, string Class)[] Consents =
        [(0, "0"), (1, "M"), (2, "M"), (3, "M"), (4, "M"), (5, "M"), (6, "X"), (-1, "X"), (Absent, "X"), ("0", "X"), (0L, "X"), (Fails, "X")];
    private static readonly (object? Raw, string Class)[] Types =
        [(Absent, "old"), (1, "old"), (2, "other"), (0, "other"), (3, "other"), ("1", "other"), (1L, "other"), (Fails, "other")];

    private static Func<string, object?> Values(object? lua, object? consent, object? type) => name =>
    {
        var v = name switch
        {
            "EnableLUA" => lua,
            "ConsentPromptBehaviorAdmin" => consent,
            "TypeOfAdminApprovalMode" => type,
            _ => throw new InvalidOperationException("unexpected name " + name),
        };
        return ReferenceEquals(v, Fails) ? throw new System.Security.SecurityException("test") : v;
    };

    [Fact]
    public void Every_combination_of_the_values_gives_the_row_of_the_table()
    {
        var wrong = new List<string>();
        foreach (var l in Luas)
            foreach (var c in Consents)
                foreach (var t in Types)
                {
                    var expected = Table.Single(r => r.L == l.Class && r.C == c.Class && r.T == t.Class).V;
                    var got = ElevationCheck.JudgeMachine(Values(l.Raw, c.Raw, t.Raw));
                    if (got != expected) wrong.Add($"L={Show(l.Raw)} C={Show(c.Raw)} T={Show(t.Raw)}: {got}, expected {expected}");
                }
        Assert.Empty(wrong);

        static string Show(object? o) => o is null ? "absent" : ReferenceEquals(o, Fails) ? "fails" : o.GetType().Name + " " + o;
    }

    /// <summary>only "not found" is absent. Any other failure (another kind = 1630, access denied = 5, more data = 234) is unreadable, also when a number came with it.</summary>
    [Fact]
    public void Only_not_found_is_absent_and_only_success_is_a_number()
    {
        foreach (var data in new[] { 0, 1, 2, 5, -1 })
        {
            Assert.Equal(data, ElevationCheck.FromQuery(0, 4, data));
            foreach (var size in new[] { 0, 1, 2, 3, 8 }) Assert.Throws<IOException>(() => ElevationCheck.FromQuery(0, size, data));
            Assert.Null(ElevationCheck.FromQuery(2, 4, data));
            foreach (var error in new[] { 1, 5, 6, 87, 234, 1018, 1630, -1 })
                Assert.Throws<IOException>(() => ElevationCheck.FromQuery(error, 4, data));
        }
        // a mode value that is there but cannot be read: rows 10 and 11, not 7 and 8
        foreach (var consent in new[] { 0, 5 })
            Assert.Equal(ElevationVerdict.Unknown, ElevationCheck.JudgeMachine(n => n == ElevationCheck.EnableLua ? 1 : n == ElevationCheck.ConsentPrompt ? consent : ElevationCheck.FromQuery(1630, 4, 1)));
        // the key itself is absent: every value is "absent", and the verdict is still unknown
        Assert.Equal(ElevationVerdict.Unknown, ElevationCheck.JudgeMachine(_ => ElevationCheck.FromQuery(2, 4, 0)));
    }

    [Fact]
    public void A_key_that_cannot_be_opened_is_unknown() =>
        Assert.Equal(ElevationVerdict.Unknown, ElevationCheck.JudgeMachine(_ => throw new IOException("no key")));

    // 4 kinds x admin role x 3 machine verdicts = 24. Only (Default, admin) raises.
    public static IEnumerable<object[]> Tokens() =>
        from k in Enum.GetValues<TokenKind>()
        from admin in new[] { false, true }
        from v in Enum.GetValues<ElevationVerdict>()
        select new object[] { k, admin, v };

    [Theory]
    [MemberData(nameof(Tokens))]
    public void Only_a_whole_token_with_the_admin_role_raises_to_no_prompt(TokenKind kind, bool admin, ElevationVerdict machine)
    {
        var expected = (kind, admin) == (TokenKind.Default, true) ? ElevationVerdict.NoPrompt : machine;
        Assert.Equal(expected, ElevationCheck.WithToken(machine, kind, admin));
    }

    [Fact]
    public void The_words_are_the_decided_ones_and_a_prompting_setting_says_nothing()
    {
        Assert.Equal("UAC の確認が無効になっています。この PC では、管理者の権限を持った AI が、CC Canary を止めてファイルを削除する可能性があります。", ElevationWording.Headline(ElevationVerdict.NoPrompt));
        Assert.Equal("UAC の設定を確かめられません。この PC では、管理者の権限を持った AI が、CC Canary を止めてファイルを削除する可能性があります。", ElevationWording.Headline(ElevationVerdict.Unknown));
        Assert.Equal("対策する時は、Windows の「ユーザー アカウント制御設定の変更」で、確認が出る設定にします。", ElevationWording.Detail(ElevationVerdict.NoPrompt));
        Assert.Equal(ElevationWording.HowToFix, ElevationWording.Detail(ElevationVerdict.Unknown));
        Assert.Null(ElevationWording.Detail(ElevationVerdict.Prompts));
        Assert.Null(ElevationWording.Headline(ElevationVerdict.Prompts));
        Assert.Null(ElevationWording.Headline(null));
    }

    // Reads this machine, read only. What the registry answers depends on the machine: it is written to the test output, not asserted.
    [Fact]
    public void Reading_this_machine_does_not_throw()
    {
        var verdict = ElevationCheck.ReadCurrent();
        output.WriteLine("this machine: verdict " + verdict + ", token " + ElevationCheck.ReadOwnToken());
        Assert.True(Enum.IsDefined(verdict));
    }

    // ReadOwnToken swallows failures, so a wrong call would only show as "never raised". The kind of one's own token is readable on any machine.
    [Fact]
    public void The_kind_of_the_own_token_can_be_read() => Assert.NotEqual(TokenKind.Unreadable, ElevationCheck.ReadOwnToken().Kind);
}
