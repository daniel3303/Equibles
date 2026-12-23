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

    // The filer's own total is no larger in the newest year, where the other line is nil, but is in the prior one.
    [Fact]
    public void Find_TheFilersOwnTotalIsLargerInAnyYear_LeavesNoHeadline() =>
        Find(
                Total(Contract, 70, 61),
                Row("OperatingLeaseLeaseIncome", 0, 29),
                Total("TotalRevenuesAndOther", 70, 90),
                Row("CostOfRevenue", 63, 51)
            )
            .Should()
            .BeNull();

    // A revenue line can carry a cost word in its name, and not every renderer marks the filer's total.
    [Theory]
    [InlineData("ResearchGrantRevenue", "TotalRevenues", false)]
    [InlineData("OperatingLeaseLeaseIncome", "TotalRevenues", true)]
    [InlineData("OperatingLeaseLeaseIncome", "TotalNetSales", true)]
    public void Find_AnUnmarkedLargerTotalUnderTheFilersOwnTag_LeavesNoHeadline(
        string other,
        string total,
        bool contractIsMarked
    )
    {
        var contract = Row(Contract, 70, 61);
        contract.IsTotal = contractIsMarked;

        Find(contract, Row(other, 30, 29), Row(total, 100, 90), Row("CostOfRevenue", 63, 51))
            .Should()
            .BeNull();
    }

    // Sales, less excise taxes, are net sales: a total below the first cost and above the first result.
    [Fact]
    public void Find_ATotalLessTheTaxesAboveIt_IsTheHeadline() =>
        Find(
                Row(ContractWithTax, 100, 90),
                Row("ExciseAndSalesTaxes", 10, 9),
                Total(Contract, 90, 81),
                Row("CostOfRevenue", 63, 51),
                Total("GrossProfit", 27, 30)
            )
            .Should()
            .Be(Contract);

    // A broker's or a shipowner's other income stands among the lines its total adds up; it is no result.
    [Theory]
    [InlineData("OtherIncomeLoss")]
    [InlineData("NoninterestIncomeOtherOperatingIncome")]
    [InlineData("IncomeLossFromEquityMethodInvestments")]
    public void Find_OtherIncomeAboveTheMarkedTotal_LeavesTheTotalTheHeadline(string other) =>
        Find(
                Row("BrokerageCommissionsRevenue", 70, 61),
                Row(other, 9, 7),
                Row("InterestExpense", 6, 4),
                Total("RevenuesNetOfInterestExpense", 73, 64),
                Row("LaborAndRelatedExpense", 40, 38),
                Total("ProfitLoss", 33, 26)
            )
            .Should()
            .Be("RevenuesNetOfInterestExpense");

    // What follows the statement's first result is another section, a business held for sale.
    [Theory]
    [InlineData("IncomeLossFromContinuingOperations")]
    [InlineData("GrossProfit")]
    [InlineData("OperatingIncomeLoss")]
    [InlineData("NetIncomeLoss")]
    public void Find_ARevenueTotalBelowTheFirstResult_IsNeverTheHeadline(string result) =>
        Find(
                Total("Revenues", 100, 90),
                Row("CostOfRevenue", 63, 51),
                Total(result, 37, 39),
                Total(Contract, 22, 20),
                Row("CostsAndExpenses", 15, 14)
            )
            .Should()
            .Be("Revenues");

    // Two streams and a third that starts this year: 70 + 30 is 100 by chance, and 61 + 29 is no zero.
    [Fact]
    public void Find_TheLinesAboveAddUpInOneYearOnly_LeavesNoHeadline() =>
        Find(
                Row("OperatingLeaseLeaseIncome", 70, 61),
                Row("InvestmentAdvisoryFees", 30, 29),
                Row(Contract, 100, 0),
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
