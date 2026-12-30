using CcCanary.Core.Confirm;

namespace CcCanary.Core.Tests.Confirm;

public class ConfirmClosingTests
{
    [Fact]
    public void OwnWindowWithKeyboardInput_Waits() => Assert.True(ConfirmClosing.ShouldWait(1, false));

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void SharedConsole_DoesNotWait(int count) => Assert.False(ConfirmClosing.ShouldWait(count, false));

    [Fact]
    public void RedirectedInput_DoesNotWait() => Assert.False(ConfirmClosing.ShouldWait(1, true));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CountUnknown_DoesNotWait(int count) => Assert.False(ConfirmClosing.ShouldWait(count, false));
}
