using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.UnitTests.CorporateActions;

/// <summary>
/// Contract: a dividend row's kinds travel between installs as one name per kind, and a list holding a name this
/// version cannot read states no kinds at all.
/// </summary>
public class CashDividendKindNamesTests
{
    [Fact]
    public void Names_ReadBackAsTheSameKinds()
    {
        var kinds = CashDividendKinds.Amortization | CashDividendKinds.Income;

        var names = CashDividendKindNames.Names(kinds);

        names.Should().Equal("Income", "Amortization");
        CashDividendKindNames.Parse(names).Should().Be(kinds);
        CashDividendKindNames.Parse(["income"]).Should().Be(CashDividendKinds.Income);
    }

    [Fact]
    public void Labels_AreTheReadableNames()
    {
        CashDividendKindNames
            .Labels(CashDividendKinds.InterestOnEquity | CashDividendKinds.CapitalReduction)
            .Should()
            .Equal("Interest on equity", "Capital reduction");
    }

    [Theory]
    [InlineData("Dividend", "StockBonus")]
    [InlineData("None")]
    [InlineData("48")]
    [InlineData("16")]
    [InlineData("Dividend, Amortization")]
    [InlineData("")]
    public void Parse_AnUnreadableName_StatesNoKinds(params string[] names)
    {
        CashDividendKindNames.Parse(names).Should().Be(CashDividendKinds.None);
    }

    [Fact]
    public void Parse_NoNames_StatesNoKinds()
    {
        CashDividendKindNames.Parse(null).Should().Be(CashDividendKinds.None);
        CashDividendKindNames.Parse([]).Should().Be(CashDividendKinds.None);
    }
}
