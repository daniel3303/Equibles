using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class FinancialConceptAliasesIfrsTests
{
    public static TheoryData<string, string> CoreAliases =>
        new()
        {
            { "revenue", "Revenue" },
            { "revenue", "RevenueAndOperatingIncome" },
            { "gross-profit", "GrossProfit" },
            { "operating-income", "ProfitLossFromOperatingActivities" },
            { "pretax-income", "ProfitLossBeforeTax" },
            { "net-income", "ProfitLossAttributableToOwnersOfParent" },
            { "net-income", "ProfitLoss" },
            { "eps-basic", "BasicAndDilutedEarningsLossPerShare" },
            { "eps-diluted", "DilutedEarningsLossPerShare" },
            { "eps-diluted", "BasicAndDilutedEarningsLossPerShare" },
            { "interest-expense", "InterestExpense" },
            { "cash", "CashAndCashEquivalents" },
            { "current-assets", "CurrentAssets" },
            { "total-assets", "Assets" },
            { "current-liabilities", "CurrentLiabilities" },
            { "total-liabilities", "Liabilities" },
            { "stockholders-equity", "EquityAttributableToOwnersOfParent" },
            { "operating-cash-flow", "CashFlowsFromUsedInOperatingActivities" },
            {
                "capital-expenditures",
                "PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities"
            },
            {
                "dividends-paid",
                "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities"
            },
            {
                "current-financial-assets-fvtpl",
                "CurrentFinancialAssetsAtFairValueThroughProfitOrLoss"
            },
            {
                "current-financial-assets-fvoci",
                "CurrentFinancialAssetsAtFairValueThroughOtherComprehensiveIncome"
            },
            { "current-financial-assets-amortised-cost", "CurrentFinancialAssetsAtAmortisedCost" },
        };

    [Theory]
    [MemberData(nameof(CoreAliases))]
    public void TryResolve_CoreAlias_IncludesIfrsConcept(string alias, string tag)
    {
        FinancialConceptAliases.TryResolve(alias, out var refs).Should().BeTrue();

        refs.Should().Contain(r => r.Taxonomy == FactTaxonomy.IfrsFull && r.Tag == tag);
    }

    [Fact]
    public void NetIncome_OrdersParentAttributableConceptsBeforeGenericProfitLossFallbacks()
    {
        FinancialConceptAliases.TryResolve("net-income", out var refs).Should().BeTrue();

        refs.Select(reference => (reference.Taxonomy, reference.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.UsGaap, "NetIncomeLoss"),
                (FactTaxonomy.IfrsFull, "ProfitLossAttributableToOwnersOfParent"),
                (FactTaxonomy.UsGaap, "ProfitLoss"),
                (FactTaxonomy.IfrsFull, "ProfitLoss")
            );
    }

    // The parent's own line comes before a total that can include the minorities' dividends, and the equity
    // statement's DividendsPaid is no member.
    [Fact]
    public void DividendsPaid_ReadsOnlyCashFlowLines_TheParentsOwnBeforeTheTotals()
    {
        FinancialConceptAliases.TryResolve("dividends-paid", out var refs).Should().BeTrue();

        refs.Where(reference => reference.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(reference => reference.Tag)
            .Should()
            .Equal(
                "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities",
                "DividendsPaidClassifiedAsFinancingActivities",
                "DividendsPaidClassifiedAsOperatingActivities"
            );
    }

    [Fact]
    public void DepreciationAndAmortization_ReadsOnlyTheIfrsTotals()
    {
        FinancialConceptAliases
            .TryResolve("depreciation-and-amortization", out var refs)
            .Should()
            .BeTrue();

        refs.Where(reference => reference.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(reference => reference.Tag)
            .Should()
            .Equal(
                "DepreciationAndAmortisationExpense",
                "AdjustmentsForDepreciationAndAmortisationExpense"
            );
    }

    [Fact]
    public void ShortTermDebt_ReadsTheIfrsTotalBeforeItsParts()
    {
        FinancialConceptAliases.TryResolve("short-term-debt", out var refs).Should().BeTrue();

        refs.Where(reference => reference.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(reference => reference.Tag)
            .Should()
            .Equal(
                "CurrentBorrowingsAndCurrentPortionOfNoncurrentBorrowings",
                "CurrentBorrowings",
                "CurrentPortionOfLongtermBorrowings",
                "ShorttermBorrowings"
            );
    }

    [Fact]
    public void CapitalExpenditures_ReadsTheCombinedIfrsLineOnlyAfterThePropertyLine()
    {
        FinancialConceptAliases.TryResolve("capital-expenditures", out var refs).Should().BeTrue();

        refs.Where(reference => reference.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(reference => reference.Tag)
            .Should()
            .Equal(
                "PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities",
                "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets"
            );
    }

    [Fact]
    public void InterestExpense_ReadsIfrsInterestExpenseOnlyAfterFinanceCosts()
    {
        FinancialConceptAliases.TryResolve("interest-expense", out var refs).Should().BeTrue();

        refs.Where(reference => reference.Taxonomy == FactTaxonomy.IfrsFull)
            .Select(reference => reference.Tag)
            .Should()
            .Equal("FinanceCosts", "InterestExpense");
    }

    [Fact]
    public void EpsBasicAndDiluted_ReadCombinedElementsOnlyAfterSplitElements()
    {
        FinancialConceptAliases.TryResolve("eps-basic", out var basicRefs).Should().BeTrue();
        FinancialConceptAliases.TryResolve("eps-diluted", out var dilutedRefs).Should().BeTrue();

        basicRefs
            .Select(reference => (reference.Taxonomy, reference.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.UsGaap, "EarningsPerShareBasic"),
                (FactTaxonomy.IfrsFull, "BasicEarningsLossPerShare"),
                (FactTaxonomy.UsGaap, "EarningsPerShareBasicAndDiluted"),
                (FactTaxonomy.IfrsFull, "BasicAndDilutedEarningsLossPerShare")
            );
        dilutedRefs
            .Select(reference => (reference.Taxonomy, reference.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.UsGaap, "EarningsPerShareDiluted"),
                (FactTaxonomy.IfrsFull, "DilutedEarningsLossPerShare"),
                (FactTaxonomy.UsGaap, "EarningsPerShareBasicAndDiluted"),
                (FactTaxonomy.IfrsFull, "BasicAndDilutedEarningsLossPerShare")
            );
    }
}
