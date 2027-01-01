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
        Pick(
            facts,
            conceptPriority,
            asOriginallyReported,
            formFilter,
            yearsFromReports,
            reportYearEvidence: null
        );

    /// <summary>Picks the series with separate filing evidence for the year an annual report covers.</summary>
    public static List<FinancialFact> Pick(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        DocumentType formFilter,
        bool yearsFromReports,
        IReadOnlyCollection<FinancialFact> reportYearEvidence
    ) =>
        FinancialFactSeriesShaper.DedupeByReportingSpan(
            ReportedQuarterPromotion
                .WithPromotedFourthQuarters(facts, yearsFromReports, reportYearEvidence)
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
    /// As <see cref="DerivedFourthQuarter.Append"/> takes it; given, it only adds fourth quarters to these rows or labels one.
    /// </param>
    /// <param name="yearsFromReports">As <see cref="Pick"/> takes it.</param>
    /// <param name="bankPeriods">As <see cref="DerivedFourthQuarter.Append"/> takes it.</param>
    public static List<FinancialFact> PickWithDerivedQuarters(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool nonNegative,
        ComparableRevenueTotals revenueTotals,
        IReadOnlyCollection<FinancialFact> filedFacts,
        HashSet<FinancialFact> derived,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        WithheldBankRevenue withheld = null,
        BankPeriodEvidence bankPeriods = null
    ) =>
        PickWithDerivedQuarters(
            facts,
            conceptPriority,
            nonNegative,
            revenueTotals,
            filedFacts,
            derived,
            firstFiled,
            yearsFromReports: yearsFromReports,
            withheld: withheld,
            reportYearEvidence: null,
            bankPeriods: bankPeriods
        );

    /// <summary>Picks and derives from the selected facts, using separate evidence only to date each annual report.</summary>
    public static List<FinancialFact> PickWithDerivedQuarters(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool nonNegative,
        ComparableRevenueTotals revenueTotals,
        IReadOnlyCollection<FinancialFact> filedFacts,
        HashSet<FinancialFact> derived,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        WithheldBankRevenue withheld,
        IReadOnlyCollection<FinancialFact> reportYearEvidence,
        BankPeriodEvidence bankPeriods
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
        var picked = withheld.KeepPlaces(
            withheld.Filter(
                Pick(
                    withQuarters,
                    conceptPriority,
                    false,
                    null,
                    yearsFromReports,
                    reportYearEvidence
                ),
                facts
            ),
            facts
        );
        var shown = new HashSet<FinancialFact>(picked, ReferenceEqualityComparer.Instance);
        var keeping = yearsFromReports
            ? LateYearFourthQuarter.Keeping(reportYearEvidence ?? withQuarters)
            : null;
        var withFourth = DerivedFourthQuarter.Append(
            picked,
            nonNegative,
            withQuarters,
            revenueTotals,
            firstFiled,
            laterReports: null,
            // The figures another one stands for still show that a year was restated.
            removed: revenueTotals.RemovedFrom(filedFacts),
            bankPeriods: bankPeriods,
            keeping: keeping
        );
        withFourth = withheld.KeepPlaces(withheld.Filter(withFourth, facts), facts);
        if (keeping != null)
            withFourth.RemoveAll(LateYearFourthQuarter.Withheld(withFourth, keeping).Contains);
        derived.UnionWith(withFourth.Where(f => !shown.Contains(f)));
        return withFourth;
    }
}
