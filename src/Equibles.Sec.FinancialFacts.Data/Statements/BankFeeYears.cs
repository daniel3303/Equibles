using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fiscal years a bank's series would show with a fee as its revenue: Webster's 10-K for 2018 tags 200.7 million
/// of contract revenue inside 282.6 million of noninterest income, beside 906.7 million of net interest income. Such a
/// year reads the bank sum (<see cref="BankTopLine"/>) in every period, as the fold gives a year without revenue.
/// </summary>
public static class BankFeeYears
{
    /// <summary>
    /// The folded facts with those years replaced. Every fee such a year shows has to be proven inside noninterest
    /// income and every total beside it has to be the sum, so the year keeps one measure. The years shown as a fee
    /// change together or not at all. A year with its own verified total keeps that line and
    /// can independently fill missing quarters on the same basis.
    /// </summary>
    public static List<FinancialFact> Replace(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> priority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        IReadOnlyCollection<FinancialFact> interestExpense
    )
    {
        var fees = new BankFeeLines(concepts, netInterestIncome, noninterestIncome);
        var filed = facts.FindAll(FiledBankRevenue.IsFiled);
        if (!filed.Exists(f => !IsBankSum(f)))
            return facts;
        var sums = BankTopLine.Sums(netInterestIncome, noninterestIncome);
        if (sums.Count == 0)
            return facts;

        var sumOf = sums.Where(FiledBankRevenue.IsFiled).ToLookup(Filing, f => f.Value);
        var expenseOf = interestExpense
            .Where(FiledBankRevenue.IsFiled)
            .ToLookup(Filing, f => f.Value);
        var basis = new BankAnnualBasis(netInterestIncome, noninterestIncome, interestExpense);
        var hasOtherBasis = filed.Exists(HasItsOwnBasis);
        var byYear = sums.ToLookup(f => f.FiscalYear);
        var reports = filed.ToLookup(f => f.FiscalYear);

        // Prove the fee against every candidate quarter before a reader applies its fiscal calendar.
        var years = FlowFactRows
            .Pick(facts, priority, false, null, yearsFromReports: false)
            .Where(FiledBankRevenue.IsFiled)
            .GroupBy(f => f.FiscalYear)
            .Where(year => byYear.Contains(year.Key) && !year.Any(IsBankSum))
            .Select(year =>
            {
                var annual = FinancialFactSeriesShaper.SelectAnnual(
                    facts.Where(f => f.FiscalYear == year.Key),
                    priority
                );
                var shownAsFee = annual.EquallyRanked.Any(fees.IsLine);
                // A verified annual can keep its own interims independently of the fee-only
                // years. An unrelated year's total cannot settle this year's basis.
                var supported =
                    annual.Winner is { } total
                    && !shownAsFee
                    && basis.Supports(
                        total,
                        reports[year.Key].Where(f => !fees.IsLine(f)),
                        byYear[year.Key],
                        // A later report stamps the year it restates into its own.
                        filed.Where(f => !fees.IsLine(f) && f.FiscalYear != year.Key)
                    );
                return (
                    FiscalYear: year.Key,
                    IsShownAsFee: shownAsFee,
                    IsProven: !annual.IsWithheld
                        && (
                            supported
                            || !hasOtherBasis
                                && (shownAsFee || annual.Winner == null)
                                && year.Any(fees.IsLine)
                        )
                        && year.All(row =>
                            fees.IsLine(row) ? fees.AreInside(filed, row) : IsSum(row)
                        )
                );
            })
            .ToList();
        var feeYearsChange = years.TrueForAll(year => year.IsProven || !year.IsShownAsFee);
        var replaced = years
            .Where(year => year.IsProven && (feeYearsChange || !year.IsShownAsFee))
            .Select(year => year.FiscalYear)
            .ToHashSet();
        return replaced.Count == 0
            ? facts
            :
            [
                .. facts.Where(f => !replaced.Contains(f.FiscalYear) || !fees.IsLine(f)),
                .. sums.Where(f => replaced.Contains(f.FiscalYear)),
            ];

        static bool IsBankSum(FinancialFact row) => row.FinancialConceptId == BankTopLine.ConceptId;

        bool IsSum(FinancialFact row) =>
            row.FinancialConceptId == BankTopLine.ConceptId
            || sumOf[Filing(row)].Any(sum => FiledBankRevenue.SameWithinRounding(sum, row.Value));

        // A year's total the same filing states apart from its sum. Revenue before interest expense is above the sum
        // by that expense: it is another basis for its own year and says nothing against the sum of another.
        bool HasItsOwnBasis(FinancialFact fact) =>
            !fees.IsLine(fact)
            && fact.FinancialConceptId != BankTopLine.ConceptId
            && Filing(fact).Days is >= FiscalPeriodSpanDays.MinAnnual
            && sumOf[Filing(fact)].Any()
            && !IsSum(fact)
            && !sumOf[Filing(fact)]
                .Any(sum =>
                    expenseOf[Filing(fact)]
                        .Any(expense =>
                            FiledBankRevenue.SameWithinRounding(sum + expense, fact.Value)
                        )
                );
    }

    private static RevenueFiling Filing(FinancialFact fact)
    {
        RevenueFiling.TryOf(fact, out var filing);
        return filing;
    }
}
