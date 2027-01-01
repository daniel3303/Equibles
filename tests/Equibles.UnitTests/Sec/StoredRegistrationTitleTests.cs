using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;

namespace Equibles.UnitTests.Sec;

public class StoredRegistrationTitleTests
{
    [Theory]
    [InlineData("Common", true, ListedSecurityType.CommonShares)]
    [InlineData("COMMON ", false, ListedSecurityType.Other)]
    // Every other title says by its own words what it is.
    [InlineData("Common Stock", false, ListedSecurityType.CommonShares)]
    [InlineData("Common Units", false, ListedSecurityType.Units)]
    [InlineData("Class A Common", true, ListedSecurityType.Other)]
    [InlineData(null, false, ListedSecurityType.Unknown)]
    public void Only_a_stored_common_needs_proof(
        string title,
        bool isReadInFull,
        ListedSecurityType type
    )
    {
        StoredRegistrationTitle.Classify(title, isReadInFull).Should().Be(type);
    }
}
