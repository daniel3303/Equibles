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
    /// <summary>The issuer's bank-sum rows, one a fiscal period, as the fact series shows them.</summary>
    /// <param name="Today">Without the quarters as first filed.</param>
    /// <param name="WithFirstFiled">
    /// With them. One of a replaced year is among them under whichever concept states that year, since the series
    /// shows no other fourth quarter of it.
    /// </param>
    /// <param name="ReplacedYears">
    /// The fiscal years whose fourth quarter <paramref name="Today"/> leaves out because another figure took the place
    /// of the year it was worked out from (<see cref="DerivedFourthQuarter.WithoutReplacedYears"/>).
    /// </param>
    /// <param name="WithheldYears">
    /// The filed versions, as a bank's sum, of each year that shows at that sum with no fourth quarter. Its other
    /// quarters are shown, contradicted by a later filing, or established by dates on a recovered calendar.
    /// </param>
    internal sealed record Rows(
        List<FinancialFact> Today,
        List<FinancialFact> WithFirstFiled,
        IReadOnlySet<int> ReplacedYears,
        List<FinancialFact> WithheldYears
    )
    {
        public static Rows None { get; } = new([], [], new HashSet<int>(), []);

        /// <summary>What the reading leaves out, which also knows the totals it put under their own period.</summary>
        public WithheldBankRevenue Withheld { get; init; } = WithheldBankRevenue.None;
    }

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
            includeNative: true,
            replaceNativeYears: true
        );
        return rows.WithFirstFiled;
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
        return rows.Today.Find(row =>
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
            (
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
            ).WithFirstFiled
        );

    /// <summary>
    /// The same rows, with the fiscal years whose fourth quarter the series drops because another figure took the
    /// place of the year it was worked out from (<see cref="DerivedFourthQuarter.WithoutReplacedYears"/>).
    /// </summary>
    /// <param name="statements">As <see cref="LaterReportRevenueFacts.Replace"/> takes them; null replaces no year.</param>
    /// <param name="annual">The annual figures a host states for the issuer.</param>
    /// <param name="statementPeriods">The periods this request can render.</param>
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
        var rows = await LoadWithReplacedYears(
            financialFactRepository,
            bank,
            concepts,
            totals,
            issuerId,
            firstFiled,
            statements,
            annual,
            row => statementPeriods.Contains((row.FiscalYear, row.FiscalPeriod)),
            yearsFromReports,
            cancellationToken
        );
        return (rows.WithFirstFiled, rows.ReplacedYears.ToHashSet());
    }

    internal static async Task<Rows> LoadWithReplacedYears(
        StatementFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        IQueryable<ReportedFinancialStatement> statements,
        AnnualFactRows annual,
        Func<FinancialFact, bool> canFill,
        bool yearsFromReports,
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
            canFill,
            statements: statements,
            annual: annual,
            includeBaselineFourths: true
        );
        // A total a later report states for a period that had only a line after the provision is under no tag of the
        // period's own reports.
        return new Rows(
            rows.Today.FindAll(row =>
                row.FinancialConceptId == BankTopLine.ConceptId || rows.Withheld.IsRehomed(row)
            ),
            rows.WithFirstFiled.FindAll(row =>
                row.FinancialConceptId == BankTopLine.ConceptId
                || rows.Withheld.IsRehomed(row)
                || row.AsFirstFiled && rows.ReplacedYears.Contains(row.FiscalYear)
            ),
            rows.ReplacedYears,
            rows.WithheldYears
        );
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
        IReadOnlyDictionary<Guid, bool> yearsFromReports,
        IReadOnlyDictionary<Guid, BankTopLineFacts.ProofReading> readings,
        bool excludeDisputedProvision = false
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
        var banks = await BankTopLineFacts.LoadMany(
            repository,
            conceptRepository,
            issuerIds,
            readings,
            default
        );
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
        return rows.Select(pair => (pair.Key, Row: ReadPeriod(pair.Key, pair.Value)))
            .Where(pair => pair.Row != null)
            .ToDictionary(pair => pair.Key, pair => pair.Row);

        FinancialFact ReadPeriod(Guid issuerId, List<FinancialFact> history)
        {
            var bank = banks[issuerId];
            var row = bank
                .Proof.FillVerifiedNegativeRevenue(
                    stated.For(issuerId).Fill(history),
                    concepts,
                    inScope: figure => (figure.FiscalYear, figure.FiscalPeriod) == (year, period)
                )
                .Find(f =>
                    (f.FiscalYear, f.FiscalPeriod) == (year, period)
                    && !StatementQuarterDerivation.IsDerived(f)
                );
            if (
                !excludeDisputedProvision
                || row == null
                || !bank.AfterProvisionRevenue.ProvesAmountOf(row)
            )
                return row;
            // Another tag can state the same amount. Only the history's exact tag can establish an unresolved repeat.
            return bank.Judge(concepts, byIssuer[issuerId].ToList())
                .IsDisputedAfterProvisionRepeat(row)
                ? null
                : row;
        }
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
    private static async Task<Rows> LoadRows(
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
        bool replaceNativeYears = false,
        IQueryable<ReportedFinancialStatement> statements = null,
        AnnualFactRows annual = null,
        bool includeBaselineFourths = false
    )
    {
        var hostAnnual = annual?.Annual(issuerId, AnnualFactsMetric.Revenue);
        bool Eligible(FinancialFact row) =>
            hostAnnual == null
            || (
                row.FiscalPeriod != SecFiscalPeriod.FullYear
                && BankStatedTotals.IsMissing(row, hostAnnual)
            );
        bool InScope(FinancialFact row) => canFill == null || canFill(row);
        if (
            !includeNative
            && !bank.StatesBothParts
            && bank.Proof.Sums.Count == 0
            && BankStatedCandidates
                .Of([bank.Proof], row => InScope(row) && Eligible(row), asOriginallyReported)
                .IsEmpty
        )
            return Rows.None;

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
        var (facts, priority, withheld) = ReadEvidence(
            bank,
            revenue,
            ranked.ToDictionary(line => line.Concept.Id, line => line.Rank),
            conceptsById,
            totals,
            asOriginallyReported
        );
        List<FinancialFact> Select(FirstFiledReleaseChecks checks, bool useReportedYears) =>
            PickRows(
                facts,
                priority,
                withheld,
                totals,
                revenue,
                checks,
                useReportedYears,
                asOriginallyReported,
                bank.Proof.Periods
            );
        var rows = Select(null, yearsFromReports);
        // A statement can still derive a fourth quarter the series holds, so check its inputs privately.
        List<FinancialFact> baselineFourths =
            includeBaselineFourths && yearsFromReports && !asOriginallyReported
                ? Select(null, useReportedYears: false)
                    .FindAll(row =>
                        row.FiscalPeriod == SecFiscalPeriod.Q4 && row.WorkedOutFrom != null
                    )
                : [];
        var quarters = rows.FindAll(row => row.FiscalPeriod != SecFiscalPeriod.FullYear);
        quarters.AddRange(baselineFourths);
        var replacedYears = new HashSet<int>();
        List<FinancialFact> restated = [];
        // A year under one of the issuer's own tags can be replaced by a later report.
        var hasNativeYear =
            replaceNativeYears
            && rows.Exists(row =>
                row.FiscalPeriod == SecFiscalPeriod.FullYear
                && row.FinancialConceptId != BankTopLine.ConceptId
            );
        var hasReplacedQuarter =
            DerivedFourthQuarter.WithoutReplacedYears(quarters).Count != quarters.Count;
        var readsHostYears =
            annual != null && (hasReplacedQuarter || (firstFiled != null && !annual.IsEmpty));
        if (!asOriginallyReported && (hasNativeYear || readsHostYears))
        {
            var later = withheld.Standing(
                rows,
                await LaterReportRevenueFacts.Replace(
                    financialFactRepository,
                    replaceNativeYears
                        ? financialFactRepository.GetReportedStatements()
                        : statements,
                    rows,
                    lines.ConvertAll(line => line.Id),
                    conceptsById,
                    cancellationToken
                )
            );
            var shown = annual?.ReplaceAnnual(issuerId, AnnualFactsMetric.Revenue, later) ?? later;
            restated =
                annual?.Overrides(issuerId, AnnualFactsMetric.Revenue) == true
                    ? shown.FindAll(annual.IsRestated)
                    : shown
                        .Except(rows)
                        .Where(row => row.FiscalPeriod == SecFiscalPeriod.FullYear)
                        .ToList();
            List<FinancialFact> dependents =
                baselineFourths.Count == 0 ? shown : [.. shown, .. baselineFourths];
            var kept = DerivedFourthQuarter.WithoutReplacedYears(dependents);
            var dropped = quarters.Except(kept).ToHashSet();
            replacedYears.UnionWith(dropped.Select(row => row.FiscalYear));
            baselineFourths.RemoveAll(dropped.Contains);
            // The statement renders a host's annual line itself; retain the series' filing basis for filling.
            rows = replaceNativeYears ? kept : rows.FindAll(row => !dropped.Contains(row));
        }
        var withheldYears = annual == null ? [] : WithheldYears();
        // A bank's total only its own statement names fills what the finished series still lacks.
        Func<FinancialFact, bool> inScopeOrInput =
            canFill == null
                ? InScope
                : BankStatedTotals.ScopeWithInputs(
                    rows.Concat(baselineFourths),
                    InScope,
                    asOriginallyReported
                );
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
        var statedRows = stated.Fill(rows, asOriginallyReported);
        var displayed =
            hostAnnual == null
                ? statedRows
                : annual.ReplaceAnnual(issuerId, AnnualFactsMetric.Revenue, statedRows);
        var candidates =
            asOriginallyReported || firstFiled == null
                ? null
                : Select(firstFiled, yearsFromReports);
        if (candidates != null && restated.Count > 0)
            candidates = LaterReportRevenue.MarkFirstFiledQuarters(
                candidates,
                restated,
                facts,
                firstFiled
            );
        var firstFiledFourths = candidates?.Where(row => row.AsFirstFiled) ?? [];
        var scopedCalculations = statedRows
            .Concat(baselineFourths)
            .Concat(firstFiledFourths)
            .Where(InScope);
        var (filled, keepingSignedInputs) = bank.Proof.FillVerifiedNegativeRevenueForPeriods(
            statedRows,
            displayed,
            scopedCalculations,
            conceptsById,
            asOriginallyReported,
            formFilter: null,
            inScope: InScope,
            eligible: figure =>
                figure.FiscalPeriod != SecFiscalPeriod.FullYear || hostAnnual == null
        );
        var keepingInputs = BankStatedTotals.KeepingInputs(rows, filled);
        bool KeepsInputs(FinancialFact row) => keepingInputs(row) && keepingSignedInputs(row);
        if (!ReferenceEquals(rows, filled))
        {
            var kept = filled.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
            replacedYears.UnionWith(
                rows.Where(row =>
                        row.FiscalPeriod == SecFiscalPeriod.Q4
                        && row.WorkedOutFrom != null
                        && !kept.Contains(row)
                    )
                    .Select(row => row.FiscalYear)
            );
            replacedYears.UnionWith(
                baselineFourths.Where(row => !KeepsInputs(row)).Select(row => row.FiscalYear)
            );
            replacedYears.UnionWith(
                firstFiledFourths
                    .Where(row => InScope(row) && !keepingSignedInputs(row))
                    .Select(row => row.FiscalYear)
            );
        }
        if (candidates == null)
            return new Rows(filled, filled, replacedYears, withheldYears) { Withheld = withheld };

        var overlay = OverlayFirstFiled(candidates, filled, firstFiled, KeepsInputs);
        return new Rows(filled, overlay, replacedYears, withheldYears) { Withheld = withheld };

        List<FinancialFact> WithheldYears()
        {
            SecFiscalPeriod[] others = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
            // A contradicted quarter counts: the bank filed it, so its year still measures revenue though no fourth can
            // be worked out. A refused marker does not: no filing states that sum.
            List<FinancialFact> contradicted = null;
            List<FinancialFact> ContradictedQuarters() =>
                contradicted ??= withheld.ContradictedQuarters(facts).ToList();

            ILookup<(Guid, string, string, SecFiscalPeriod), FinancialFact> bankQuarters = null;
            bool HasRecoveredQuarterChain(FinancialFact annual)
            {
                if (
                    annual.PeriodType != FactPeriodType.Duration
                    || !CurrencyUnits.IsCurrency(annual.Unit)
                    || annual.PeriodEnd.DayNumber - annual.PeriodStart.DayNumber
                        is < FiscalPeriodSpanDays.MinAnnual
                            or > FiscalPeriodSpanDays.MaxAnnual
                )
                    return false;

                // A later fiscal label can hide an exact bank quarter in selection. Its dates can
                // prove that the smaller tag is a part, but this evidence supplies no Q4 value.
                bankQuarters ??= rows.Concat(facts)
                    .Concat(ContradictedQuarters())
                    .Where(row =>
                        row.FinancialConceptId == BankTopLine.ConceptId
                        && row.Value > 0m
                        && row.PeriodType == FactPeriodType.Duration
                        && !StatementQuarterDerivation.IsDerived(row)
                        && row.FiscalPeriod is >= SecFiscalPeriod.Q1 and <= SecFiscalPeriod.Q3
                        && row.PeriodEnd.DayNumber - row.PeriodStart.DayNumber
                            is >= FiscalPeriodSpanDays.MinQuarter
                                and <= FiscalPeriodSpanDays.MaxQuarter
                    )
                    .ToLookup(row =>
                        (row.EquityIssuerId, row.Unit, row.DimensionsKey, row.FiscalPeriod)
                    );
                var byQuarter = others.Select(p =>
                    bankQuarters[(annual.EquityIssuerId, annual.Unit, annual.DimensionsKey, p)]
                );
                HashSet<DateOnly> starts = [annual.PeriodStart];
                foreach (var matches in byQuarter)
                {
                    starts = matches
                        .Where(row =>
                            starts.Contains(row.PeriodStart)
                            && row.PeriodEnd < annual.PeriodEnd
                            && StatementQuarterDerivation.OneBasis(row, annual)
                        )
                        .Select(row => row.PeriodEnd.AddDays(1))
                        .ToHashSet();
                    if (starts.Count == 0)
                        return false;
                }
                return starts.Any(start =>
                    annual.PeriodEnd.DayNumber - start.DayNumber
                        is >= FiscalPeriodSpanDays.MinQuarter
                            and <= FiscalPeriodSpanDays.MaxQuarter
                );
            }

            // A bank quarter can cancel to zero and still prove the annual measure.
            var bankPeriodFourths =
                baselineFourths.Count == 0
                    ? []
                    : LateYearFourthQuarter.Withheld(
                        baselineFourths.FindAll(row => row.BankPeriods != null),
                        facts
                    );
            var bankYearsWithoutFourth = rows.GroupBy(row => row.FiscalYear)
                .Where(year => year.All(row => row.FiscalPeriod != SecFiscalPeriod.Q4))
                .Select(year =>
                    (
                        Rows: year,
                        Annual: year.FirstOrDefault(row =>
                            row.FiscalPeriod == SecFiscalPeriod.FullYear
                        )
                    )
                )
                .Where(pair =>
                    pair.Annual != null && WithheldBankRevenue.ShowsTheSum(pair.Annual, facts)
                );
            var years = new List<FinancialFact>();
            var alignedYears = new List<(FinancialFact Annual, FinancialFact Aligned)>();
            foreach (var (year, annual) in bankYearsWithoutFourth)
            {
                var hasQuarters = others.All(period =>
                    year.Any(row => WithheldBankRevenue.IsQuarterOf(row, annual, period))
                    || ContradictedQuarters()
                        .Exists(row => WithheldBankRevenue.IsQuarterOf(row, annual, period))
                );
                // A proven bank quarter under another year's label stays private. Its annual basis
                // can still show that the smaller tag is a part, including on the proven aligned dates.
                var bankPeriod = bankPeriodFourths
                    .FirstOrDefault(row => ReferenceEquals(row.WorkedOutFrom[0], annual))
                    ?.BankPeriods;
                if (bankPeriod is { Kind: BankPeriodMatchKind.AlignedYear, Aligned: { } aligned })
                    alignedYears.Add((annual, aligned));
                if (
                    hasQuarters
                    || yearsFromReports && (HasRecoveredQuarterChain(annual) || bankPeriod != null)
                )
                    years.Add(annual);
            }
            return facts.FindAll(f =>
                f.FinancialConceptId == BankTopLine.ConceptId
                && (
                    years.Exists(year =>
                        year.PeriodStart == f.PeriodStart
                        && year.PeriodEnd == f.PeriodEnd
                        && year.Unit == f.Unit
                    )
                    || alignedYears.Exists(year =>
                        f.FiscalYear == year.Annual.FiscalYear
                        && f.FiscalPeriod == SecFiscalPeriod.FullYear
                        && f.PeriodType == year.Annual.PeriodType
                        && f.EquityIssuerId == year.Annual.EquityIssuerId
                        && f.DimensionsKey == year.Annual.DimensionsKey
                        && f.Unit == year.Annual.Unit
                        && f.PeriodStart == year.Aligned.PeriodStart
                        && f.PeriodEnd == year.Aligned.PeriodEnd
                        && StatementQuarterDerivation.OneBasis(f, year.Annual)
                    )
                )
            );
        }
    }

    internal static List<FinancialFact> OverlayFirstFiled(
        IEnumerable<FinancialFact> candidates,
        List<FinancialFact> current,
        FirstFiledReleaseChecks firstFiled,
        Func<FinancialFact, bool> keepingInputs,
        Func<FinancialFact, bool> fillsEmpty = null
    )
    {
        if (firstFiled == null)
            return current;
        var stated = current.FindAll(row =>
            BankStatedTotals.IsStated(row) || BankSumProof.IsVerifiedNegativeRevenue(row)
        );
        var rows = current.ToList();
        foreach (
            var candidate in candidates.Where(row =>
                row.AsFirstFiled && keepingInputs(row) && BankStatedTotals.IsMissing(row, stated)
            )
        )
        {
            var index = rows.FindIndex(own =>
                own.EquityIssuerId == candidate.EquityIssuerId
                && (
                    (own.FiscalYear, own.FiscalPeriod)
                        == (candidate.FiscalYear, candidate.FiscalPeriod)
                    || (own.PeriodStart, own.PeriodEnd, own.Unit)
                        == (candidate.PeriodStart, candidate.PeriodEnd, candidate.Unit)
                )
            );
            if (index >= 0)
            {
                if (firstFiled.TakesOver(candidate, rows[index]))
                    rows[index] = candidate;
            }
            else if (fillsEmpty?.Invoke(candidate) != false)
                rows.Add(candidate);
        }
        return rows;
    }

    private static List<FinancialFact> SelectRows(
        BankTopLineFacts.Components bank,
        List<FinancialFact> revenue,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        ComparableRevenueTotals totals,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        bool asOriginallyReported
    )
    {
        var (facts, priority, withheld) = ReadEvidence(
            bank,
            revenue,
            revenuePriority,
            conceptsById,
            totals,
            asOriginallyReported
        );
        return PickRows(
            facts,
            priority,
            withheld,
            totals,
            revenue,
            firstFiled,
            yearsFromReports,
            asOriginallyReported,
            bank.Proof.Periods
        );
    }

    private static (
        List<FinancialFact> Facts,
        Dictionary<Guid, int> Priority,
        WithheldBankRevenue Withheld
    ) ReadEvidence(
        BankTopLineFacts.Components bank,
        List<FinancialFact> revenue,
        IReadOnlyDictionary<Guid, int> revenuePriority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
        ComparableRevenueTotals totals,
        bool asOriginallyReported
    )
    {
        var (facts, priority, withheld) = bank.Read(
            revenue,
            revenuePriority,
            conceptsById,
            totals,
            asOriginallyReported
        );
        if (!asOriginallyReported)
            (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        facts = bank.WithConfirmedYears(facts, priority, withheld, asOriginallyReported);
        return (facts, priority, withheld);
    }

    private static List<FinancialFact> PickRows(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> priority,
        WithheldBankRevenue withheld,
        ComparableRevenueTotals totals,
        List<FinancialFact> revenue,
        FirstFiledReleaseChecks firstFiled,
        bool yearsFromReports,
        bool asOriginallyReported,
        BankPeriodEvidence bankPeriods
    ) =>
        asOriginallyReported
            ? withheld.KeepPlaces(
                FlowFactRows.Pick(facts, priority, true, null, yearsFromReports),
                facts
            )
            : FlowFactRows.PickWithDerivedQuarters(
                facts,
                priority,
                StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
                totals,
                revenue,
                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                firstFiled,
                yearsFromReports: yearsFromReports,
                withheld: withheld,
                bankPeriods: bankPeriods
            );
}
