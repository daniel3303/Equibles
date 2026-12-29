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
    /// The filed versions, as a bank's sum, of each year that shows at that sum with no fourth quarter, each of the
    /// other three shown or contradicted by a later filing.
    /// </param>
    internal sealed record Rows(
        List<FinancialFact> Today,
        List<FinancialFact> WithFirstFiled,
        IReadOnlySet<int> ReplacedYears,
        List<FinancialFact> WithheldYears
    )
    {
        public static Rows None { get; } = new([], [], new HashSet<int>(), []);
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
        CancellationToken cancellationToken = default
    )
    {
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var rows = await LoadWithReplacedYears(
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
            // Only a fourth quarter worked out from its year can leave with it, and none is reported.
            statements: null,
            AnnualFactRows.Empty,
            row => row.FiscalYear == fiscalYear && row.FiscalPeriod == period,
            cancellationToken
        );
        return rows.Today.Find(row =>
            row.FiscalYear == fiscalYear
            && row.FiscalPeriod == period
            && !StatementQuarterDerivation.IsDerived(row)
        );
    }

    /// <summary>The issuer's bank-sum rows; none where nothing filed gives it a sum.</summary>
    /// <param name="bank">The bank's parts and the filings that can supply a missing total.</param>
    /// <param name="concepts">The stored concepts of the caller's lines, those of the revenue alias among them.</param>
    /// <param name="totals">The issuer's proven revenue totals, as the fact series reads them.</param>
    /// <param name="firstFiled">As <see cref="DerivedFourthQuarter.Append"/> takes it; null gives the same rows twice.</param>
    /// <param name="statements">As <see cref="LaterReportRevenueFacts.Replace"/> takes them; null replaces no year.</param>
    /// <param name="annual">The annual figures a host states for the issuer.</param>
    /// <param name="canFill">The periods this request can render from a stated total.</param>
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
        CancellationToken cancellationToken = default
    )
    {
        bool InScope(FinancialFact row) => canFill == null || canFill(row);
        if (
            !bank.StatesBothParts
            && bank.Proof.Sums.Count == 0
            && BankStatedCandidates.Of([bank.Proof], InScope).IsEmpty
        )
            return Rows.None;

        var ranked = RevenueLines(concepts);
        var lines = ranked.ConvertAll(line => line.Concept);
        var conceptsById = lines.ToDictionary(
            c => c.Id,
            c => new FinancialConceptAliases.ConceptRef(c.Taxonomy, c.Tag)
        );
        var revenue =
            lines.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerId(issuerId, lines)
                    .ToListAsync(cancellationToken);
        var (facts, priority, withheld) = bank.Read(
            revenue,
            ranked.ToDictionary(line => line.Concept.Id, line => line.Rank),
            conceptsById,
            totals
        );
        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        // Every row of the series, the issuer's own tags included.
        var all = Read(null);
        var quarters = all.FindAll(row => row.FiscalPeriod != SecFiscalPeriod.FullYear);
        var today = all;
        List<FinancialFact> restated = [];
        // Read a replacing year where a quarter can fall with it or where the host can label it as first filed.
        if (
            DerivedFourthQuarter.WithoutReplacedYears(quarters).Count != quarters.Count
            || firstFiled != null && !annual.IsEmpty
        )
        {
            var later = await LaterReportRevenueFacts.Replace(
                financialFactRepository,
                statements,
                all,
                lines.ConvertAll(line => line.Id),
                conceptsById,
                cancellationToken
            );
            var years = annual
                .ReplaceAnnual(issuerId, AnnualFactsMetric.Revenue, later)
                .FindAll(row => row.FiscalPeriod == SecFiscalPeriod.FullYear);
            var kept = DerivedFourthQuarter.WithoutReplacedYears([.. quarters, .. years]);
            var dropped = quarters.Except(kept).ToHashSet();
            // The statement replaces its own year. This series still reads the basis that its filings prove.
            today = all.FindAll(row => !dropped.Contains(row));
            // A host override only labels a quarter where it also states that the year was restated.
            restated = annual.Overrides(issuerId, AnnualFactsMetric.Revenue)
                ? years.FindAll(annual.IsRestated)
                : years.Except(all).ToList();
        }
        var replaced = quarters.Except(today).Select(row => row.FiscalYear).ToHashSet();
        var withheldYears = WithheldYears();
        var stated = await BankStatedTotalFacts.Load(
            financialFactRepository,
            [bank.Proof],
            revenue,
            conceptsById,
            figure => InScope(figure) && BankStatedTotals.IsMissing(figure, today),
            cancellationToken: cancellationToken
        );
        var sums = SumsOf(stated.Fill(today));
        if (firstFiled == null)
            return new Rows(sums, sums, replaced, withheldYears);

        var labelled = LaterReportRevenue.MarkFirstFiledQuarters(
            Read(firstFiled),
            restated,
            facts,
            firstFiled
        );
        var printed = sums.FindAll(BankStatedTotals.IsStated);
        var withFirstFiled = sums.ToList();
        foreach (
            var row in labelled.Where(row =>
                row.AsFirstFiled
                && (
                    row.FinancialConceptId == BankTopLine.ConceptId
                    || replaced.Contains(row.FiscalYear)
                )
                && BankStatedTotals.IsMissing(row, printed)
            )
        )
        {
            var index = withFirstFiled.FindIndex(own =>
                own.FiscalYear == row.FiscalYear && own.FiscalPeriod == row.FiscalPeriod
            );
            if (index < 0)
                withFirstFiled.Add(row);
            else if (firstFiled.TakesOver(row, withFirstFiled[index]))
                withFirstFiled[index] = row;
        }
        return new Rows(sums, withFirstFiled, replaced, withheldYears);

        List<FinancialFact> Read(FirstFiledReleaseChecks checks) =>
            FlowFactRows.PickWithDerivedQuarters(
                facts,
                priority,
                StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
                totals,
                revenue,
                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                checks,
                withheld
            );

        List<FinancialFact> WithheldYears()
        {
            SecFiscalPeriod[] others = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
            // A contradicted quarter counts: the bank filed it, so its year still measures revenue though no fourth can
            // be worked out. A refused marker does not: no filing states that sum.
            var years = today
                .GroupBy(row => row.FiscalYear)
                .Where(year =>
                    year.All(row => row.FiscalPeriod != SecFiscalPeriod.Q4)
                    && year.FirstOrDefault(row => row.FiscalPeriod == SecFiscalPeriod.FullYear)
                        is { } annual
                    && WithheldBankRevenue.ShowsTheSum(annual, facts)
                    && others.All(period =>
                        year.Any(row => row.FiscalPeriod == period)
                        || withheld.HasContradictedQuarter(annual, period, facts)
                    )
                )
                .Select(year => year.First(row => row.FiscalPeriod == SecFiscalPeriod.FullYear))
                .ToList();
            return facts.FindAll(f =>
                f.FinancialConceptId == BankTopLine.ConceptId
                && years.Exists(year =>
                    year.PeriodStart == f.PeriodStart
                    && year.PeriodEnd == f.PeriodEnd
                    && year.Unit == f.Unit
                )
            );
        }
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
}
