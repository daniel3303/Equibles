using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A fee inside noninterest income cannot stand for a quarter of a broader annual total.
/// Remove the fee before subtraction and keep its place empty through quarter synthesis.
/// </summary>
public sealed class WithheldBankRevenue
{
    public static readonly WithheldBankRevenue None = new([]);
    private readonly HashSet<FinancialFact> _lines;

    private WithheldBankRevenue(HashSet<FinancialFact> lines) => _lines = lines;

    /// <summary>Judge an issuer's revenue after the bank fold has supplied its totals.</summary>
    public static WithheldBankRevenue Of(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> priority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> other
    )
    {
        if (interest.Count == 0 || other.Count == 0)
            return None;
        bool IsLine(FinancialFact f) =>
            concepts.GetValueOrDefault(f.FinancialConceptId) is
            {
                Taxonomy: FactTaxonomy.UsGaap,
                Tag: "RevenueFromContractWithCustomerExcludingAssessedTax"
                    or "RevenueFromContractWithCustomerIncludingAssessedTax"
                    or "RealEstateRevenueNet"
            };
        var filed = facts.Where(FiledBankRevenue.IsFiled).ToList();
        if (!filed.Exists(IsLine))
            return None;

        // A year itself shown as a fee, or tied with one, may share its quarters' basis.
        var keep = filed.GroupBy(f => (f.EquityIssuerId, f.FiscalYear))
            .Where(year =>
                FinancialFactSeriesShaper.SelectAnnual(year, priority) is var annual
                && (annual.EquallyRanked.Any(IsLine) || annual.IsWithheld)
            )
            .Select(year => year.Key)
            .ToHashSet();
        var net = interest.Where(FiledBankRevenue.IsFiled).ToLookup(Key, f => f.Value);
        var fees = other.Where(FiledBankRevenue.IsFiled).ToLookup(Key, f => f.Value);
        var withheld = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        foreach (var span in filed.GroupBy(f => Key(f).Period))
        {
            if (
                span.Key.Days >= FiscalPeriodSpanDays.MinAnnual
                || !CurrencyUnits.IsCurrency(span.Key.Unit)
                || span.Any(f => IsLine(f) && keep.Contains((f.EquityIssuerId, f.FiscalYear)))
                || AnnualTransitionStubs.IsCorroborated(
                    span.First(),
                    facts.Where(f => f.EquityIssuerId == span.Key.IssuerId && f.Unit == span.Key.Unit)
                )
            )
                continue;
            foreach (var year in span.GroupBy(f => f.FiscalYear))
            {
                var shown = year.OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenBy(f => priority.GetValueOrDefault(f.AliasRankConceptId, int.MaxValue))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                    .First();
                if (
                    IsLine(shown)
                    && shown.Value > 0
                    && net[Key(shown)].Distinct().ToList() is [> 0]
                    && fees[Key(shown)].Distinct().ToList() is [var amount]
                    && amount >= shown.Value
                )
                    withheld.UnionWith(span.Where(IsLine));
            }
        }
        return withheld.Count == 0 ? None : new(withheld);

        static (RevenuePeriod Period, string Accession, DateOnly Filed, string Form) Key(FinancialFact f) =>
            (new(f.EquityIssuerId, f.Unit, f.PeriodStart, f.PeriodEnd), f.AccessionNumber, f.FiledDate, f.Form.Value);
    }

    public List<FinancialFact> Without(List<FinancialFact> facts) =>
        _lines.Count == 0 ? facts : facts.FindAll(f => !_lines.Contains(f));

    /// <summary>A derived quarter cannot fill a withheld span, nor an older comparative take its label.</summary>
    public List<FinancialFact> Filter(List<FinancialFact> rows, List<FinancialFact> facts)
    {
        if (_lines.Count == 0)
            return rows;
        var quarters = _lines
            .Where(f => f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber <= FiscalPeriodSpanDays.MaxQuarter)
            .GroupBy(f => (f.EquityIssuerId, f.Unit))
            .SelectMany(group => ReportedQuarterPromotion.WithPromotedFourthQuarters([
                .. facts.Where(f =>
                    (f.EquityIssuerId, f.Unit) == group.Key
                    && f.FiscalPeriod == SecFiscalPeriod.FullYear
                    && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber >= FiscalPeriodSpanDays.MinAnnual
                ),
                .. group,
            ]))
            .Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear)
            .ToList();
        return rows.FindAll(row => !quarters.Any(q =>
            q.EquityIssuerId == row.EquityIssuerId
            && q.Unit == row.Unit
            && (
                (q.PeriodEnd == row.PeriodEnd && StatementQuarterDerivation.IsDerived(row))
                || (q.FiscalYear == row.FiscalYear && q.FiscalPeriod == row.FiscalPeriod && q.PeriodStart > row.PeriodEnd)
            )
        ));
    }
}
