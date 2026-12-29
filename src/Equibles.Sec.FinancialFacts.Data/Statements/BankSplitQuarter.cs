using Equibles.Sec.FinancialFacts.Data.Enums;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A quarter can tag noninterest income in the quarterly report and net interest income
/// only in a later annual report. The first column has to close on its own. The second
/// independently confirms that split and the earnings it produced. Neither report shows the
/// total by itself, so the quarter is known only from the day both are filed.
/// </summary>
internal static class BankSplitQuarter
{
    /// <summary>Each quarter by its own column, with the filing that completes its proof.</summary>
    public static IEnumerable<(Column Quarter, Column KnownFrom, decimal Total)> Prove(
        BankSumEvidence evidence
    ) =>
        evidence
            .Columns.Where(c => c.IsQuarter && c.IsPeriodic && evidence.States(c, Noninterest))
            .GroupBy(c => c.Period)
            .Where(versions =>
                CurrencyUnits.IsCurrency(versions.Key.Unit)
                && !versions.Any(c => evidence.States(c, NetInterest))
            )
            .Select(versions =>
                Prove(
                    evidence,
                    versions
                        .OrderByDescending(c => c.Filed)
                        .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
                        .ToList()
                )
            )
            .Where(proof => proof != null)
            .Select(proof => proof.Value);

    // One quarter by its filings, the newest first.
    private static (Column Quarter, Column KnownFrom, decimal Total)? Prove(
        BankSumEvidence evidence,
        List<Column> versions
    )
    {
        var own = versions[0];
        var nearby = evidence.Columns.Where(c => c.Period.IsSamePeriodAs(own.Period));
        if (
            TotalOf(evidence, own) is not { } total
            || Confirming(evidence, own, nearby) is not { Count: > 0 } confirming
            || IdentifyQuarter(evidence, versions) is not { } quarter
        )
            return null;
        // A later filing that repeats either half changes nothing about the day the two first met.
        var stating = versions.TakeWhile(c => TotalOf(evidence, c) == total).Last();
        var confirmed = confirming
            .OrderBy(c => c.Filed)
            .ThenBy(c => c.Accession, StringComparer.Ordinal)
            .First();
        var known = confirmed.Filed > stating.Filed ? confirmed : stating;
        // The label can be filed after the figures that prove the total.
        return (quarter, quarter.Filed > known.Filed ? quarter : known, total);
    }

    // Keep the first explicit quarter label for the exact span. A full-year label
    // on a quarter-shaped span cannot identify its fiscal period.
    internal static Column? IdentifyQuarter(BankSumEvidence evidence, List<Column> versions)
    {
        var labelled = versions.FindAll(c =>
            evidence
                .Facts(c, Tags)
                .Exists(f =>
                    f.FiscalYear > 0
                    && f.FiscalPeriod is >= SecFiscalPeriod.Q1 and <= SecFiscalPeriod.Q4
                )
        );
        if (labelled.Count == 0)
            return null;

        var first = labelled[^1];
        var firstDay = labelled.FindAll(c => c.Filed == first.Filed);
        var stamps = firstDay
            .SelectMany(c => evidence.Facts(c, Tags))
            .Select(f => (f.FiscalYear, f.FiscalPeriod))
            .Distinct()
            .ToList();
        if (
            stamps is not [var stamp]
            || stamp.FiscalYear <= 0
            || stamp.FiscalPeriod is < SecFiscalPeriod.Q1 or > SecFiscalPeriod.Q4
        )
            return null;

        // A later span in the same report can own the label even if it is a short
        // transition quarter. The dates alone cannot assign a label to the comparative.
        var reused = evidence.Columns.Any(c =>
            c.Period.Days is > 0 and <= FiscalPeriodSpanDays.MaxQuarter
            && c.Filed == first.Filed
            && c.Period.IssuerId == first.Period.IssuerId
            && c.Period.Unit == first.Period.Unit
            && c.Period.End > first.Period.End
            && !c.Period.IsSamePeriodAs(first.Period)
            && firstDay.Exists(earliest => earliest.Accession == c.Accession)
            && evidence.Facts(c, Tags).Exists(f => (f.FiscalYear, f.FiscalPeriod) == stamp)
        );
        return reused ? null : first;
    }

    // The total a column closes on by itself, although it tags no net interest income.
    private static decimal? TotalOf(BankSumEvidence evidence, Column own)
    {
        if (
            evidence.Amount(own, GrossInterest) is not { } gross
            || evidence.Amount(own, InterestExpense) is not { } expense
            || evidence.Amount(own, AfterProvision) is not { } after
            || evidence.Amount(own, Provision) is not { } provision
            || evidence.Amount(own, Noninterest) is not { } other
            || evidence.Amount(own, Costs) is not { } costs
            || evidence.Amount(own, Pretax) is not { } pretax
            || evidence.Amount(own, Earnings) is not { } earnings
            || evidence.Amount(own, Tax) is not { } tax
        )
            return null;

        var net = gross - expense;
        var total = net + other;
        if (
            total <= 0m
            || net != after + provision
            || total != pretax + costs + provision
            || pretax != earnings + tax
        )
            return null;
        return total;
    }

    // The columns that confirm the split; none where any column contradicts it.
    private static List<Column> Confirming(
        BankSumEvidence evidence,
        Column own,
        IEnumerable<Column> columns
    )
    {
        var gross = evidence.Amount(own, GrossInterest).Value;
        var expense = evidence.Amount(own, InterestExpense).Value;
        var after = evidence.Amount(own, AfterProvision).Value;
        var provision = evidence.Amount(own, Provision).Value;
        var other = evidence.Amount(own, Noninterest).Value;
        var costs = evidence.Amount(own, Costs).Value;
        var pretax = evidence.Amount(own, Pretax).Value;
        var earnings = evidence.Amount(own, Earnings).Value;
        var tax = evidence.Amount(own, Tax).Value;
        var net = gross - expense;
        // A shifted column can contradict the exact dates, never supply a missing line.
        var witness = evidence.Facts(own, Noninterest)[0];
        var confirming = new List<Column>();
        foreach (var column in columns)
        {
            bool Disagrees(decimal expected, params string[] tags) =>
                evidence.States(column, tags) && evidence.Amount(column, tags) != expected;

            if (
                evidence.GrossColumns.Contains(column)
                || evidence
                    .Facts(column, Tags)
                    .Exists(f => !StatementQuarterDerivation.OneBasis(f, witness))
                || Disagrees(net, NetInterest)
                || Disagrees(gross, GrossInterest)
                || Disagrees(expense, InterestExpense)
                || Disagrees(after, AfterProvision)
                || Disagrees(provision, Provision)
                || Disagrees(pretax, Pretax)
                || Disagrees(earnings, Earnings)
                || Disagrees(tax, Tax)
            )
                return [];

            if (evidence.States(column, NetInterest))
            {
                if (evidence.States(column, Noninterest))
                    return [];
                if (
                    column.IsPeriodic
                    && column.Period == own.Period
                    && column.Accession != own.Accession
                    && evidence.Amount(column, GrossInterest) == gross
                    && evidence.Amount(column, Provision) == provision
                    && evidence.Amount(column, Pretax) == pretax
                    && evidence.Amount(column, Earnings) == earnings
                )
                    confirming.Add(column);
            }

            // A comparative can round both other income and costs one unit differently.
            // Neither line may move alone, or change the exact income identity.
            if (
                (Disagrees(other, Noninterest) || Disagrees(costs, Costs))
                && !RoundsBothAlike(column)
            )
                return [];
        }
        return confirming;

        bool RoundsBothAlike(Column column) =>
            column.Period == own.Period
            && evidence.Amount(column, Noninterest) is { } revised
            && evidence.Amount(column, Costs) is { } spent
            && OneUnit(other, revised)
            && OneUnit(costs, spent)
            && revised - spent == other - costs;

        static bool OneUnit(decimal x, decimal y) =>
            Math.Abs(x - y)
            <= Math.Min(GrossProfitMistag.RoundingUnit(x), GrossProfitMistag.RoundingUnit(y));
    }
}
