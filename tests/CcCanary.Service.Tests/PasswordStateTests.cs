using CcCanary.Core.Ipc;
using CcCanary.Core.Password;

namespace CcCanary.Service.Tests;

// The status answer says whether a password has been set (a true / false, nothing about its value).
public class PasswordStateTests
{
    [Fact]
    public void The_status_answer_turns_true_once_a_password_is_set()
    {
        using var h = new AdminHarness(setPassword: false);
        Assert.Equal(false, h.Commands.WithPasswordState(h.Status()).PasswordSet);
        Assert.Equal(PasswordSetResult.Set, h.Password.Set("typed-secret-for-state-test"));
        var after = h.Commands.WithPasswordState(h.Status());
        Assert.Equal(true, after.PasswordSet);
        Assert.Single(after.Places);   // the rest of the answer is passed through
    }
}
