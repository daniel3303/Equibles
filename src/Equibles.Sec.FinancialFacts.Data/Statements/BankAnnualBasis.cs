using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A bank can start tagging revenue in the annual report alone. The total on that report can
/// identify the basis of its own year, even when the bank uses a different basis in other years.
/// </summary>
internal sealed class BankAnnualBasis(
    IReadOnlyCollection<FinancialFact> interest,
    IReadOnlyCollection<FinancialFact> other,
    IReadOnlyCollection<FinancialFact> expense
)
{
    private readonly ILookup<Column, FinancialFact> _interest = ByFiling(interest);
    private readonly ILookup<Column, FinancialFact> _other = ByFiling(other);
    private readonly ILookup<Column, FinancialFact> _expense = ByFiling(expense);

    private static ILookup<Column, FinancialFact> ByFiling(IEnumerable<FinancialFact> facts) =>
        facts.Where(FiledBankRevenue.IsFiled).ToLookup(f => new Column(f));

    private static decimal? Single(IEnumerable<FinancialFact> facts, FinancialFact basis) =>
        facts.All(f =>
            f.FiscalYear == basis.FiscalYear
            && f.FiscalPeriod == basis.FiscalPeriod
            && StatementQuarterDerivation.OneBasis(f, basis)
        ) && facts.Select(f => f.Value).Distinct().ToList() is [var value]
            ? value
            : null;

    private decimal? Sum(FinancialFact fact)
    {
        var column = new Column(fact);
        return Single(_interest[column], fact) + Single(_other[column], fact);
    }

    private bool BeforeInterest(FinancialFact fact, decimal sum) =>
        fact.Value > sum
        && _expense[new Column(fact)]
            .Any(f =>
                f.Value > 0m && FiledBankRevenue.SameWithinRounding(sum + f.Value, fact.Value)
            );

    // One filing rounds a total and its parts alike, so the finer part says how far the total can miss their sum: one
    // unit. Zeros at the end of the total say nothing: 50,000,000 is not 40,183,000 and 10,217,000 added up. A small
    // positive interest expense can itself fit within that allowance.
    private bool Matches(FinancialFact fact)
    {
        var column = new Column(fact);
        return Sum(fact) is { } sum
            && Math.Abs(sum - fact.Value)
                <= _interest[column]
                    .Concat(_other[column])
                    .Min(part => GrossProfitMistag.RoundingUnit(part.Value))
            && !BeforeInterest(fact, sum);
    }

    private static bool IsFiledInCurrency(FinancialFact fact) =>
        FiledBankRevenue.IsFiled(fact) && CurrencyUnits.IsCurrency(fact.Unit);

    private static bool IsAnnualReport(FinancialFact fact) =>
        IsFiledInCurrency(fact) && FinancialFactSourcePriority.IsAnnualPeriodicForm(fact.Form);

    /// <summary>Whether the annual report itself states this total before interest expense.</summary>
    public bool IsBeforeInterest(FinancialFact fact) =>
        IsAnnualReport(fact) && Sum(fact) is { } sum && BeforeInterest(fact, sum);

    internal bool IsReportedBeforeInterest(FinancialFact fact)
    {
        if (!IsFiledInCurrency(fact) || !new Column(fact).IsPeriodic || Sum(fact) is not { } sum)
            return false;

        var expenses = _expense[new Column(fact)];
        if (Single(expenses, fact) is > 0m and var expense)
            return fact.Value > sum
                && FiledBankRevenue.SameWithinRounding(sum + expense, fact.Value);

        return fact.FiscalPeriod == SecFiscalPeriod.FullYear
            && expenses.Any(part => part.FiscalYear != fact.FiscalYear)
            && Classify(fact) == BankRevenueBasis.BeforeInterest;
    }

    internal BankRevenueBasis? Classify(FinancialFact fact)
    {
        if (
            fact?.FiscalPeriod != SecFiscalPeriod.FullYear
            || !IsFiledInCurrency(fact)
            || !new Column(fact).IsYear
            || fact.FiledDate < fact.PeriodEnd
            || fact.WorkedOutFrom != null
        )
            return null;

        // The selected net sum can come from two lines cofiled on an earnings release.
        if (fact.FinancialConceptId == BankTopLine.ConceptId)
            return BankRevenueBasis.Net;

        if (!FinancialFactSourcePriority.IsAnnualPeriodicForm(fact.Form))
            return null;

        // A comparative can have been re-homed under the year it actually covers. Check the
        // selected filing's own stamp and exact column when matching its parts.
        var column = new Column(fact);
        if (
            fact.Unmodified(_ => false) is not { } filed
            || filed.Value != fact.Value
            || new Column(filed) != column
        )
            return null;

        var expenses = _expense[column];
        var documents = _interest[column]
            .Concat(_other[column])
            .Concat(expenses)
            .Append(filed)
            .Select(f => f.DocumentId)
            .OfType<Guid>()
            .Distinct()
            .Take(2)
            .Count();
        var expense = AnnualExpense(expenses, filed);
        if (documents > 1 || expenses.Any() && expense == null)
            return null;

        return Sum(filed) is { } net
            && expense is > 0m
            && filed.Value > net
            && FiledBankRevenue.SameWithinRounding(net + expense.Value, filed.Value)
                ? BankRevenueBasis.BeforeInterest
            : Matches(filed) ? BankRevenueBasis.Net
            : null;
    }

    private static decimal? AnnualExpense(IEnumerable<FinancialFact> expenses, FinancialFact filed)
    {
        if (Single(expenses, filed) is { } stamped)
            return stamped;

        // A recovery can hold a retagged expense at the filing's year while its other
        // annual figures move. It still proves the basis of this exact filing column.
        return
            filed.FiscalPeriod == SecFiscalPeriod.FullYear
            && expenses.All(fact =>
                fact.FiscalYear > 0
                && fact.FiscalPeriod == SecFiscalPeriod.FullYear
                && StatementQuarterDerivation.OneBasis(fact, filed)
            )
            && expenses.Select(fact => fact.Value).Distinct().ToList() is [var value]
            ? value
            : null;
    }

    /// <summary>
    /// Whether an annual report's total is the sum of its two lines, uncontested by any filing, so that the year's
    /// interim sums stand on its basis.
    /// </summary>
    /// <param name="totals">The totals filed under the year's own fiscal stamp.</param>
    /// <param name="sums">The sums filed under it.</param>
    /// <param name="underOtherYears">
    /// The totals filed under other fiscal stamps. They support nothing, but one for the same twelve months can
    /// restate them.
    /// </param>
    public bool Supports(
        FinancialFact annual,
        IEnumerable<FinancialFact> totals,
        IEnumerable<FinancialFact> sums,
        IEnumerable<FinancialFact> underOtherYears
    )
    {
        if (!IsAnnualReport(annual) || !Matches(annual))
            return false;

        var year = RevenuePeriod.Of(annual);
        // A later filing can change just one annual component. Its silence about the
        // other line cannot establish a new split, even if an older pair still adds up.
        bool Unchanged(ILookup<Column, FinancialFact> parts) =>
            Single(parts[new Column(annual)], annual) is { } value
            && parts
                .Where(p => p.Key.Period.IsSamePeriodAs(year))
                .All(p =>
                    p.Key.Period == year
                    && p.All(f => FiledBankRevenue.SameWithinRounding(f.Value, value))
                );

        // One currency is not one scale: a filing can state thousands as whole dollars. A part of the year far from its
        // share of the total is on another scale than the total, whichever of the two is wrong.
        bool OnTheYearsScale(FinancialFact f)
        {
            var share = Math.Abs(annual.Value) * RevenuePeriod.Of(f).Days / year.Days;
            var amount = Math.Abs(f.Value);
            return !FirstFiledFourthQuarter.BreaksScale(share, amount)
                && !FirstFiledFourthQuarter.BreaksScale(amount, share);
        }

        bool RepeatsTheYear(FinancialFact f) =>
            RevenuePeriod.Of(f) == year
            && FiledBankRevenue.SameWithinRounding(f.Value, annual.Value);

        bool IsPartOfTheYear(FinancialFact f) =>
            f.EquityIssuerId == year.IssuerId
            && f.Unit == year.Unit
            && f.PeriodStart >= year.Start
            && f.PeriodEnd <= year.End
            && RevenuePeriod.Of(f).Days < FiscalPeriodSpanDays.MinAnnual;

        bool Compatible(FinancialFact f) =>
            StatementQuarterDerivation.OneBasis(f, annual)
            && (RepeatsTheYear(f) || IsPartOfTheYear(f) && OnTheYearsScale(f));

        // Keep the annual sums as witnesses, too. FourthQuarterProof still has to find a
        // single concept at the exact displayed values on a compatible filing vintage.
        return Unchanged(_interest)
            && Unchanged(_other)
            && underOtherYears.All(f =>
                !RevenuePeriod.Of(f).IsSamePeriodAs(year)
                || FiledBankRevenue.SameWithinRounding(f.Value, annual.Value)
            )
            && totals.All(f => Compatible(f) && Matches(f))
            && sums.All(f =>
                FiledBankRevenue.IsFiled(f)
                && Compatible(f)
                && Sum(f) == f.Value
                && !sums.Any(other =>
                    RevenuePeriod.Of(other) != RevenuePeriod.Of(f)
                    && RevenuePeriod.Of(other).IsSamePeriodAs(RevenuePeriod.Of(f))
                )
            );
    }
}
