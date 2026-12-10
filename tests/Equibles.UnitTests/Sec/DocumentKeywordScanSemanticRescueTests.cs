using Equibles.Sec.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

// An exact-mode miss earns semantic passages only for a query exact mode cannot match as typed: several words, an
// OR list, a statement separator or a currency-signed table figure. One plain word is literal by intent.
public class DocumentKeywordScanSemanticRescueTests
{
    [Theory]
    [InlineData("lease agreement with DOE Piketon facility expires")]
    [InlineData("Data Center")]
    [InlineData("ARR|annual recurring revenue")]
    [InlineData("revenue;margin")]
    [InlineData("$6.62")]
    public void WarrantsSemanticRescue_MultiWordOrOperatorQuery_IsTrue(string query) =>
        DocumentKeywordScan.WarrantsSemanticRescue(query).Should().BeTrue();

    [Theory]
    [InlineData("QuEra")]
    [InlineData("  impairment  ")]
    [InlineData("")]
    [InlineData(null)]
    public void WarrantsSemanticRescue_OnePlainWordOrNothing_IsFalse(string query) =>
        DocumentKeywordScan.WarrantsSemanticRescue(query).Should().BeFalse();
}
