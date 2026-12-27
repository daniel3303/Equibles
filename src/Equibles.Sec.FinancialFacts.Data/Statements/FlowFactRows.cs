using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The rows a flow alias shows over an issuer's whole history, one a fiscal period, for the fact series and for a
/// statement line that takes its figure from the series.
/// </summary>
public static class FlowFactRows
{
    /// <summary>
    /// One row per fiscal period. Reported discrete fourth quarters hide under fp=FY, so they are promoted
    /// first; the alias's full history is the transition-stub corroboration context. The picks are deduped by
    /// reporting span, since a bucket can hold only a comparative re-report.
    /// </summary>
    /// <param name="yearsFromReports">
    /// Whether the company's own annual reports place its fiscal years: a year known only from later reports
    /// then takes no fourth quarter from another year's rows (<see cref="LateYearFourthQuarter"/>).
    /// </param>
    public static List<FinancialFact> Pick(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        DocumentType formFilter,
        bool yearsFromReports
    ) =>
        FinancialFactSeriesShaper.DedupeByReportingSpan(
            ReportedQuarterPromotion
                .WithPromotedFourthQuarters(facts, yearsFromReports)
                .Where(f => formFilter == null || StatementTableForms.Filed(f.Form) == formFilter)
                .GroupBy(f => (f.FiscalYear, f.FiscalPeriod))
                .Select(g =>
                    FinancialFactSeriesShaper.PickBestFact(
                        g,
                        conceptPriority,
                        asOriginallyReported,
                        facts
                    )
                )
                .Where(f => f != null)
        );

    /// <summary>
    /// The flow rows plus the quarters they leave out: a second or third quarter as the cumulative figure less
    /// the one before it, then a fourth as the shown year less its shown three quarters. Each added row lands in
    /// <paramref name="derived"/>. A fiscal year derives from its own filings only: a later year's restated
    /// comparative would not match the quarter shown.
    /// </summary>
    /// <param name="filedFacts">
    /// The alias's rows as filed: one that a proven total stands for still shows that its year was restated.
    /// </param>
    /// <param name="firstFiled">
    /// As <see cref="FourthQuarterProof.Read"/> takes it; given, a fourth quarter a release contradicts is left out too.
    /// </param>
    /// <param name="yearsFromReports">As <see cref="Pick"/> takes it.</param>
    public static List<FinancialFact> PickWithDerivedQuarters(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool nonNegative,
        ComparableRevenueTotals revenueTotals,
        IReadOnlyCollection<FinancialFact> filedFacts,
        HashSet<FinancialFact> derived,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        WithheldBankRevenue withheld = null
    )
    {
        withheld ??= WithheldBankRevenue.None;
        var filed = new HashSet<FinancialFact>(facts, ReferenceEqualityComparer.Instance);
        var rejectNegative = nonNegative ? conceptPriority.Keys.ToHashSet() : null;
        var withQuarters = facts
            .GroupBy(f => f.FiscalYear)
            .SelectMany(year =>
                StatementQuarterDerivation.AppendDerived(year.ToList(), rejectNegative)
            )
            .ToList();
        withQuarters = withheld.Filter(withQuarters, facts);
        derived.UnionWith(withQuarters.Where(f => !filed.Contains(f)));
        var picked = withheld.Filter(
            Pick(withQuarters, conceptPriority, false, null, yearsFromReports),
            facts
        );
        var shown = new HashSet<FinancialFact>(picked, ReferenceEqualityComparer.Instance);
        // The figures another one stands for still show that a year was restated, to the reading without the checks
        // as well: that one has to be the figure shown today.
        var removed = revenueTotals.RemovedFrom(filedFacts);
        var withFourth = DerivedFourthQuarter.Append(
            picked,
            nonNegative,
            withQuarters,
            revenueTotals,
            firstFiled?.Beside(
                DerivedFourthQuarter.Append(
                    picked,
                    nonNegative,
                    withQuarters,
                    revenueTotals,
                    removed: removed
                )
            ),
            removed: removed
        );
        withFourth = withheld.Filter(withFourth, facts);
        if (yearsFromReports)
            withFourth.RemoveAll(LateYearFourthQuarter.Withheld(withFourth, withQuarters).Contains);
        derived.UnionWith(withFourth.Where(f => !shown.Contains(f)));
        return firstFiled == null
            ? withFourth
            : withFourth.FindAll(row =>
                row.FiscalPeriod != SecFiscalPeriod.Q4 || !firstFiled.Contradicts(row)
            );
    }
}
