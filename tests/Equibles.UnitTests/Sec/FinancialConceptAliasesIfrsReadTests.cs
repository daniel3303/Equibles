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

    [Fact]
    public void TryResolve_IfrsTradePayablesBesideTradeAndOtherPayables_ReadsTradePayablesNotTheTotal()
    {
        // A 40-F balance sheet stating trade payables inside the larger trade-and-other line, which
        // also holds accruals and so is not accounts payable.
        const string accession = "0001628280-26-022512";
        var filed = new DateOnly(2026, 4, 1);
        var date = new DateOnly(2024, 12, 31);
        Fact[] facts =
        [
            new(
                I("TradeAndOtherCurrentPayables"),
                Row(247_708_000m, "USD", date, date, 2024, DocumentType.FortyF, accession, filed)
            ),
            new(
                I("TradeAndOtherCurrentPayablesToTradeSuppliers"),
                Row(132_266_000m, "USD", date, date, 2024, DocumentType.FortyF, accession, filed)
            ),
        ];

        ReadBalance("accounts-payable", facts, date).Should().Be(132_266_000m);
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

    private static Fact Balance(FinancialConceptAliases.ConceptRef concept, int year, decimal value)
    {
        var date = new DateOnly(year, 12, 31);
        return new(
            concept,
            Row(
                value,
                "USD",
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
        FinancialConceptAliases.TryResolve(alias, out var family).Should().BeTrue();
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
