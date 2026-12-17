using RdtClient.Service.BackgroundServices;

namespace RdtClient.Service.Test.BackgroundServices;

public class UpdateCheckerTest
{
    [Theory]
    [InlineData("v2.0.145", "v2.0.144", true)]
    [InlineData("v2.1.0", "v2.0.144", true)]
    [InlineData("v2.0.144", "v2.0.144", false)]
    [InlineData("v2.0.143", "v2.0.144", false)]
    [InlineData("v2.0.99", "v2.0.144", false)]
    [InlineData("v2.0.144", "v1.0.0", true)]
    [InlineData("garbage", "v2.0.144", true)]
    [InlineData("v2.0.144", "v2.0.144", false)]
    public void IsNewer_ComparesNumerically(String latest, String current, Boolean expected)
    {
        Assert.Equal(expected, UpdateChecker.IsNewer(latest, current));
    }
}
