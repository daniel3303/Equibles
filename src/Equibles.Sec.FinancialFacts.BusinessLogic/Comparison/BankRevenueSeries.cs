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
    /// <param name="WithFirstFiled">With them.</param>
    /// <param name="WithheldYears">The filed versions of each year whose sum shows with no fourth quarter, each of the other three shown or contradicted by a later filing.</param>
    public sealed record Rows(
        List<FinancialFact> Today,
        List<FinancialFact> WithFirstFiled,
        List<FinancialFact> WithheldYears
    )
    {
        public static Rows None { get; } = new([], [], []);
    }

    /// <summary>The issuer's bank-sum rows; none where it does not state both parts.</summary>
    /// <param name="bank">The bank's parts; without both there is no sum and nothing is read.</param>
    /// <param name="concepts">The stored concepts of the caller's lines, those of the revenue alias among them.</param>
    /// <param name="totals">The issuer's proven revenue totals, as the fact series reads them.</param>
    /// <param name="firstFiled">As <see cref="DerivedFourthQuarter.Append"/> takes it; null gives the same rows twice.</param>
    public static async Task<Rows> Load(
        StatementFactRepository financialFactRepository,
        BankTopLineFacts.Components bank,
        IReadOnlyCollection<ConceptKey> concepts,
        ComparableRevenueTotals totals,
        Guid issuerId,
        FirstFiledReleaseChecks firstFiled,
        CancellationToken cancellationToken = default
    )
    {
        if (!bank.StatesBothParts)
            return Rows.None;

        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var rankByPair = new Dictionary<(FactTaxonomy, string), int>();
        foreach (var (reference, rank) in refs.Select((reference, rank) => (reference, rank)))
            rankByPair.TryAdd((reference.Taxonomy, reference.Tag), rank);
        var lines = concepts.Where(c => rankByPair.ContainsKey((c.Taxonomy, c.Tag))).ToList();
        var revenue =
            lines.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerId(issuerId, lines)
                    .ToListAsync(cancellationToken);
        var (facts, priority, withheld) = bank.Read(
            revenue,
            lines.ToDictionary(c => c.Id, c => rankByPair[(c.Taxonomy, c.Tag)]),
            lines.ToDictionary(
                c => c.Id,
                c => new FinancialConceptAliases.ConceptRef(c.Taxonomy, c.Tag)
            ),
            totals
        );
        (facts, withheld) = bank.WithoutContradicted(facts, withheld);
        var today = Read(null);
        SecFiscalPeriod[] quarters = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
        // A contradicted quarter counts: the bank filed it, so its year still measures revenue though no fourth can be
        // worked out. A refused marker does not: no filing states that sum.
        var withheldYears = today
            .GroupBy(row => row.FiscalYear)
            .Where(year =>
                year.All(row => row.FiscalPeriod != SecFiscalPeriod.Q4)
                && year.FirstOrDefault(row => row.FiscalPeriod == SecFiscalPeriod.FullYear)
                    is { } annual
                && quarters.All(period =>
                    year.Any(row => row.FiscalPeriod == period)
                    || withheld.HasContradictedQuarter(annual, period, facts)
                )
            )
            .Select(year => year.First(row => row.FiscalPeriod == SecFiscalPeriod.FullYear))
            .ToList();
        return new Rows(
            today,
            firstFiled == null ? today : Read(firstFiled),
            facts
                .Where(f =>
                    f.FinancialConceptId == BankTopLine.ConceptId
                    && withheldYears.Exists(year =>
                        year.PeriodStart == f.PeriodStart
                        && year.PeriodEnd == f.PeriodEnd
                        && year.Unit == f.Unit
                    )
                )
                .ToList()
        );

        List<FinancialFact> Read(FirstFiledReleaseChecks checks) =>
            FlowFactRows
                .PickWithDerivedQuarters(
                    facts,
                    priority,
                    StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
                    totals,
                    revenue,
                    new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                    checks,
                    withheld
                )
                .Where(row => row.FinancialConceptId == BankTopLine.ConceptId)
                .ToList();
    }
}
