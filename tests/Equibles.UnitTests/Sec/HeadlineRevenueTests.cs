using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class HeadlineRevenueTests
{
    private const string Contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
    private const string ContractWithTax = "RevenueFromContractWithCustomerIncludingAssessedTax";

    [Fact]
    public void Find_OneRevenueLineAboveTheFirstCost_IsTheHeadline() =>
        Find(Row(Contract, 100, 90), Row("CostOfRevenue", 60, 50), Row("GrossProfit", 40, 40))
            .Should()
            .Be(Contract);

    [Fact]
    public void Find_ATotalLineUnderItsParts_IsTheHeadline() =>
        Find(
                Row(ContractWithTax, 70, 60),
                Row("OperatingLeaseLeaseIncome", 30, 30),
                Total("Revenues", 100, 90),
                Row("CostOfRevenue", 60, 50)
            )
            .Should()
            .Be("Revenues");

    // Not every renderer marks the total; the lines above it prove it in every year shown, within
    // the rounding of the three printed figures.
    [Theory]
    [InlineData(90, "Revenues")]
    [InlineData(91, "Revenues")]
    [InlineData(92, null)]
    public void Find_AnUnmarkedTotal_IsTheHeadlineOnlyWhereTheLinesAboveAddUpToIt(
        int priorTotal,
        string headline
    ) =>
        Find(
                Row(Contract, 70, 61),
                Row("OperatingLeaseLeaseIncome", 30, 29),
                Row("Revenues", 100, priorTotal),
                Row("CostOfRevenue", 63, 51)
            )
            .Should()
            .Be(headline);

    // The contract subtotal is marked as a total, the statement's own total is not.
    [Fact]
    public void Find_ASubtotalAboveAnUnmarkedTotal_IsNotTheHeadline() =>
        Find(
                Row("LicensesRevenue", 41, 33),
                Row("ServicesRevenue", 29, 28),
                Total(Contract, 70, 61),
                Row("OperatingLeaseLeaseIncome", 30, 29),
                Row("Revenues", 100, 90),
                Row("CostOfRevenue", 63, 51)
            )
            .Should()
            .Be("Revenues");

    [Fact]
    public void Find_ALargerTotalUnderTheFilersOwnTag_LeavesNoHeadline() =>
        Find(
                Total(Contract, 70, 61),
                Row("OperatingLeaseLeaseIncome", 30, 29),
                Total("TotalRevenuesAndOther", 100, 90),
                Row("CostOfRevenue", 63, 51)
            )
            .Should()
            .BeNull();

    [Theory]
    [InlineData("LeaseIncome")]
    [InlineData("SomethingUnheardOf")]
    public void Find_AnotherLineBesideTheRevenueTagWithoutATotal_LeavesNoHeadline(string other) =>
        Find(Row(Contract, 70, 61), Row(other, 30, 29), Row("CostOfRevenue", 63, 51))
            .Should()
            .BeNull();

    // A product or a related party stated under a member is a part of the unqualified line.
    [Fact]
    public void Find_RowsQualifiedByAMember_AreNoHeadline()
    {
        var product = Row(Contract, 70, 61);
        product.PresentationContext = "defref_srt_ProductOrServiceAxis";

        Find(Row(Contract, 100, 90), product, Row("CostOfRevenue", 63, 51)).Should().Be(Contract);
        Find(product, Row("CostOfRevenue", 63, 51)).Should().BeNull();
    }

    // A corrected report prints its face again beside the uncorrected one; other figures under the tag are another line.
    [Theory]
    [InlineData(100, Contract)]
    [InlineData(20, null)]
    public void Find_TheRevenueTagAgainBelowTheCosts_CountsOnlyWhenItIsAnotherFigure(
        int below,
        string headline
    ) =>
        Find(Row(Contract, 100, 90), Row("CostOfRevenue", 63, 51), Row(Contract, below, 90))
            .Should()
            .Be(headline);

    [Fact]
    public void Find_NoStatementOrNoRevenueTag_IsNull()
    {
        HeadlineRevenue.Find(null).Should().BeNull();
        Find(Row("ComprehensiveIncomeNetOfTax", 5, 4)).Should().BeNull();
    }

    private static string Find(params ReportedStatementRow[] rows) =>
        HeadlineRevenue.Find(new ReportedStatementPayload { Rows = [.. rows] })?.Concept;

    private static ReportedStatementRow Total(string concept, params decimal[] values)
    {
        var row = Row(concept, values);
        row.IsTotal = true;
        return row;
    }

    private static ReportedStatementRow Row(string concept, params decimal[] values) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = concept,
            Values = [.. values.Select(value => (decimal?)value)],
        };
}
