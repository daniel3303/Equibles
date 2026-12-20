using Equibles.Sec.FinancialFacts.Mcp.Helpers;

namespace Equibles.UnitTests.Sec;

public class FactMarkdownValuePercentTests
{
    [Fact]
    public void Value_SegmentOperatingMargin_RoundsToOneDecimalPlace()
    {
        FactMarkdown.Value(36.946680969951m, "%").Should().Be("36.9");
    }
}
