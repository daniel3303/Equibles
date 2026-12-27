using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The half-years a reader shows of those <see cref="HalfYearReporting"/> finds: one figure per
/// period, and for an additive line the second half no filing states, worked out from the year and
/// the first half shown so that the two halves add up to that year.
/// </summary>
public static class HalfYearSelection
{
    /// <summary>
    /// One line's half-year rows, to stand beside its yearly and quarterly rows. A worked-out row
    /// carries <see cref="FinancialFact.WorkedOutFrom"/>; a form filter or the as-originally-reported
    /// reading asks for filed figures and gets none.
    /// </summary>
    /// <param name="alias">The line's alias, which says whether its halves add up to a year.</param>
    /// <param name="facts">Every filed figure of the line.</param>
    /// <param name="picked">The rows already shown; the years a second half is worked out from are theirs.</param>
    /// <param name="totals">Refuses a remainder between a proven revenue total and a part of it.</param>
    public static List<FinancialFact> ForSeries(
        string alias,
        HalfYearReporting reporting,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        IReadOnlyCollection<FinancialFact> picked,
        ComparableRevenueTotals totals = null,
        bool asOriginallyReported = false,
        DocumentType formFilter = null
    )
    {
        var halfYears = reporting
            .Read(facts)
            .Where(f => formFilter == null || StatementTableForms.Filed(f.Form) == formFilter)
            .ToList();
        FinancialFact Best(IEnumerable<FinancialFact> versions) =>
            FinancialFactSeriesShaper.PickBestFact(
                versions,
                conceptPriority,
                asOriginallyReported,
                facts
            );
        var rows = FinancialFactSeriesShaper.DedupeByReportingSpan(
            halfYears
                .GroupBy(f => (f.FiscalYear, f.FiscalPeriod))
                .Select(Best)
                .Where(f => f != null)
        );

        var worksOut =
            !asOriginallyReported
            && formFilter == null
            && FinancialConceptAliases.IsAdditiveFlow(alias);
        // A line's tags can be different measures and a report may state the second half of one of them only, so the
        // second half shown is the first half's own, stated or worked out, before that of another tag.
        FinancialFact SecondHalf(FinancialFact half) =>
            Best(
                halfYears.Where(f =>
                    f.FiscalPeriod == SecFiscalPeriod.H2
                    && f.FinancialConceptId == half.FinancialConceptId
                    && f.Unit == half.Unit
                    && f.PeriodStart == half.PeriodEnd.AddDays(1)
                )
            )
            ?? (worksOut ? WorkOut(half) : null)
            ?? rows.FirstOrDefault(f =>
                f.FiscalPeriod == SecFiscalPeriod.H2 && f.FiscalYear == half.FiscalYear
            );
        FinancialFact WorkOut(FinancialFact half) =>
            picked.FirstOrDefault(f =>
                f.FiscalPeriod == SecFiscalPeriod.FullYear
                && f.PeriodStart == half.PeriodStart
                && f.Unit == half.Unit
            )
                is { } year
            && totals?.Comparable([year, half]) != false
                ? reporting.WorkOutSecondHalf(
                    year,
                    half,
                    facts,
                    StatementQuarterDerivation.IsNonNegative(
                        FinancialConceptAliases.Canonical(alias)
                    )
                )
                : null;
        return rows.Where(f => f.FiscalPeriod == SecFiscalPeriod.H1)
            .SelectMany(half => new[] { half, SecondHalf(half) })
            .Where(f => f != null)
            .ToList();
    }

    /// <summary>
    /// The half-year figures of one fiscal year's statement, every version of each concept as
    /// <see cref="StatementLineFacts.PickCurrentlyReportedByConcept"/> expects them, and for each
    /// concept of an additive line without a stated second half the one worked out.
    /// </summary>
    /// <param name="facts">The year's filed figures, before any quarter is worked out from them.</param>
    public static List<FinancialFact> ForStatement(
        HalfYearReporting reporting,
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<StatementLine> lines,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), Guid> conceptIdByKey,
        IReadOnlySet<Guid> rejectNegativeConceptIds = null
    )
    {
        var halfYears = reporting.Read(facts);
        var firstHalves = halfYears
            .Where(f => f.FiscalPeriod == SecFiscalPeriod.H1)
            .ToLookup(f => f.FinancialConceptId);
        var statedSecondHalves = halfYears
            .Where(f => f.FiscalPeriod == SecFiscalPeriod.H2)
            .Select(f => f.FinancialConceptId)
            .ToHashSet();
        // Per concept, so a line's second half stays on the measure its first half and its year show.
        var workedOut = lines
            .Where(line => FinancialConceptAliases.IsAdditiveFlow(line.Alias))
            .SelectMany(line => line.Concepts)
            .Select(c => conceptIdByKey.GetValueOrDefault((c.Taxonomy, c.Tag)))
            .Distinct()
            .Where(id => firstHalves.Contains(id) && !statedSecondHalves.Contains(id))
            .Select(conceptId =>
                reporting.WorkOutSecondHalf(
                    StatementLineFacts.PickCurrentlyReported(
                        facts.Where(f =>
                            f.FinancialConceptId == conceptId
                            && f.FiscalPeriod == SecFiscalPeriod.FullYear
                            && f.PeriodType == FactPeriodType.Duration
                            && f.DimensionsKey == ""
                        ),
                        SecFiscalPeriod.FullYear
                    ),
                    StatementLineFacts.PickCurrentlyReported(
                        firstHalves[conceptId],
                        SecFiscalPeriod.H1
                    ),
                    facts,
                    rejectNegativeConceptIds?.Contains(conceptId) == true
                )
            )
            .Where(f => f != null);
        return [.. halfYears, .. workedOut];
    }
}
