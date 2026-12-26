using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// One issuer's parts of a bank's top line over its whole history, for the readers of the revenue alias to
/// fold in (<see cref="BankTopLine"/>).
/// </summary>
public static class BankTopLineFacts
{
    public sealed record Components(
        List<FinancialFact> NetInterestIncome,
        List<FinancialFact> NoninterestIncome,
        List<FinancialFact> InterestExpense
    )
    {
        /// <summary>Whether the issuer states both parts of the sum, so that revenue can read it at all.</summary>
        public bool StatesBothParts => NetInterestIncome.Count > 0 && NoninterestIncome.Count > 0;

        /// <summary>Confirm a reported sum against the component filings behind the series.</summary>
        public FinancialFact Confirm(FinancialFact selected) =>
            selected?.FinancialConceptId != BankTopLine.ConceptId
                ? selected
                : FiledBankRevenue.Confirm(
                    selected,
                    NetInterestIncome.Concat(NoninterestIncome),
                    NetInterestIncome.FirstOrDefault()?.FinancialConceptId ?? Guid.Empty,
                    NoninterestIncome.FirstOrDefault()?.FinancialConceptId ?? Guid.Empty
                );

        /// <summary>
        /// The revenue series' own selection, shared by every reader of it: the fold, less the fee lines that cannot
        /// stand for a period, with the sums in a year that leaves empty. A year the filer totals on another basis
        /// keeps that one measure, so its quarters stay empty rather than show a sum the year does not add up to.
        /// </summary>
        public (
            List<FinancialFact> Facts,
            Dictionary<Guid, int> Priority,
            WithheldBankRevenue Withheld
        ) Read(
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyDictionary<Guid, int> revenuePriority,
            IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> conceptsById,
            RevenueTotals totals
        )
        {
            var (facts, priority) = Fold(revenue, revenuePriority, totals);
            var withheld = WithheldBankRevenue.Of(
                facts,
                priority,
                conceptsById,
                NetInterestIncome,
                NoninterestIncome
            );
            if (withheld != WithheldBankRevenue.None)
                facts = BankTopLine.FillEmptyYears(
                    withheld.Without(facts),
                    NetInterestIncome,
                    NoninterestIncome
                );
            return (facts, priority, withheld);
        }

        /// <summary>
        /// A history without the sums of a period whose newest filing a later component contradicts. Where the
        /// newest holds, the versions before it stay: a restated year is still read as first filed.
        /// </summary>
        public List<FinancialFact> WithoutContradicted(List<FinancialFact> facts)
        {
            var contradicted = facts
                .Where(f => f.FinancialConceptId == BankTopLine.ConceptId)
                .GroupBy(f => (f.EquityIssuerId, f.Unit, f.PeriodStart, f.PeriodEnd))
                .Where(period => period.All(sum => Confirm(sum) == null))
                .SelectMany(period => period)
                .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
            return contradicted.Count == 0 ? facts : facts.FindAll(f => !contradicted.Contains(f));
        }

        /// <summary><see cref="BankTopLine.Fold"/> over the revenue alias's facts of the same history.</summary>
        public (List<FinancialFact> Facts, Dictionary<Guid, int> Priority) Fold(
            IReadOnlyCollection<FinancialFact> revenue,
            IReadOnlyDictionary<Guid, int> revenuePriority,
            RevenueTotals totals
        ) =>
            BankTopLine.Fold(
                revenue,
                NetInterestIncome,
                NoninterestIncome,
                revenuePriority,
                InterestExpense,
                totals
            );
    }

    public static async Task<Components> Load(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        var pairs = Parts().SelectMany(part => part).ToHashSet();
        return await Load(
            financialFactRepository,
            await financialConceptRepository.Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            ),
            issuerId,
            cancellationToken
        );
    }

    /// <summary>The same parts for a caller that already read the concepts of its lines.</summary>
    /// <param name="concepts">Holds the concepts of the three parts; any other is left out.</param>
    public static async Task<Components> Load(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<ConceptKey> concepts,
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        var parts = Parts();
        var pairById = concepts
            .Where(c => parts.Any(part => part.Contains((c.Taxonomy, c.Tag))))
            .ToDictionary(c => c.Id, c => (c.Taxonomy, c.Tag));
        var facts =
            pairById.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerId(
                        issuerId,
                        concepts.Where(c => pairById.ContainsKey(c.Id)).ToList()
                    )
                    .ToListAsync(cancellationToken);
        return new Components(Of(parts[0]), Of(parts[1]), Of(parts[2]));

        List<FinancialFact> Of(HashSet<(FactTaxonomy, string)> part) =>
            facts.Where(f => part.Contains(pairById[f.FinancialConceptId])).ToList();
    }

    // In the order of Components.
    private static HashSet<(FactTaxonomy Taxonomy, string Tag)>[] Parts() =>
        [
            PairsOf(BankTopLine.NetInterestIncomeAlias),
            PairsOf(BankTopLine.NoninterestIncomeAlias),
            PairsOf(BankTopLine.InterestExpenseAlias),
        ];

    private static HashSet<(FactTaxonomy Taxonomy, string Tag)> PairsOf(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var refs)
            ? refs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet()
            : [];
}
