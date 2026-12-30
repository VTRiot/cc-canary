using CcCanary.Core;

namespace CcCanary.Core.Tests;

// M0: proves the test frame runs against the core library.
public class ProductInfoTests
{
    [Fact]
    public void NameIsCcCanary()
    {
        Assert.Equal("CC Canary", ProductInfo.Name);
    }
}
