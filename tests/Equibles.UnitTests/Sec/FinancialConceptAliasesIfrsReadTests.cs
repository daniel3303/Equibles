using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Alias families read through the series picker on figures from real IFRS filings, which state these
/// lines under IFRS tags the families did not carry.
/// </summary>
public class FinancialConceptAliasesIfrsReadTests
{
    private const string AnnualReport = "0000950170-25-036852";
    private static readonly DateOnly AnnualReportFiled = new(2025, 3, 11);

    [Fact]
    public void TryResolve_IfrsAnnualReport_ReadsItsSgaSharesAndContractLiabilities()
    {
        // A 20-F for 2024 stating each line for its years under the IFRS tags.
        Fact[] facts =
        [
            Year(I("SellingGeneralAndAdministrativeExpense"), 2023, 789_040_000m),
            Year(I("SellingGeneralAndAdministrativeExpense"), 2024, 883_889_000m),
            Year(I("WeightedAverageShares"), 2023, 221_936_000m, "shares"),
            Year(I("WeightedAverageShares"), 2024, 364_015_000m, "shares"),
            Year(I("AdjustedWeightedAverageShares"), 2023, 221_936_000m, "shares"),
            Year(I("AdjustedWeightedAverageShares"), 2024, 366_709_000m, "shares"),
            Balance(I("CurrentContractLiabilities"), 2023, 3_486_579_000m),
            Balance(I("CurrentContractLiabilities"), 2024, 4_061_344_000m),
        ];

        ReadYear("selling-general-and-administrative", facts, 2024).Should().Be(883_889_000m);
        ReadYear("weighted-average-shares-basic", facts, 2024).Should().Be(364_015_000m);
        ReadYear("weighted-average-shares-diluted", facts, 2024).Should().Be(366_709_000m);
        ReadBalance("deferred-revenue", facts, new DateOnly(2024, 12, 31))
            .Should()
            .Be(4_061_344_000m);
    }

    // Flows and balances real filings of 2025 and 2026 state under IFRS tags the families did not carry.
    [Theory]
    [InlineData(
        "comprehensive-income",
        "ComprehensiveIncomeAttributableToOwnersOfParent",
        10_110_000_000
    )]
    [InlineData("comprehensive-income", "ComprehensiveIncome", 10_155_000_000)]
    [InlineData("amortization-of-intangibles", "AdjustmentsForAmortisationExpense", 115_500_000)]
    [InlineData("amortization-of-intangibles", "AdjustmentsForAmortizationExpense", 115_500_000)]
    [InlineData("amortization-of-intangibles", "AmortisationExpense", 46_000_000)]
    [InlineData("amortization-of-intangibles", "AmortizationExpense", 46_000_000)]
    [InlineData("operating-expenses", "OperatingExpenseExcludingCostOfSales", 183_700_000)]
    [InlineData("premiums-earned", "NetEarnedPremium", 1_250_000_000)]
    [InlineData(
        "deferred-income-taxes",
        "DeferredTaxExpenseIncomeRecognisedInProfitOrLoss",
        -549_000_000
    )]
    [InlineData("deferred-income-taxes", "AdjustmentsForDeferredTaxExpense", 6_482_713_000)]
    [InlineData(
        "acquisitions",
        "CashFlowsUsedInObtainingControlOfSubsidiariesOrOtherBusinessesClassifiedAsInvestingActivities",
        11_800_000
    )]
    public void TryResolveReported_IfrsFlow_AnswersThroughTheConcept(
        string alias,
        string tag,
        long value
    )
    {
        ReadYear(alias, [Year(I(tag), 2024, value)], 2024).Should().Be(value);
    }

    [Theory]
    [InlineData("accounts-payable", "TradeAndOtherCurrentPayablesToTradeSuppliers", 5_141_386_000)]
    [InlineData("deferred-revenue-noncurrent", "NoncurrentContractLiabilities", 812_000_000)]
    [InlineData("common-stock-value", "IssuedCapitalOrdinaryShares", 319_000)]
    [InlineData("additional-paid-in-capital", "AdditionalPaidinCapital", 150_312_000_000)]
    [InlineData("accumulated-oci", "AccumulatedOtherComprehensiveIncome", -3_826_000_000)]
    [InlineData("treasury-stock", "TreasuryShares", 6_704_000_000)]
    [InlineData("total-liabilities-and-equity", "EquityAndLiabilities", 1_460_042_000_000)]
    [InlineData("short-term-investments", "CurrentInvestments", 6_770_000_000)]
    public void TryResolveReported_IfrsBalance_AnswersThroughTheConcept(
        string alias,
        string tag,
        long value
    )
    {
        ReadBalance(alias, [Balance(I(tag), 2024, value)], new DateOnly(2024, 12, 31))
            .Should()
            .Be(value);
    }

    [Fact]
    public void TryResolveReported_SameYearInTwoFilings_KeepsInclusiveUsIncomeAheadOfIfrsOwnersIncome()
    {
        var inclusive = Year(
            new FinancialConceptAliases.ConceptRef(
                FactTaxonomy.UsGaap,
                "ComprehensiveIncomeNetOfTaxIncludingPortionAttributableToNoncontrollingInterest"
            ),
            2024,
            10_155_000_000m
        );
        inclusive.Row.Form = DocumentType.TenK;
        inclusive.Row.AccessionNumber = "0000000042-25-000001";
        inclusive.Row.FiledDate = AnnualReportFiled.AddDays(-10);
        var owners = Year(
            I("ComprehensiveIncomeAttributableToOwnersOfParent"),
            2024,
            10_110_000_000m
        );

        ReadYear("comprehensive-income", [owners, inclusive], 2024).Should().Be(10_155_000_000m);
    }

    [Theory]
    [InlineData("ShortTermInvestments")]
    [InlineData("MarketableSecuritiesCurrent")]
    public void TryResolveReported_SameDateInvestments_KeepsTheUsBalance(string tag)
    {
        var us = Balance(
            new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, tag),
            2024,
            120m
        );
        var current = Balance(I("CurrentInvestments"), 2024, 90m);

        ReadBalance("short-term-investments", [current, us], new DateOnly(2024, 12, 31))
            .Should()
            .Be(120m);
    }

    // Within IFRS the owners' figure takes precedence.
    [Fact]
    public void TryResolveReported_ComprehensiveIncomeStatedTwice_ReadsTheOwnersFigure()
    {
        Fact[] facts =
        [
            Year(I("ComprehensiveIncome"), 2024, 10_155_000_000m),
            Year(I("ComprehensiveIncomeAttributableToOwnersOfParent"), 2024, 10_110_000_000m),
        ];

        ReadYear("comprehensive-income", facts, 2024).Should().Be(10_110_000_000m);
    }

    // The nominal value of every class, total payables and total borrowings are each wider
    // than the line that sounds alike.
    [Theory]
    [InlineData("common-stock-value", "IssuedCapital")]
    [InlineData("accounts-payable", "TradeAndOtherCurrentPayables")]
    [InlineData("long-term-debt", "Borrowings")]
    [InlineData("short-term-debt", "Borrowings")]
    public void TryResolveReported_WiderIfrsBalance_NeverAnswers(string alias, string tag)
    {
        ReadBalance(alias, [Balance(I(tag), 2024, 1_000_000m)], new DateOnly(2024, 12, 31))
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData("edinet:SingleClassOrdinarySharesIssued")]
    [InlineData("dart:SingleClassOrdinarySharesIssued")]
    public void TryResolve_IssuedShares_IgnoreTheIfrsNoteAndKeepOutstandingSeparate(string tag)
    {
        var count = Balance(new(FactTaxonomy.Custom, tag), 2024, 12_810_089m, "shares");
        var note = Balance(I("NumberOfSharesIssued"), 2024, 931_000m, "shares");
        var date = new DateOnly(2024, 12, 31);

        ReadBalance("shares-issued", [note, count], date).Should().Be(12_810_089m);
        ReadBalance("shares-issued", [note], date).Should().BeNull();
        ReadBalance("shares-outstanding", [count], date).Should().BeNull();
    }

    [Fact]
    public void Interest_OnlyTheExpenseAnswersEvenWhenTheCashFlowAddBackDiffers()
    {
        var expense = Year(I("InterestExpense"), 2026, 97_000_000m, "JPY");
        var addBack = Year(I("AdjustmentsForInterestExpense"), 2026, 383_000_000m, "JPY");

        ReadYear("interest-expense", [addBack, expense], 2026).Should().Be(97_000_000m);
        ReadYear("interest-expense", [addBack], 2026).Should().BeNull();
    }

    private sealed record Fact(FinancialConceptAliases.ConceptRef Concept, FinancialFact Row);

    private static FinancialConceptAliases.ConceptRef I(string tag) =>
        new(FactTaxonomy.IfrsFull, tag);

    private static Fact Year(
        FinancialConceptAliases.ConceptRef concept,
        int year,
        decimal value,
        string unit = "USD"
    ) =>
        new(
            concept,
            Row(
                value,
                unit,
                new DateOnly(year, 1, 1),
                new DateOnly(year, 12, 31),
                year,
                DocumentType.TwentyF,
                AnnualReport,
                AnnualReportFiled
            )
        );

    private static Fact Balance(
        FinancialConceptAliases.ConceptRef concept,
        int year,
        decimal value,
        string unit = "USD"
    )
    {
        var date = new DateOnly(year, 12, 31);
        return new(
            concept,
            Row(
                value,
                unit,
                date,
                date,
                year,
                DocumentType.TwentyF,
                AnnualReport,
                AnnualReportFiled
            )
        );
    }

    private static FinancialFact Row(
        decimal value,
        string unit,
        DateOnly start,
        DateOnly end,
        int fiscalYear,
        DocumentType form,
        string accession,
        DateOnly filed
    ) =>
        new()
        {
            Value = value,
            Unit = unit,
            PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            FiscalYear = fiscalYear,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = form,
            FiledDate = filed,
            AccessionNumber = accession,
        };

    // The family's concepts get ids in ladder order, as a reader loads them; a fact outside the family
    // is never loaded.
    private static (List<FinancialFact> Rows, Dictionary<Guid, int> Priority) Load(
        string alias,
        IEnumerable<Fact> facts
    )
    {
        FinancialConceptAliases.TryResolveReported(alias, out var family).Should().BeTrue();
        var concepts = family.ToList();
        var ids = concepts.Select(_ => Guid.NewGuid()).ToList();
        var priority = ids.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var rows = new List<FinancialFact>();
        foreach (var fact in facts)
        {
            var index = concepts.FindIndex(c =>
                c.Taxonomy == fact.Concept.Taxonomy && c.Tag == fact.Concept.Tag
            );
            if (index < 0)
                continue;
            var row = fact.Row;
            var loaded = Row(
                row.Value,
                row.Unit,
                row.PeriodStart,
                row.PeriodEnd,
                row.FiscalYear,
                row.Form,
                row.AccessionNumber,
                row.FiledDate
            );
            loaded.FinancialConceptId = ids[index];
            rows.Add(loaded);
        }
        return (rows, priority);
    }

    private static decimal? ReadYear(string alias, IEnumerable<Fact> facts, int fiscalYear)
    {
        var (rows, priority) = Load(alias, facts);
        return FinancialFactSeriesShaper
            .PickBestFact(rows.Where(f => f.FiscalYear == fiscalYear), priority)
            ?.Value;
    }

    private static decimal? ReadBalance(string alias, IEnumerable<Fact> facts, DateOnly date)
    {
        var (rows, priority) = Load(alias, facts);
        return FinancialFactSeriesShaper
            .PickPerDate(rows, priority)
            .SingleOrDefault(f => f.PeriodEnd == date)
            ?.Value;
    }
}
