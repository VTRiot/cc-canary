using CcCanary.Core.State;

namespace CcCanary.Core.Tests.State;

public class CountWordingTests
{
    // Row 1: ETW intact, outcome known.
    [Fact]
    public void Row1_SuccessAndFailure()
    {
        var r = CountWording.Choose(new CountRecord(true, true, 10, 3, null));
        Assert.Equal(CountWordingKind.SuccessAndFailure, r.Kind);
        Assert.Equal("成功 7 件（試み 10 件のうち失敗 3 件）", r.Text);
    }

    [Fact]
    public void Row1_ZeroFailuresAndZeroAttempts()
    {
        Assert.Equal("成功 5 件（試み 5 件のうち失敗 0 件）", CountWording.Choose(new CountRecord(true, true, 5, 0, null)).Text);
        Assert.Equal("成功 0 件（試み 0 件のうち失敗 0 件）", CountWording.Choose(new CountRecord(true, true, 0, 0, null)).Text);
        Assert.Equal("成功 0 件（試み 4 件のうち失敗 4 件）", CountWording.Choose(new CountRecord(true, true, 4, 4, null)).Text);
    }

    // Row 2: ETW intact, outcome unknown.
    [Fact]
    public void Row2_AttemptsOnly()
    {
        var r = CountWording.Choose(new CountRecord(true, false, 12, 99, 40));
        Assert.Equal(CountWordingKind.AttemptsOnly, r.Kind);
        Assert.Equal("試み 12 件", r.Text);
    }

    // Row 3: ETW gap or delay, notifications present.
    [Fact]
    public void Row3_UnknownWithNotifications()
    {
        var r = CountWording.Choose(new CountRecord(false, false, 12, 0, 8));
        Assert.Equal(CountWordingKind.UnknownWithNotifications, r.Kind);
        Assert.Equal("件数不明（通知は 8 件）", r.Text);
    }

    [Fact]
    public void Row3_OutcomeKnownDoesNotMatterWhenEtwIsBroken()
    {
        var r = CountWording.Choose(new CountRecord(false, true, 12, 2, 8));
        Assert.Equal("件数不明（通知は 8 件）", r.Text);
    }

    // Row 4: both missing.
    [Fact]
    public void Row4_Unknown()
    {
        var r = CountWording.Choose(new CountRecord(false, false, 12, 0, null));
        Assert.Equal(CountWordingKind.Unknown, r.Kind);
        Assert.Equal("件数不明", r.Text);
    }

    [Fact]
    public void EtwAndNotificationsAreNeverAddedOrShownTogetherWhenEtwIsIntact()
    {
        var text = CountWording.Choose(new CountRecord(true, true, 10, 3, 500)).Text;
        Assert.DoesNotContain("500", text);
        Assert.DoesNotContain("510", text);
        Assert.DoesNotContain("通知", text);
    }

    [Fact]
    public void NotificationCountIsShownAsIsNotAsALowerBound()
    {
        var text = CountWording.Choose(new CountRecord(false, false, 12, 0, 8)).Text;
        Assert.DoesNotContain("以上", text);
        Assert.DoesNotContain("12", text); // the ETW attempts are not mixed in
    }

    [Fact]
    public void InvalidNumbersAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CountWording.Choose(new CountRecord(true, true, 3, 4, null)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CountWording.Choose(new CountRecord(true, true, 3, -1, null)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CountWording.Choose(new CountRecord(true, false, -1, 0, null)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CountWording.Choose(new CountRecord(false, false, 0, 0, -1)));
    }
}
