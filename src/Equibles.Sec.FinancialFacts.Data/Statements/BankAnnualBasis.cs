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

    // A small positive interest expense can itself fit within the rounding allowance.
    private bool Matches(FinancialFact fact) =>
        Sum(fact) is { } sum
        && FiledBankRevenue.SameWithinRounding(sum, fact.Value)
        && !BeforeInterest(fact, sum);

    private static bool IsAnnualReport(FinancialFact fact) =>
        FiledBankRevenue.IsFiled(fact)
        && FinancialFactSourcePriority.IsAnnualPeriodicForm(fact.Form)
        && CurrencyUnits.IsCurrency(fact.Unit);

    /// <summary>Whether the annual report itself states this total before interest expense.</summary>
    public bool IsBeforeInterest(FinancialFact fact) =>
        IsAnnualReport(fact) && Sum(fact) is { } sum && BeforeInterest(fact, sum);

    public bool Supports(
        FinancialFact annual,
        IEnumerable<FinancialFact> totals,
        IEnumerable<FinancialFact> sums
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

        bool Compatible(FinancialFact f) =>
            f.EquityIssuerId == year.IssuerId
            && f.Unit == year.Unit
            && StatementQuarterDerivation.OneBasis(f, annual)
            && f.PeriodStart >= year.Start
            && f.PeriodEnd <= year.End
            && (
                RevenuePeriod.Of(f).Days < FiscalPeriodSpanDays.MinAnnual
                || RevenuePeriod.Of(f) == year
                    && FiledBankRevenue.SameWithinRounding(f.Value, annual.Value)
            );

        // Keep the annual sums as witnesses, too. FourthQuarterProof still has to find a
        // single concept at the exact displayed values on a compatible filing vintage.
        return Unchanged(_interest)
            && Unchanged(_other)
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
