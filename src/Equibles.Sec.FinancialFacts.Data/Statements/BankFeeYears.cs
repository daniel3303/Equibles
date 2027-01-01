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

    /// <summary>
    /// The facts without the fees <see cref="Replace"/> leaves, one by one, that their own filing shows inside its
    /// noninterest income. That a fee is no total says nothing of the total, so its period stays empty unless a filing
    /// proves the sum whole (<see cref="BankSumProof.CompleteSums"/>): the bank's other years can stand on a basis
    /// nothing explains. A year that keeps a total of its own takes no sum, whatever tag the total is under.
    /// </summary>
    /// <param name="inside">The fees to leave out.</param>
    /// <param name="isTotal">Whether a figure's own filing proves it a total on another basis than the sum.</param>
    /// <param name="complete">The sums proven whole that the reading may show.</param>
    /// <param name="left">The fees whose dates stay empty.</param>
    public static List<FinancialFact> WithoutFeesInside(
        List<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> inside,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        Func<FinancialFact, bool> isTotal,
        IReadOnlyCollection<FinancialFact> complete,
        out List<FinancialFact> left
    )
    {
        var excluded = inside.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var kept = facts.FindAll(f => !excluded.Contains(f));
        bool IsFee(FinancialFact f) =>
            BankTopLine.IsFee(concepts.GetValueOrDefault(f.FinancialConceptId)) && !isTotal(f);
        var years = inside.Select(f => (f.EquityIssuerId, f.FiscalYear)).ToHashSet();
        years.ExceptWith(kept.Where(f => !IsFee(f)).Select(f => (f.EquityIssuerId, f.FiscalYear)));
        var sums = complete
            .Where(sum => years.Contains((sum.EquityIssuerId, sum.FiscalYear)))
            .ToList();
        var proven = sums.Select(RevenuePeriod.Of).ToHashSet();
        left = [.. inside.Where(f => !proven.Contains(RevenuePeriod.Of(f)))];
        // A fee another filing tags for the same dates, without the lines around it, does not outrank the proven total.
        return [.. kept.Where(f => !proven.Contains(RevenuePeriod.Of(f)) || !IsFee(f)), .. sums];
    }

    /// <summary>
    /// The versions of each sum proven whole that a reading may show for a fee. The current one takes them only while
    /// the newest is what the reports since still say: one that states a line of it at another amount, however near,
    /// leaves the sum unproven. The original one also takes the earlier reports of the very same two lines. The sum was
    /// on record from the first of them, as a reading of that day shows; what came later is only the proof that a tag is
    /// a fee.
    /// <para>
    /// A total another tag gives the same dates at another amount leaves the sum unproven too, under whatever fiscal year
    /// its filing stamps it. The original reading minds only one filed by the sum's own day.
    /// </para>
    /// <para>
    /// A report can date a quarter over another one. Of two that overlap, the one adjoining more of the quarters on record
    /// stands; where both adjoin as many under one label, neither does (<see cref="Overlapped"/>).
    /// </para>
    /// </summary>
    /// <param name="complete"><see cref="BankSumProof.CompleteSums"/>.</param>
    /// <param name="totals">The revenue the reading keeps that is no fee.</param>
    /// <param name="confirm">The sum as the newest reports state it, or null.</param>
    public static List<FinancialFact> StandingVersions(
        IReadOnlyCollection<FinancialFact> complete,
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome,
        Func<FinancialFact, FinancialFact> confirm,
        bool asOriginallyReported
    )
    {
        complete = [.. complete.Where(sum => !IsContested(sum))];
        if (complete.Count == 0)
            return [];
        var stated = BankTopLine.Sums(netInterestIncome, noninterestIncome);
        var overlapped = Overlapped(complete, stated);
        complete = [.. complete.Where(sum => !overlapped.Contains(RevenuePeriod.Of(sum)))];
        if (asOriginallyReported)
            return
            [
                .. complete,
                .. stated.Where(sum =>
                    new BankSumEvidence.Column(sum).IsPeriodic
                    && complete
                        .Where(whole => RevenuePeriod.Of(whole) == RevenuePeriod.Of(sum))
                        .ToList()
                        is { Count: > 0 } versions
                    && versions.TrueForAll(whole =>
                        whole.FiledDate > sum.FiledDate && StatesSameLines(whole, sum)
                    )
                ),
            ];
        return
        [
            .. complete
                .GroupBy(RevenuePeriod.Of)
                .Where(versions =>
                    versions
                        .OrderByDescending(sum => sum.FiledDate)
                        .ThenByDescending(sum => sum.AccessionNumber, StringComparer.Ordinal)
                        .First()
                        is var newest
                    && confirm(newest)?.Value == newest.Value
                    && Repeats(netInterestIncome, newest, newest.BankParts?.NetInterestIncome)
                    // The line above holds only where the sum carries its parts.
                    && Repeats(noninterestIncome, newest, newest.BankParts.NoninterestIncome)
                )
                .SelectMany(versions => versions),
        ];

        bool IsContested(FinancialFact sum) =>
            totals.Any(f =>
                f.FinancialConceptId != BankTopLine.ConceptId
                && RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(sum))
                && f.Value != sum.Value
                && (!asOriginallyReported || f.FiledDate <= sum.FiledDate)
            );

        static bool StatesSameLines(FinancialFact whole, FinancialFact sum) =>
            whole.BankParts is { } own
            && sum.BankParts is { } other
            && own.NetInterestIncome.Value == other.NetInterestIncome.Value
            && own.NoninterestIncome.Value == other.NoninterestIncome.Value;

        static bool Repeats(
            IReadOnlyCollection<FinancialFact> line,
            FinancialFact newest,
            FinancialFact part
        ) =>
            part != null
            && !line.Any(f =>
                FiledBankRevenue.IsFiled(f)
                && new BankSumEvidence.Column(f).IsPeriodic
                && f.FiledDate >= newest.FiledDate
                && RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(newest))
                && f.Value != part.Value
            );
    }

    // The quarters of sums proven whole that overlap a better placed one. First Savings' 10-K for 2018 dates the third
    // quarter of 2016 from May to July, over the fourth. Its other reports state April to June, which adjoins the quarters
    // before and after it.
    private static HashSet<RevenuePeriod> Overlapped(
        IReadOnlyCollection<FinancialFact> complete,
        IReadOnlyCollection<FinancialFact> stated
    )
    {
        var quarters = stated
            .Select(sum => new BankSumEvidence.Column(sum))
            .Where(column => column is { IsQuarter: true, IsPeriodic: true })
            .Select(column => column.Period)
            .ToHashSet();
        var labels = stated.ToLookup(RevenuePeriod.Of, sum => (sum.FiscalYear, sum.FiscalPeriod));
        return complete
            .Select(RevenuePeriod.Of)
            .Where(quarters.Contains)
            .Where(own =>
                quarters.Any(other =>
                    Overlap(own, other)
                    && (
                        Neighbours(other) > Neighbours(own)
                        || Neighbours(other) == Neighbours(own)
                            && labels[own].Intersect(labels[other]).Any()
                    )
                )
            )
            .ToHashSet();

        int Neighbours(RevenuePeriod quarter) =>
            (quarters.Any(before => Adjoin(before, quarter)) ? 1 : 0)
            + (quarters.Any(after => Adjoin(quarter, after)) ? 1 : 0);

        static bool Adjoin(RevenuePeriod before, RevenuePeriod after) =>
            (before.IssuerId, before.Unit) == (after.IssuerId, after.Unit)
            && Math.Abs(after.Start.DayNumber - before.End.DayNumber - 1) <= 1;

        // Reports can date adjoining quarters a day apart, which is no overlap.
        static bool Overlap(RevenuePeriod own, RevenuePeriod other) =>
            (own.IssuerId, own.Unit) == (other.IssuerId, other.Unit)
            && !own.IsSamePeriodAs(other)
            && own.Start.DayNumber < other.End.DayNumber
            && other.Start.DayNumber < own.End.DayNumber;
    }

    private static RevenueFiling Filing(FinancialFact fact)
    {
        RevenueFiling.TryOf(fact, out var filing);
        return filing;
    }
}
