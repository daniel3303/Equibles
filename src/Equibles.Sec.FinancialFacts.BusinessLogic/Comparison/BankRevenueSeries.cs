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
    /// The issuer's bank-sum rows, one a fiscal period, as the fact series shows them: without the quarters as first
    /// filed, and with them.
    /// </summary>
    /// <param name="bank">The bank's parts; without both there is no sum and nothing is read.</param>
    /// <param name="concepts">The stored concepts of the caller's lines, those of the revenue alias among them.</param>
    /// <param name="totals">The issuer's proven revenue totals, as the fact series reads them.</param>
    /// <param name="firstFiled">As <see cref="DerivedFourthQuarter.Append"/> takes it; null gives the same rows twice.</param>
    public static async Task<(List<FinancialFact> Today, List<FinancialFact> WithFirstFiled)> Load(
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
            return ([], []);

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
        var today = Rows(null);
        return (today, firstFiled == null ? today : Rows(firstFiled));

        List<FinancialFact> Rows(FirstFiledReleaseChecks checks) =>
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
