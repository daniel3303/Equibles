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
        public bool AreABanks => NetInterestIncome.Count > 0 && NoninterestIncome.Count > 0;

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
        var netInterest = PairsOf(BankTopLine.NetInterestIncomeAlias);
        var noninterest = PairsOf(BankTopLine.NoninterestIncomeAlias);
        var interestExpense = PairsOf(BankTopLine.InterestExpenseAlias);
        var pairs = netInterest.Concat(noninterest).Concat(interestExpense).ToHashSet();
        // Resolve returns the taxonomy x tag cross product; narrow to the exact pairs.
        var pairById = (
            await financialConceptRepository.Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(c => pairs.Contains((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => (c.Taxonomy, c.Tag));
        var ids = pairById.Keys.ToList();
        var facts =
            ids.Count == 0
                ? []
                : await financialFactRepository
                    .GetConsolidatedByIssuerId(issuerId)
                    .Where(f => ids.Contains(f.FinancialConceptId))
                    .ToListAsync(cancellationToken);
        return new Components(Of(netInterest), Of(noninterest), Of(interestExpense));

        List<FinancialFact> Of(HashSet<(FactTaxonomy, string)> part) =>
            facts.Where(f => part.Contains(pairById[f.FinancialConceptId])).ToList();
    }

    private static HashSet<(FactTaxonomy Taxonomy, string Tag)> PairsOf(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var refs)
            ? refs.Select(r => (r.Taxonomy, r.Tag)).ToHashSet()
            : [];
}
