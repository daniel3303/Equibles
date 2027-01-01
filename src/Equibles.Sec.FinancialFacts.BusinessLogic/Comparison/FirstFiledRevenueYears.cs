using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

/// <summary>
/// The fiscal years whose fourth quarter of revenue some reader would show, or label, as first filed, found with
/// the readers' own steps, so that each can be looked up in the company's releases.
/// </summary>
public static class FirstFiledRevenueYears
{
    /// <summary>
    /// The years' last days, each with the unit it is filed in (null for two of them). The series reads the line over
    /// the whole history and the statement reads each tag by itself off one fiscal stamp, with the totals a filing
    /// proves alone, with every proven total or with none, so all of these are asked.
    /// </summary>
    /// <param name="yearsFromReports">As <see cref="FlowFactRows.Pick"/> takes it.</param>
    public static async Task<List<(DateOnly PeriodEnd, string Currency)>> Load(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        bool yearsFromReports,
        CancellationToken cancellationToken = default
    )
    {
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var line = new StatementLine(BankTopLine.RevenueAlias, null, refs);
        var (ownPriority, conceptsById) = await new FinancialConceptResolver(
            financialFactRepository,
            financialConceptRepository
        ).ResolveConcepts(refs);
        var revenueIds = ownPriority.Keys.ToList();
        var revenue = await financialFactRepository
            .GetConsolidatedByIssuerId(issuerId)
            .AsNoTracking()
            .Where(f => revenueIds.Contains(f.FinancialConceptId))
            .ToListAsync(cancellationToken);
        var bank = await BankTopLineFacts.Load(
            financialFactRepository,
            financialConceptRepository,
            issuerId,
            cancellationToken
        );
        var filed = await RevenueTotalFacts.LoadAlias(
            null,
            financialFactRepository,
            financialConceptRepository,
            [issuerId],
            cancellationToken,
            revenue
        );
        var totals = await RevenueTotalFacts.LoadComparable(
            new RevenueTotalsOptIn(),
            financialFactRepository,
            financialConceptRepository,
            [issuerId],
            cancellationToken
        );

        var ends = new SortedSet<(DateOnly PeriodEnd, string Currency)>();
        foreach (var reading in new[] { ComparableRevenueTotals.None, filed, totals }.Distinct())
        {
            var (facts, priority, withheld) = bank.Read(
                revenue,
                ownPriority,
                conceptsById,
                reading
            );
            (facts, withheld) = bank.WithoutContradicted(facts, withheld);
            facts = bank.WithConfirmedYears(facts, priority, withheld);
            var series = FlowFactRows.PickWithDerivedQuarters(
                facts,
                priority,
                StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
                reading,
                revenue,
                new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
                FirstFiledReleaseChecks.ToLookUp,
                yearsFromReports: yearsFromReports,
                withheld: withheld
            );
            Add(series);
            // The series also labels the quarter of a year whose later report states it under another tag.
            var replaced = await LaterReportRevenueFacts.Replace(
                financialFactRepository,
                financialFactRepository.GetReportedStatements(),
                series,
                [.. priority.Keys],
                conceptsById,
                cancellationToken
            );
            Add(
                LaterReportRevenue.MarkFirstFiledQuarters(
                    replaced,
                    [.. replaced.Except(series)],
                    facts,
                    FirstFiledReleaseChecks.ToLookUp
                )
            );
            var stamped = Stamped(reading.Read(revenue));
            var removed = Stamped(reading.RemovedFrom(revenue));
            foreach (var fiscalYear in stamped)
                Add(StatementQuarters(fiscalYear.Key, stamped, removed, reading));
        }
        return
        [
            .. ends.GroupBy(year => year.PeriodEnd)
                .Select(year =>
                    (year.Key, year.Count() == 1 ? year.First().Currency : (string)null)
                ),
        ];

        void Add(IEnumerable<FinancialFact> rows) =>
            ends.UnionWith(
                rows.Where(row => row.AsFirstFiled).Select(row => (row.PeriodEnd, row.Unit))
            );

        static ILookup<int, FinancialFact> Stamped(IEnumerable<FinancialFact> flows) =>
            flows
                .Where(f =>
                    f.PeriodType == FactPeriodType.Duration
                    && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                        is >= 0
                            and <= StatementLineFacts.MaxSupportedDurationDays
                )
                .ToLookup(f => f.FiscalYear);

        List<FinancialFact> StatementQuarters(
            int fiscalYear,
            ILookup<int, FinancialFact> stamped,
            ILookup<int, FinancialFact> removed,
            ComparableRevenueTotals reading
        )
        {
            var asked = revenueIds.ToHashSet();
            var idByKey = conceptsById.ToDictionary(
                concept => (concept.Value.Taxonomy, concept.Value.Tag),
                concept => concept.Key
            );
            var nonNegative = StatementQuarterDerivation.GetNonNegativeConceptIds([line], idByKey);
            List<FinancialFact> own = [.. stamped[fiscalYear]];
            return StatementFourthQuarter.Append(
                StatementQuarterDerivation.AppendDerived(own, nonNegative),
                own,
                [.. stamped[fiscalYear - 1]],
                [line],
                idByKey,
                nonNegative,
                fiscalYear,
                asked,
                FirstFiledReleaseChecks.ToLookUp,
                [.. stamped[fiscalYear + 1]],
                removed: [.. removed[fiscalYear], .. removed[fiscalYear - 1]],
                revenueTotals: reading,
                laterVersions: [.. stamped[fiscalYear + 1], .. stamped[fiscalYear + 2]]
            );
        }
    }
}
