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
    /// <summary>Read the canonical revenue alias across an issuer's fiscal periods.</summary>
    /// <param name="financialFactRepository">The repository scoped to the requested knowledge date, when applicable.</param>
    /// <param name="bank">The issuer's component evidence read at the same knowledge date.</param>
    /// <param name="concepts">The resolved revenue concepts.</param>
    /// <param name="totals">The revenue alias's proven totals.</param>
    /// <param name="issuerId">The issuer whose history is read.</param>
    /// <param name="firstFiled">The available filing-vintage checks for derived quarters.</param>
    /// <param name="yearsFromReports">As <see cref="FlowFactRows.Pick"/> takes it.</param>
    /// <param name="asOriginallyReported">Whether to select the earliest available filing for each period.</param>
    /// <param name="cancellationToken">Cancels the evidence reads.</param>
    public static async Task<List<FinancialFact>> Read(
        FinancialFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        bool asOriginallyReported = false,
        CancellationToken cancellationToken = default
    )
    {
        var rows = await LoadRows(
            financialFactRepository,
            bank,
            concepts,
            totals,
            issuerId,
            firstFiled,
            yearsFromReports,
            cancellationToken,
            asOriginallyReported: asOriginallyReported,
            includeNative: true
        );
        if (
            asOriginallyReported
            || !rows.Exists(row =>
                row.FiscalPeriod == SecFiscalPeriod.FullYear
                && row.FinancialConceptId != BankTopLine.ConceptId
            )
        )
            return rows;

        var lines = RevenueLines(concepts);
        return DerivedFourthQuarter.WithoutReplacedYears(
            await LaterReportRevenueFacts.Replace(
                financialFactRepository,
                financialFactRepository.GetReportedStatements(),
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
    }

    /// <summary>
    /// The bank sum the series shows for one fiscal period, for a reader that holds that period alone; null where it
    /// shows none or works it out from longer figures.
    /// </summary>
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
        var row = await ReadPeriod(
            financialFactRepository,
            financialConceptRepository,
            revenueTotalsOptIn,
            issuerId,
            fiscalYear,
            period,
            yearsFromReports,
            cancellationToken
        );
        return row?.FinancialConceptId == BankTopLine.ConceptId ? row : null;
    }

    internal static async Task<FinancialFact> ReadPeriod(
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
        var rows = await LoadRows(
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
            yearsFromReports,
            cancellationToken,
            row => row.FiscalYear == fiscalYear && row.FiscalPeriod == period,
            includeNative: true
        );
        return rows.Find(row =>
            row.FiscalYear == fiscalYear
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
    ) =>
        SumsOf(
            await LoadRows(
                financialFactRepository,
                bank,
                concepts,
                totals,
                issuerId,
                firstFiled,
                yearsFromReports,
                cancellationToken
            )
        );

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
        var replacedYears = new HashSet<int>();
        List<FinancialFact> baselineFourths = yearsFromReports ? [] : null;
        var hostAnnual = annual.Annual(issuerId, AnnualFactsMetric.Revenue);
        var series = await LoadRows(
            financialFactRepository,
            bank,
            concepts,
            totals,
            issuerId,
            firstFiled,
            yearsFromReports,
            cancellationToken,
            row => statementPeriods.Contains((row.FiscalYear, row.FiscalPeriod)),
            replacedYears: replacedYears,
            baselineFourths: baselineFourths,
            eligibleForFill: row =>
                hostAnnual == null
                || (
                    row.FiscalPeriod != SecFiscalPeriod.FullYear
                    && BankStatedTotals.IsMissing(row, hostAnnual)
                )
        );
        // A held fourth quarter can still be derived by the statement when its annual input was replaced.
        List<FinancialFact> rows = baselineFourths is { Count: > 0 }
            ? [.. series, .. baselineFourths]
            : series;
        // Most series hold no quarter that stands or falls with its year, and need nothing more read.
        var quarters = rows.FindAll(row => row.FiscalPeriod != SecFiscalPeriod.FullYear);
        if (DerivedFourthQuarter.WithoutReplacedYears(quarters).Count == quarters.Count)
            return (SumsOf(series), replacedYears);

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
        replacedYears.UnionWith(dropped.Select(row => row.FiscalYear));
        return (SumsOf(series.FindAll(row => !dropped.Contains(row))), replacedYears);
    }

    private static List<FinancialFact> SumsOf(List<FinancialFact> rows) =>
        rows.FindAll(row => row.FinancialConceptId == BankTopLine.ConceptId);

    /// <summary>The selected filed revenue rows for the period, with evidence loaded for the whole batch.</summary>
    internal static async Task<Dictionary<Guid, FinancialFact>> ReadPeriods(
        StatementFactRepository repository,
        FinancialConceptRepository conceptRepository,
        RevenueTotalsOptIn optIn,
        IReadOnlyCollection<Guid> issuerIds,
        int year,
        SecFiscalPeriod period,
        IReadOnlyDictionary<Guid, bool> yearsFromReports
    )
    {
        if (issuerIds.Count == 0)
            return [];
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var ranked = RevenueLines(
            await conceptRepository.Resolve(
                refs.Select(f => f.Taxonomy).Distinct().ToList(),
                refs.Select(f => f.Tag).Distinct().ToList()
            )
        );
        var lines = ranked.ConvertAll(line => line.Concept);
        var concepts = lines.ToDictionary(
            c => c.Id,
            c => new FinancialConceptAliases.ConceptRef(c.Taxonomy, c.Tag)
        );
        var priority = ranked.ToDictionary(line => line.Concept.Id, line => line.Rank);
        List<FinancialFact> revenue =
            lines.Count == 0
                ? []
                : await repository
                    .GetConsolidatedByIssuerIds(issuerIds, lines)
                    .AsNoTracking()
                    .ToListAsync();
        var totals = await RevenueTotalFacts.LoadAlias(
            optIn,
            repository,
            conceptRepository,
            issuerIds,
            held: revenue
        );
        var banks = await BankTopLineFacts.LoadMany(repository, conceptRepository, issuerIds);
        var byIssuer = revenue.ToLookup(f => f.EquityIssuerId);
        var rows = banks.ToDictionary(
            pair => pair.Key,
            pair =>
                SelectRows(
                    pair.Value,
                    byIssuer[pair.Key].ToList(),
                    priority,
                    concepts,
                    totals,
                    firstFiled: null,
                    yearsFromReports[pair.Key],
                    asOriginallyReported: false
                )
        );
        var stated = await BankStatedTotalFacts.Load(
            repository,
            banks.Values.Select(bank => bank.Proof).ToList(),
            revenue,
            concepts,
            figure =>
                (figure.FiscalYear, figure.FiscalPeriod) == (year, period)
                && BankStatedTotals.IsMissing(figure, rows[figure.EquityIssuerId])
        );
        return rows.Select(pair =>
                (
                    pair.Key,
                    Row: stated
                        .For(pair.Key)
                        .Fill(pair.Value)
                        .Find(f =>
                            (f.FiscalYear, f.FiscalPeriod) == (year, period)
                            && !StatementQuarterDerivation.IsDerived(f)
                        )
                )
            )
            .Where(pair => pair.Row != null)
            .ToDictionary(pair => pair.Key, pair => pair.Row);
    }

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
    private static async Task<List<FinancialFact>> LoadRows(
        FinancialFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        CancellationToken cancellationToken,
        Func<FinancialFact, bool> canFill = null,
        bool asOriginallyReported = false,
        bool includeNative = false,
        HashSet<int> replacedYears = null,
        List<FinancialFact> baselineFourths = null,
        Func<FinancialFact, bool> eligibleForFill = null
    )
    {
        bool InScope(FinancialFact row) => canFill == null || canFill(row);
        bool Eligible(FinancialFact row) => eligibleForFill == null || eligibleForFill(row);
        if (
            !includeNative
            && !bank.StatesBothParts
            && bank.Proof.Sums.Count == 0
            && BankStatedCandidates
                .Of([bank.Proof], row => InScope(row) && Eligible(row), asOriginallyReported)
                .IsEmpty
        )
            return [];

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
        var rows = SelectRows(
            bank,
            revenue,
            ranked.ToDictionary(line => line.Concept.Id, line => line.Rank),
            conceptsById,
            totals,
            firstFiled,
            yearsFromReports,
            asOriginallyReported,
            baselineFourths
        );
        // A held fourth quarter can still supply an input to check when the statement works it out on its own.
        var scopedRows = baselineFourths is { Count: > 0 } ? rows.Concat(baselineFourths) : rows;
        Func<FinancialFact, bool> inScopeOrInput =
            canFill == null
                ? InScope
                : BankStatedTotals.ScopeWithInputs(scopedRows, InScope, asOriginallyReported);
        var stated = await BankStatedTotalFacts.Load(
            financialFactRepository,
            [bank.Proof],
            revenue,
            conceptsById,
            figure =>
                Eligible(figure)
                && inScopeOrInput(figure)
                && BankStatedTotals.IsMissing(figure, rows, asOriginallyReported),
            asOriginallyReported: asOriginallyReported,
            cancellationToken: cancellationToken
        );
        return replacedYears == null
            ? stated.Fill(rows, asOriginallyReported)
            : stated.FillForStatement(rows, baselineFourths ?? [], replacedYears);
    }

    private static List<FinancialFact> SelectRows(
        BankTopLineFacts.Components bank,
        List<FinancialFact> revenue,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        ComparableRevenueTotals totals,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        bool asOriginallyReported,
        List<FinancialFact> baselineFourths = null
    )
    {
        var (facts, priority, withheld) = bank.Read(revenue, revenuePriority, conceptsById, totals);
        if (asOriginallyReported)
            return FlowFactRows.Pick(facts, priority, true, null, yearsFromReports);

        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        var rows = Pick(yearsFromReports);
        if (yearsFromReports && baselineFourths != null)
            baselineFourths.AddRange(
                Pick(useReportedYears: false).Where(row => row.FiscalPeriod == SecFiscalPeriod.Q4)
            );
        return rows;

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
