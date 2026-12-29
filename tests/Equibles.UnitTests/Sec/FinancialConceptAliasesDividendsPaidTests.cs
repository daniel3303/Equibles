using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The year's dividends paid as a fact series picks them, from the figures IFRS filers tagged in one annual report:
/// what the cash flow statement says was paid, never what the statement of changes in equity says was declared.
/// </summary>
public class FinancialConceptAliasesDividendsPaidTests
{
    private const string Equity = "DividendsPaid";
    private const string Parent =
        "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities";
    private const string Total = "DividendsPaidClassifiedAsFinancingActivities";
    private const string Operating = "DividendsPaidClassifiedAsOperatingActivities";
    private const string Minorities =
        "DividendsPaidToNoncontrollingInterestsClassifiedAsFinancingActivities";

    // Petrobras' 20-F filed 2026-04-09 (0001292814-26-002168), in USD millions.
    [Theory]
    [InlineData(2023, 11_903, 19_670, 49)]
    [InlineData(2024, 11_656, 18_327, 77)]
    [InlineData(2025, 6_060, 8_114, 40)]
    public void PickBestFact_DeclaredBesidePaid_ReadsTheCashPaid(
        int year,
        decimal declared,
        decimal paid,
        decimal toMinorities
    )
    {
        Pick(year, (Equity, declared), (Parent, paid), (Minorities, toMinorities))
            .Should()
            .Be(paid);
    }

    // Vinci's 2025 report, in EUR millions: its total is the parent's line plus 805 paid to minorities, less rounding.
    [Fact]
    public void PickBestFact_ParentLineBesideTheTotal_ReadsTheParentLine()
    {
        Pick(2025, (Total, 3_469m), (Parent, 2_665m), (Minorities, 805m)).Should().Be(2_665m);
    }

    // easyJet's report for the year ended 30 September 2026, in GBP millions: IAS 7 lets a filer present dividends
    // paid as an operating cash flow.
    [Fact]
    public void PickBestFact_DividendsPresentedAsOperating_ReadsThatLine()
    {
        Pick(2026, (Equity, 100m), (Operating, 100m)).Should().Be(100m);
    }

    // IAMGOLD's 40-F for 2025, in USD millions: every dollar went to a subsidiary's minorities.
    [Fact]
    public void PickBestFact_OnlyTheEquityFigureAndMinorities_ReadsNothing()
    {
        Pick(2025, (Equity, 128.3m), ("DividendsPaidToNoncontrollingInterests", 128.3m))
            .Should()
            .BeNull();
    }

    // Callers load the facts of the alias's concepts and rank them in the order the alias lists them. Only that order
    // is under test, so every filer's figures sit on one calendar year in one currency.
    private static decimal? Pick(int year, params (string Tag, decimal Value)[] filed)
    {
        FinancialConceptAliases.TryResolve("dividends-paid", out var concepts).Should().BeTrue();
        var ids = filed.ToDictionary(row => row.Tag, _ => Guid.NewGuid());
        var priority = new Dictionary<Guid, int>();
        for (var rank = 0; rank < concepts.Count; rank++)
        {
            if (
                concepts[rank].Taxonomy == FactTaxonomy.IfrsFull
                && ids.TryGetValue(concepts[rank].Tag, out var id)
            )
                priority[id] = rank;
        }

        return FinancialFactSeriesShaper
            .PickBestFact(
                filed
                    .Where(row => priority.ContainsKey(ids[row.Tag]))
                    .Select(row => new FinancialFact
                    {
                        FinancialConceptId = ids[row.Tag],
                        Value = row.Value,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(year, 1, 1),
                        PeriodEnd = new DateOnly(year, 12, 31),
                        FiscalYear = year,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TwentyF,
                        FiledDate = new DateOnly(2026, 4, 9),
                        AccessionNumber = "0001292814-26-002168",
                    }),
                priority
            )
            ?.Value;
    }
}
