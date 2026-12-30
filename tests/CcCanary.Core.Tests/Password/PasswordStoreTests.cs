using System.Security.AccessControl;
using System.Security.Principal;
using CcCanary.Core.Password;
using CcCanary.Core.Tests.Decoys;

namespace CcCanary.Core.Tests.Password;

public class PasswordStoreTests
{
    // Test passwords live only in these tests. A small iteration count keeps them fast; the default is checked on its own.
    private const string Good = "test-pw-1234";
    private const int Fast = 1000;

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Get() => Now;
    }

    private static PasswordStore Make(TempDir t, Clock c, bool admins = false) => new(Path.Combine(t.Path, "password.json"), c.Get, Fast, admins);

    [Fact]
    public void Before_a_password_is_set_nothing_passes()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        Assert.False(s.IsSet);
        Assert.Equal(PasswordCheck.NotSet, s.Verify(Good).Check);
        Assert.Equal(PasswordCheck.NotSet, s.Verify(null).Check);
    }

    [Fact]
    public void The_right_password_passes_and_a_wrong_one_does_not()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        Assert.Equal(PasswordSetResult.Set, s.Set(Good));
        Assert.True(s.IsSet);
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify("test-pw-1235").Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify("").Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify(null).Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify(Good.ToUpperInvariant()).Check);
    }

    [Fact]
    public void A_new_store_object_on_the_same_file_still_knows_the_password()
    {
        using var t = new TempDir();
        Assert.Equal(PasswordSetResult.Set, Make(t, new Clock()).Set(Good));
        var again = Make(t, new Clock());
        Assert.Equal(PasswordCheck.Ok, again.Verify(Good).Check);
    }

    [Fact]
    public void The_file_holds_no_plain_password_and_a_salted_hash_differs_between_settings()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        s.Set(Good);
        string file = Path.Combine(t.Path, "password.json");
        string text = File.ReadAllText(file);
        Assert.DoesNotContain(Good, text);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Good)), text);
        Assert.Contains("PBKDF2-SHA256", text);
        string first = text;
        s.Set(Good);   // the same password again: a new salt, so a different file
        Assert.NotEqual(first, File.ReadAllText(file));
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
        Assert.False(File.Exists(file + ".new"), "the temporary file was left behind");
    }

    [Fact]
    public void The_default_cost_is_the_published_one()
    {
        Assert.True(PasswordStore.DefaultIterations >= 600_000);
    }

    [Fact]
    public void Five_wrong_tries_in_a_row_make_every_try_wait_a_minute_even_the_right_password()
    {
        using var t = new TempDir();
        var c = new Clock();
        var s = Make(t, c);
        s.Set(Good);
        for (int i = 1; i <= 4; i++)
        {
            var v = s.Verify("wrong-" + i);
            Assert.Equal(PasswordCheck.Wrong, v.Check);
            Assert.Equal(0, v.WaitSeconds);   // not yet
        }
        var fifth = s.Verify("wrong-5");
        Assert.Equal(PasswordCheck.Wrong, fifth.Check);
        Assert.Equal(PasswordStore.LockSeconds, fifth.WaitSeconds);   // the wait starts now

        var locked = s.Verify(Good);
        Assert.Equal(PasswordCheck.Locked, locked.Check);
        Assert.InRange(locked.WaitSeconds, 1, PasswordStore.LockSeconds);

        c.Now += TimeSpan.FromSeconds(PasswordStore.LockSeconds - 1);
        Assert.Equal(PasswordCheck.Locked, s.Verify(Good).Check);   // one second short

        c.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);        // the wait is over
    }

    [Fact]
    public void A_wait_that_ended_starts_the_count_again_from_zero()
    {
        using var t = new TempDir();
        var c = new Clock();
        var s = Make(t, c);
        s.Set(Good);
        for (int i = 0; i < 5; i++) s.Verify("wrong");
        c.Now += TimeSpan.FromSeconds(PasswordStore.LockSeconds + 1);
        for (int i = 1; i <= 4; i++) Assert.Equal(PasswordCheck.Wrong, s.Verify("wrong").Check);   // four more: still no wait
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
    }

    [Fact]
    public void A_right_password_between_wrong_ones_resets_the_count()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        s.Set(Good);
        for (int i = 0; i < 4; i++) s.Verify("wrong");
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
        for (int i = 0; i < 4; i++) Assert.Equal(PasswordCheck.Wrong, s.Verify("wrong").Check);   // four again: "in a row" was broken
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
    }

    [Fact]
    public void A_password_of_one_character_is_taken_and_checked()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        Assert.Equal(PasswordSetResult.Set, s.Set("a"));
        Assert.True(s.IsSet);
        Assert.Equal(PasswordCheck.Ok, s.Verify("a").Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify("b").Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify("").Check);
    }

    [Fact]
    public void A_password_that_is_empty_or_too_long_is_not_taken_and_the_old_one_stays()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock());
        s.Set(Good);
        Assert.Equal(PasswordSetResult.TooShort, s.Set(""));
        Assert.Equal(PasswordSetResult.TooLong, s.Set(new string('a', PasswordStore.MaxLength + 1)));
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
        Assert.Equal(PasswordCheck.Wrong, s.Verify(new string('a', PasswordStore.MaxLength + 1)).Check);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"Format\":1,\"Algorithm\":\"PBKDF2-SHA256\",\"Iterations\":0,\"Salt\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"Hash\":\"AA==\"}")]
    public void A_damaged_file_means_no_password_passes_and_it_is_reported(string content)
    {
        using var t = new TempDir();
        File.WriteAllText(Path.Combine(t.Path, "password.json"), content);
        var s = Make(t, new Clock());
        Assert.False(s.IsSet);
        Assert.NotNull(s.Problem);
        Assert.Equal(PasswordCheck.NotSet, s.Verify(Good).Check);
        Assert.Equal(PasswordSetResult.Set, s.Set(Good));   // the way out: set a new one
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);
        Assert.Null(s.Problem);
    }

    [Fact]
    public void The_service_file_is_given_an_access_list_without_users_and_without_inherited_rights()
    {
        using var t = new TempDir();
        var s = Make(t, new Clock(), admins: true);
        Assert.Equal(PasswordSetResult.Set, s.Set(Good));
        string file = Path.Combine(t.Path, "password.json");
        var sec = new FileInfo(file).GetAccessControl();
        Assert.True(sec.AreAccessRulesProtected, "rights are still inherited from the folder");
        var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var sids = rules.Select(r => (SecurityIdentifier)r.IdentityReference).ToList();
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), sids);
        Assert.Contains(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), sids);
        foreach (var bad in new[] { WellKnownSidType.BuiltinUsersSid, WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid })
            Assert.DoesNotContain(new SecurityIdentifier(bad, null), sids);
        Assert.Equal(PasswordCheck.Ok, s.Verify(Good).Check);   // the file still works for the account that made it
    }
}
