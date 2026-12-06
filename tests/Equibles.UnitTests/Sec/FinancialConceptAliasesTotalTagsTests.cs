using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Alias families read through the series picker, on figures from real filings: a filer stating a
/// line only under a later rung reads it there, and a filer stating an earlier rung keeps it.
/// </summary>
public class FinancialConceptAliasesTotalTagsTests
{
    [Fact]
    public void TryResolve_EpsStatedOnlyAsTheCombinedFigure_BothSeriesReadIt()
    {
        // A 10-K for 2020 stating its loss per share once, for basic and diluted together, beside
        // the two comparative years under the same fiscal stamp.
        const string accession = "0001564590-21-005225";
        var filed = new DateOnly(2021, 2, 10);
        Fact[] facts =
        [
            Year(G("EarningsPerShareBasicAndDiluted"), 2018, -1.31m, accession, filed),
            Year(G("EarningsPerShareBasicAndDiluted"), 2019, -2.6m, accession, filed),
            Year(G("EarningsPerShareBasicAndDiluted"), 2020, -9.09m, accession, filed),
        ];

        ReadYear("eps-basic", facts).Should().Be(-9.09m);
        ReadYear("eps-diluted", facts).Should().Be(-9.09m);
    }

    [Fact]
    public void TryResolve_IfrsTradePayablesBesideTradeAndOtherPayables_ReadsTradePayables()
    {
        // A 40-F balance sheet stating trade payables inside the larger trade-and-other line.
        const string accession = "0001628280-26-022512";
        var filed = new DateOnly(2026, 4, 1);
        var date = new DateOnly(2024, 12, 31);
        Fact[] facts =
        [
            Balance(I("TradeAndOtherCurrentPayables"), date, 247_708_000m, accession, filed),
            Balance(
                I("TradeAndOtherCurrentPayablesToTradeSuppliers"),
                date,
                132_266_000m,
                accession,
                filed
            ),
        ];

        ReadBalance("accounts-payable", facts, date).Should().Be(132_266_000m);
    }

    [Fact]
    public void TryResolve_InterestExpenseBesideCombinedInterestAndDebtExpense_KeepsInterestExpense()
    {
        // A 10-K for 2024 stating its nonoperating interest expense and, as a smaller line, interest
        // with debt-cost amortisation; the later rung never displaces the earlier one.
        const string accession = "0001214659-25-003503";
        var filed = new DateOnly(2025, 2, 26);
        Fact[] facts =
        [
            Year(G("InterestAndDebtExpense"), 2024, 2_636_000m, accession, filed),
            Year(G("InterestExpenseNonoperating"), 2024, 18_911_000m, accession, filed),
        ];

        ReadYear("interest-expense", facts).Should().Be(18_911_000m);
    }

    private sealed record Fact(FinancialConceptAliases.ConceptRef Concept, FinancialFact Row);

    private static FinancialConceptAliases.ConceptRef G(string tag) =>
        new(FactTaxonomy.UsGaap, tag);

    private static FinancialConceptAliases.ConceptRef I(string tag) =>
        new(FactTaxonomy.IfrsFull, tag);

    private static Fact Year(
        FinancialConceptAliases.ConceptRef concept,
        int year,
        decimal value,
        string accession,
        DateOnly filed
    ) =>
        new(
            concept,
            new FinancialFact
            {
                Value = value,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(year, 1, 1),
                PeriodEnd = new DateOnly(year, 12, 31),
                FiscalYear = filed.Year - 1, // each 10-K here is filed early in the following year
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = filed,
                AccessionNumber = accession,
            }
        );

    private static Fact Balance(
        FinancialConceptAliases.ConceptRef concept,
        DateOnly date,
        decimal value,
        string accession,
        DateOnly filed
    ) =>
        new(
            concept,
            new FinancialFact
            {
                Value = value,
                Unit = "USD",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = date,
                PeriodEnd = date,
                FiscalYear = date.Year,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.FortyF,
                FiledDate = filed,
                AccessionNumber = accession,
            }
        );

    // The family's concepts get ids in ladder order, as a reader loads them; a fact outside the family
    // is never loaded.
    private static (List<FinancialFact> Rows, Dictionary<Guid, int> Priority) Load(
        string alias,
        IEnumerable<Fact> facts
    )
    {
        FinancialConceptAliases.TryResolve(alias, out var family).Should().BeTrue();
        var ids = family.Select(_ => Guid.NewGuid()).ToList();
        var priority = ids.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        var rows = new List<FinancialFact>();
        foreach (var fact in facts)
        {
            var index = family
                .ToList()
                .FindIndex(c => c.Taxonomy == fact.Concept.Taxonomy && c.Tag == fact.Concept.Tag);
            if (index < 0)
                continue;
            rows.Add(
                new FinancialFact
                {
                    FinancialConceptId = ids[index],
                    Value = fact.Row.Value,
                    Unit = fact.Row.Unit,
                    PeriodType = fact.Row.PeriodType,
                    PeriodStart = fact.Row.PeriodStart,
                    PeriodEnd = fact.Row.PeriodEnd,
                    FiscalYear = fact.Row.FiscalYear,
                    FiscalPeriod = fact.Row.FiscalPeriod,
                    Form = fact.Row.Form,
                    FiledDate = fact.Row.FiledDate,
                    AccessionNumber = fact.Row.AccessionNumber,
                }
            );
        }
        return (rows, priority);
    }

    private static decimal? ReadYear(string alias, IEnumerable<Fact> facts)
    {
        var (rows, priority) = Load(alias, facts);
        return FinancialFactSeriesShaper.PickBestFact(rows, priority)?.Value;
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
