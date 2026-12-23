using Equibles.Sec.Data.Helpers;

namespace Equibles.UnitTests.Sec;

public class NportCusipTests
{
    [Theory]
    [InlineData("G54950103", true)]
    [InlineData(" G54950103 ", true)]
    [InlineData("000000000", false)]
    [InlineData("N/A", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsFiled_IsANineCharacterCusipThatIsNotAllZeros(string cusip, bool expected)
    {
        NportCusip.IsFiled(cusip).Should().Be(expected);
    }
}
