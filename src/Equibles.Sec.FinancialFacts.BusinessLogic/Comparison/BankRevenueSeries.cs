using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

/// <summary>
/// The bank sums the fact series shows, for a statement that shows one of them. Whether a bank's revenue is its own
/// tag or its bank sum is decided by its whole history (<see cref="BankTopLine"/>), which the statement's one period
/// cannot tell. A row under the bank's own tag is left out: it can be a part of the sum.
/// </summary>
public static class BankRevenueSeries
{
    /// <summary>
    /// The bank sum the series shows for one fiscal period, for a reader that holds that period alone; null where it
    /// shows none or works it out from longer figures.
    /// </summary>
    /// <param name="yearsFromReports">As <see cref="FlowFactRows.Pick"/> takes it.</param>
    public static async Task<FinancialFact> LoadReported(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        RevenueTotalsOptIn revenueTotalsOptIn,
        Guid issuerId,
        int fiscalYear,
        SecFiscalPeriod period,
        bool yearsFromReports,
        CancellationToken cancellationToken = default
    )
    {
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var (rows, _) = await LoadRows(
            financialFactRepository,
            await BankTopLineFacts.Load(
                financialFactRepository,
                financialConceptRepository,
                issuerId,
                cancellationToken
            ),
            await financialConceptRepository.Resolve(
                refs.Select(r => r.Taxonomy).Distinct().ToList(),
                refs.Select(r => r.Tag).Distinct().ToList(),
                cancellationToken
            ),
            await RevenueTotalFacts.LoadAlias(
                revenueTotalsOptIn,
                financialFactRepository,
                financialConceptRepository,
                [issuerId],
                cancellationToken
            ),
            issuerId,
            firstFiled: null,
            includeBaselineFourths: false,
            yearsFromReports,
            cancellationToken,
            row => row.FiscalYear == fiscalYear && row.FiscalPeriod == period
        );
        return rows.Find(row =>
            row.FinancialConceptId == BankTopLine.ConceptId
            && row.FiscalYear == fiscalYear
            && row.FiscalPeriod == period
            && !StatementQuarterDerivation.IsDerived(row)
        );
    }

    /// <summary>The issuer's bank-sum rows, one a fiscal period, as the fact series shows them.</summary>
    /// <param name="bank">
    /// The bank's parts; without both, and without a filing that may print the missing one
    /// (<see cref="BankStatedTotals"/>), there is no sum and nothing is read.
    /// </param>
    /// <param name="concepts">The stored concepts of the caller's lines, those of the revenue alias among them.</param>
    /// <param name="totals">The issuer's proven revenue totals, as the fact series reads them.</param>
    /// <param name="firstFiled">As <see cref="FourthQuarterProof.Read"/> takes it.</param>
    /// <param name="yearsFromReports">As <see cref="FlowFactRows.Pick"/> takes it.</param>
    public static async Task<List<FinancialFact>> Load(
        StatementFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        CancellationToken cancellationToken = default
    )
    {
        var (series, _) = await LoadRows(
            financialFactRepository,
            bank,
            concepts,
            totals,
            issuerId,
            firstFiled,
            includeBaselineFourths: false,
            yearsFromReports,
            cancellationToken
        );
        return SumsOf(series);
    }

    /// <summary>
    /// The same rows, with the fiscal years whose fourth quarter the series drops because another figure took the
    /// place of the year it was worked out from (<see cref="DerivedFourthQuarter.WithoutReplacedYears"/>).
    /// </summary>
    /// <param name="statements">As <see cref="LaterReportRevenueFacts.Replace"/> takes them; null replaces no year.</param>
    /// <param name="annual">The annual figures a host states for the issuer.</param>
    /// <param name="statementPeriods">The periods this request can render.</param>
    /// <param name="yearsFromReports">As <see cref="FlowFactRows.Pick"/> takes it.</param>
    internal static async Task<(
        List<FinancialFact> Sums,
        HashSet<int> Replaced
    )> LoadWithReplacedYears(
        StatementFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        IQueryable<ReportedFinancialStatement> statements,
        AnnualFactRows annual,
        IReadOnlySet<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> statementPeriods,
        bool yearsFromReports,
        CancellationToken cancellationToken = default
    )
    {
        // As in the fact history, a host can own the annual line yet leave a year empty.
        // Only a figure it supplies for that year can rule out a quarter on another basis.
        var hostAnnual = annual.Annual(issuerId, AnnualFactsMetric.Revenue);
        var (series, baselineFourths) = await LoadRows(
            financialFactRepository,
            bank,
            concepts,
            totals,
            issuerId,
            firstFiled,
            includeBaselineFourths: true,
            yearsFromReports,
            cancellationToken,
            row =>
                statementPeriods.Contains((row.FiscalYear, row.FiscalPeriod))
                && (
                    hostAnnual == null
                    || (
                        row.FiscalPeriod != SecFiscalPeriod.FullYear
                        && BankStatedTotals.IsMissing(row, hostAnnual)
                    )
                )
        );
        List<FinancialFact> rows =
            baselineFourths.Count == 0 ? series : [.. series, .. baselineFourths];
        // Most series hold no quarter that stands or falls with its year, and need nothing more read.
        var quarters = rows.FindAll(row => row.FiscalPeriod != SecFiscalPeriod.FullYear);
        if (DerivedFourthQuarter.WithoutReplacedYears(quarters).Count == quarters.Count)
            return (SumsOf(series), []);

        var lines = RevenueLines(concepts);
        var shown = annual.ReplaceAnnual(
            issuerId,
            AnnualFactsMetric.Revenue,
            await LaterReportRevenueFacts.Replace(
                financialFactRepository,
                statements,
                rows,
                lines.Select(line => line.Concept.Id).ToList(),
                lines.ToDictionary(
                    line => line.Concept.Id,
                    line => new FinancialConceptAliases.ConceptRef(
                        line.Concept.Taxonomy,
                        line.Concept.Tag
                    )
                ),
                cancellationToken
            )
        );
        var kept = DerivedFourthQuarter
            .WithoutReplacedYears(shown)
            .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var dropped = quarters.FindAll(row => !kept.Contains(row));
        return (
            SumsOf(series.FindAll(row => !dropped.Contains(row))),
            dropped.Select(row => row.FiscalYear).ToHashSet()
        );
    }

    private static List<FinancialFact> SumsOf(List<FinancialFact> rows) =>
        rows.FindAll(row => row.FinancialConceptId == BankTopLine.ConceptId);

    // The caller's concepts of the revenue alias, each with its rank there.
    private static List<(ConceptKey Concept, int Rank)> RevenueLines(
        IReadOnlyCollection<ConceptKey> concepts
    )
    {
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var rankByPair = new Dictionary<(FactTaxonomy, string), int>();
        foreach (var (reference, rank) in refs.Select((reference, rank) => (reference, rank)))
            rankByPair.TryAdd((reference.Taxonomy, reference.Tag), rank);
        return
        [
            .. concepts
                .Where(c => rankByPair.ContainsKey((c.Taxonomy, c.Tag)))
                .Select(c => (c, rankByPair[(c.Taxonomy, c.Tag)])),
        ];
    }

    // Every row of the series, the issuer's own tags included.
    private static async Task<(
        List<FinancialFact> Series,
        List<FinancialFact> BaselineFourths
    )> LoadRows(
        StatementFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        bool includeBaselineFourths,
        bool yearsFromReports,
        CancellationToken cancellationToken,
        Func<FinancialFact, bool> canFill = null
    )
    {
        bool InScope(FinancialFact row) => canFill == null || canFill(row);
        if (
            !bank.StatesBothParts
            && bank.Proof.Sums.Count == 0
            && BankStatedCandidates.Of([bank.Proof], InScope).IsEmpty
        )
            return ([], []);

        var ranked = RevenueLines(concepts);
        var lines = ranked.ConvertAll(line => line.Concept);
        var revenue =
            lines.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerId(issuerId, lines)
                    .ToListAsync(cancellationToken);
        var conceptsById = lines.ToDictionary(
            c => c.Id,
            c => new FinancialConceptAliases.ConceptRef(c.Taxonomy, c.Tag)
        );
        var (facts, priority, withheld) = bank.Read(
            revenue,
            ranked.ToDictionary(line => line.Concept.Id, line => line.Rank),
            conceptsById,
            totals
        );
        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        var series = Pick(yearsFromReports);
        // The statement can derive the quarter from its own lines, so the replacement check also needs quarters
        // that the fiscal-year rules hide. Both picks use the same facts.
        var baselineFourths =
            includeBaselineFourths && yearsFromReports
                ? Pick(useReportedYears: false)
                    .FindAll(row => row.FiscalPeriod == SecFiscalPeriod.Q4)
                : [];
        // A bank's total only its own statement names fills what the finished series still lacks.
        var stated = await BankStatedTotalFacts.Load(
            financialFactRepository,
            [bank.Proof],
            revenue,
            conceptsById,
            figure => InScope(figure) && BankStatedTotals.IsMissing(figure, series),
            cancellationToken: cancellationToken
        );
        return (stated.Fill(series), baselineFourths);

        List<FinancialFact> Pick(bool useReportedYears) =>
            FlowFactRows.PickWithDerivedQuarters(
                facts,
                priority,
                StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
                totals,
                revenue,
                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                firstFiled,
                yearsFromReports: useReportedYears,
                withheld: withheld
            );
    }
}
