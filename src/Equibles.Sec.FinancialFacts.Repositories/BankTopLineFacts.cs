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
        /// The revenue series' own selection, shared by every reader of it: the fold, with the sums in the years that
        /// would show a fee (<see cref="BankFeeYears"/>), less the fee lines still left that cannot stand for a
        /// period. A year the filer totals on another basis keeps that one measure, so its quarters stay empty rather
        /// than show a sum the year does not add up to.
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
            var (folded, priority) = Fold(revenue, revenuePriority, totals);
            var facts = BankFeeYears.Replace(
                folded,
                priority,
                conceptsById,
                NetInterestIncome,
                NoninterestIncome,
                InterestExpense
            );
            var withheld = WithheldBankRevenue.Of(
                facts,
                priority,
                conceptsById,
                NetInterestIncome,
                NoninterestIncome
            );
            return (withheld.Without(facts), priority, withheld);
        }

        /// <summary>
        /// A history without the sums of a period whose newest filing a later component contradicts, each held back
        /// from derivation too: the figures around it still add up to the superseded amount. Where the newest holds,
        /// the versions before it stay: a restated year is still read as first filed.
        /// </summary>
        public (List<FinancialFact> Facts, WithheldBankRevenue Withheld) WithoutContradicted(
            List<FinancialFact> facts,
            WithheldBankRevenue withheld
        )
        {
            var contradicted = facts
                .Where(f => f.FinancialConceptId == BankTopLine.ConceptId)
                .GroupBy(f => (f.EquityIssuerId, f.Unit, f.PeriodStart, f.PeriodEnd))
                .Where(period => Confirm(period.First()) == null)
                .SelectMany(period => period)
                .ToList();
            if (contradicted.Count == 0)
                return (facts, withheld);
            withheld = withheld.And(contradicted);
            return (withheld.Without(facts), withheld);
        }

        /// <summary>
        /// The quarters a year's own total leaves empty in the series though one filing states the bank sum for
        /// them, which a statement of that quarter alone shows.
        /// </summary>
        /// <param name="rows">The series' rows, whose years are the totals.</param>
        public List<FinancialFact> OnAnotherBasis(
            WithheldBankRevenue withheld,
            List<FinancialFact> facts,
            IReadOnlyCollection<FinancialFact> rows
        )
        {
            var shown = rows.Select(row => (row.FiscalYear, row.FiscalPeriod)).ToHashSet();
            return withheld
                .Quarters(facts)
                .Where(quarter =>
                    quarter.FinancialConceptId != BankTopLine.ConceptId
                    && shown.Contains((quarter.FiscalYear, SecFiscalPeriod.FullYear))
                    && !shown.Contains((quarter.FiscalYear, quarter.FiscalPeriod))
                )
                .DistinctBy(quarter => (quarter.FiscalYear, quarter.FiscalPeriod))
                .Where(quarter =>
                {
                    var sum = quarter.Restamped(quarter.FiscalYear, quarter.FiscalPeriod);
                    sum.FinancialConceptId = BankTopLine.ConceptId;
                    return Confirm(sum) != null;
                })
                .ToList();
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
