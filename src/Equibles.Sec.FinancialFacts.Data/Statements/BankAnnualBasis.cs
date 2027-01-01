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
        if (!IsFiledYear(fact))
            return null;

        // The selected net sum can come from two lines cofiled on an earnings release.
        if (fact.FinancialConceptId == BankTopLine.ConceptId)
            return BankRevenueBasis.Net;

        if (FiledTotal(fact) is not { } filed)
            return null;

        var expenses = _expense[new Column(filed)];
        var expense = AnnualExpense(expenses, filed);
        if (!IsOneDocument(filed) || expenses.Any() && expense == null)
            return null;

        // The comparative fallback calls Classify, so use the proved annual expense directly.
        return Sum(filed) is { } net
            && expense is > 0m
            && filed.Value > net
            && FiledBankRevenue.SameWithinRounding(net + expense.Value, filed.Value)
                ? BankRevenueBasis.BeforeInterest
            : Matches(filed) ? BankRevenueBasis.Net
            : null;
    }

    private static bool IsFiledYear(FinancialFact fact) =>
        fact?.FiscalPeriod == SecFiscalPeriod.FullYear
        && IsFiledInCurrency(fact)
        && new Column(fact).IsYear
        && fact.FiledDate >= fact.PeriodEnd
        && fact.WorkedOutFrom == null;

    /// <summary>
    /// The tagged total as its annual report files it, or null where the row is no such total. A comparative can have
    /// been re-homed under the year it actually covers, so the parts are matched against the filing's own stamp.
    /// </summary>
    internal static FinancialFact FiledTotal(FinancialFact fact) =>
        IsFiledYear(fact)
        && fact.FinancialConceptId != BankTopLine.ConceptId
        && FinancialFactSourcePriority.IsAnnualPeriodicForm(fact.Form)
        && fact.Unmodified(_ => false) is { } filed
        && filed.Value == fact.Value
        && new Column(filed) == new Column(fact)
            ? filed
            : null;

    private bool StatesOneSplit(FinancialFact filed)
    {
        var expenses = _expense[new Column(filed)];
        return IsOneDocument(filed) && (!expenses.Any() || Single(expenses, filed) != null);
    }

    private bool IsOneDocument(FinancialFact filed)
    {
        var column = new Column(filed);
        return IsOneDocument([filed, .. _interest[column], .. _other[column], .. _expense[column]]);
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

    private static bool IsOneDocument(IEnumerable<FinancialFact> facts) =>
        facts.Select(f => f.DocumentId).OfType<Guid>().Distinct().Take(2).Count() <= 1;

    /// <summary>
    /// Whether the total's own lines add up to it as this measure, to the unit. <see cref="Classify"/> also reads a total
    /// within a rounding it infers from trailing zeros: 1,590,000 beside 1,200,000 and 400,000 reads as net. That says
    /// nothing of any other filing.
    /// </summary>
    internal bool Proves(FinancialFact filed, BankRevenueBasis basis) =>
        Sum(filed) is { } sum
        && StatesOneSplit(filed)
        && (
            basis == BankRevenueBasis.Net
                ? sum == filed.Value
                : Single(_expense[new Column(filed)], filed) is > 0m and var expense
                    && sum + expense == filed.Value
        );

    /// <summary>
    /// The measures the total is by the precision its report states: it may miss the lines of a measure by half a unit of
    /// its own and half a unit of each of them. A total and three lines in thousands can be two thousand apart. An amount
    /// without a stated precision, among those that take part, leaves only exact equality. Both where the filed interest
    /// expense is zero, and none where the total fits neither or cannot be told from either, or where another line of the
    /// report says otherwise.
    /// </summary>
    /// <param name="named">The totals filed under a tag that names net revenue.</param>
    /// <param name="interestIncome">The lines of interest income before interest expense.</param>
    internal IReadOnlyList<BankRevenueBasis> WithinStatedPrecision(
        FinancialFact filed,
        ILookup<Column, FinancialFact> named,
        ILookup<Column, FinancialFact> interestIncome
    )
    {
        var column = new Column(filed);
        return
            StatesOneSplit(filed)
            && IsOneDocument([
                filed,
                .. _interest[column],
                .. _other[column],
                .. _expense[column],
                .. named[column],
                .. interestIncome[column],
            ])
            && IsOneAmountOrNone(named)
            && IsOneAmountOrNone(interestIncome)
            ? Read(filed, named, interestIncome).Measures()
            : [];

        bool IsOneAmountOrNone(ILookup<Column, FinancialFact> lines) =>
            !lines[column].Any() || Single(lines[column], filed) != null;
    }

    private StatedLines Read(
        FinancialFact filed,
        ILookup<Column, FinancialFact> named,
        ILookup<Column, FinancialFact> interestIncome
    )
    {
        var column = new Column(filed);
        return new(
            BankLineReading.Of(filed),
            Line(_interest),
            Line(_other),
            Line(_expense),
            Line(named),
            Line(interestIncome)
        );

        // One precision a line: the finest stated, and none where a copy of it states none or was worked out.
        BankLineReading Line(ILookup<Column, FinancialFact> lines) =>
            Single(lines[column], filed) == null
                ? null
                : BankLineReading.Finest([.. lines[column]]);
    }

    /// <summary>A total with the lines its own report states around it, each with its stated precision, or null.</summary>
    private sealed record StatedLines(
        BankLineReading Total,
        BankLineReading Interest,
        BankLineReading Other,
        BankLineReading Expense,
        BankLineReading Named,
        BankLineReading Income
    )
    {
        private BankLineReading Net => Interest?.Plus(Other);

        private BankLineReading BeforeInterest => Net?.Plus(Expense);

        private bool FitsNet => Total.IsWithinPrecisionOf(Net);

        private bool FitsBeforeInterest => Total.IsWithinPrecisionOf(BeforeInterest);

        private bool HasNoExpense => Expense is { Value: 0m };

        /// <summary>Whether an interest expense too small to see beside the rounding leaves both measures open.</summary>
        public bool IsAmbiguous => FitsNet && FitsBeforeInterest && !HasNoExpense;

        public bool IsExact => Total.Value == Net?.Value || Total.Value == BeforeInterest?.Value;

        public IReadOnlyList<BankRevenueBasis> Measures()
        {
            var isNet = FitsNet && AgreesOnNet();
            var isBeforeInterest = FitsBeforeInterest && AgreesOnBeforeInterest();
            if (IsAmbiguous || !isNet && !isBeforeInterest)
                return [];
            if (HasNoExpense)
                return [BankRevenueBasis.Net, BankRevenueBasis.BeforeInterest];
            return isNet ? [BankRevenueBasis.Net] : [BankRevenueBasis.BeforeInterest];
        }

        private bool AgreesOnNet() =>
            LinesAgree() && Allows(Named) && Allows(Income?.Less(Expense)?.Plus(Other));

        private bool AgreesOnBeforeInterest() =>
            LinesAgree() && Allows(Named?.Plus(Expense)) && Allows(Income?.Plus(Other));

        // Another way to the same measure has to lead to the same total.
        private bool Allows(BankLineReading route) =>
            route == null || Total.IsWithinPrecisionOf(route);

        private bool LinesAgree() =>
            (Named == null || Named.IsWithinPrecisionOf(Net))
            && (
                Income == null
                || Expense == null
                || Income.IsWithinPrecisionOf(Interest?.Plus(Expense))
            );
    }

    /// <summary>
    /// Whether the total's own report also states revenue net of interest expense under a tag that names it, and the
    /// interest expense between the two, to the unit. That proves the total to be before the expense without either line
    /// of the sum: Raymond James' 9,910 million for 2021 stand beside 9,760 million net of 150 million, and its report
    /// tags no noninterest income.
    /// </summary>
    /// <param name="named">The totals filed under a tag that names net revenue.</param>
    internal bool IsAboveNamedNet(FinancialFact filed, ILookup<Column, FinancialFact> named)
    {
        var column = new Column(filed);
        return named[column].Any()
            && Single(named[column], filed) is { } net
            && Single(_expense[column], filed) is > 0m and var expense
            && net + expense == filed.Value
            && IsOneDocument([filed, .. named[column], .. _expense[column]]);
    }

    /// <summary>
    /// Whether the total is, to the unit, its own report's interest line after the loan-loss provision plus its
    /// noninterest income, as First Horizon's totals are until 2019.
    /// </summary>
    /// <param name="after">The interest lines after the provision.</param>
    internal bool IsAfterProvision(FinancialFact annual, ILookup<Column, FinancialFact> after)
    {
        var column = new Column(annual);
        // The bank sum can carry the year of another report's stamp, so only its amounts are compared.
        var filed =
            annual.FinancialConceptId == BankTopLine.ConceptId
                ? after[column].FirstOrDefault()
                : FiledTotal(annual);
        return filed != null
            && IsFiledYear(annual)
            && Single(after[column], filed) + Single(_other[column], filed) == annual.Value
            && IsOneDocument([filed, .. after[column], .. _other[column]]);
    }

    /// <summary>
    /// Whether the report's interest line is one amount before and after the loan-loss provision, so that the net total
    /// equals one after it. That is no proof that there was no provision (<see cref="StatesNoProvision"/>).
    /// </summary>
    internal bool HasEqualInterestLines(FinancialFact annual, ILookup<Column, FinancialFact> after)
    {
        var column = new Column(annual);
        return _interest[column].Any()
            && after[column].Any()
            && after[column].Concat(_interest[column]).Select(f => f.Value).Distinct().Count() == 1;
    }

    /// <summary>
    /// Whether the report files the year's loan-loss provision, and at zero under every tag it files one. A report without
    /// a provision line says nothing of it.
    /// </summary>
    /// <param name="provisions">The provisions themselves.</param>
    internal static bool StatesNoProvision(
        FinancialFact annual,
        ILookup<Column, FinancialFact> after,
        ILookup<Column, FinancialFact> provisions
    )
    {
        var column = new Column(annual);
        return after[column].FirstOrDefault() is { } line
            && Single(provisions[column], line) == 0m
            && IsOneDocument([line, .. provisions[column]]);
    }

    /// <summary>
    /// Whether the report states the year's interest expense at zero, so that revenue before it and after it are one
    /// amount. The total has to be that amount: the sum itself, or what the two lines or the named net total make.
    /// </summary>
    internal bool HasNoInterestExpense(FinancialFact annual, ILookup<Column, FinancialFact> named)
    {
        var column = new Column(annual);
        if (!_expense[column].Any() || _expense[column].Any(f => f.Value != 0m))
            return false;
        if (annual.FinancialConceptId == BankTopLine.ConceptId)
            return true;
        return FiledTotal(annual) is { } filed
            && (Sum(filed) == filed.Value || Single(named[column], filed) == filed.Value);
    }

    /// <summary>
    /// Whether the total's own column states both lines and the interest expense, one amount each, and they add up to
    /// neither measure. Only what <see cref="WithinStatedPrecision"/> accepts explains a difference, so no gap that it
    /// refuses passes here. A total it cannot tell apart is no contradiction.
    /// </summary>
    internal bool Contradicts(
        FinancialFact filed,
        ILookup<Column, FinancialFact> named,
        ILookup<Column, FinancialFact> interestIncome
    )
    {
        if (!StatesOneSplit(filed))
            return false;
        var lines = Read(filed, named, interestIncome);
        if (lines is { Interest: null } or { Other: null } or { Expense: null })
            return false;
        return !lines.IsExact
            && !lines.IsAmbiguous
            && WithinStatedPrecision(filed, named, interestIncome).Count == 0;
    }

    /// <summary>
    /// Whether the total's own column leaves out a line that would say which measure it is. A line stated twice is a
    /// conflict, not a line left out.
    /// </summary>
    internal bool LacksOperands(FinancialFact filed)
    {
        var column = new Column(filed);
        ILookup<Column, FinancialFact>[] lines = [_interest, _other, _expense];
        return lines.Any(line => !line[column].Any())
            && lines.All(line => !line[column].Any() || Single(line[column], filed) != null)
            && StatesOneSplit(filed);
    }

    /// <summary>
    /// Whether every periodic report since the witness's, its own day included, states the witness's lines at exactly
    /// its amounts wherever it states them for the same twelve months.
    /// </summary>
    internal bool KeepsLines(FinancialFact witness)
    {
        var column = new Column(witness);
        ILookup<Column, FinancialFact>[] lines = [_interest, _other, _expense];
        return lines.All(line =>
            line.Where(c =>
                    c.Key.IsPeriodic
                    && c.Key.Filed >= column.Filed
                    && c.Key.Period.IsSamePeriodAs(column.Period)
                )
                .SelectMany(c => c)
                .Select(f => f.Value)
                .Distinct()
                .Take(2)
                .Count() <= 1
        );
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
