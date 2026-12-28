using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A quarter can tag noninterest income in the quarterly report and net interest income
/// only in a later annual report. The first column has to close on its own. The second
/// independently confirms that split and the earnings it produced.
/// </summary>
internal static class BankSplitQuarter
{
    public static IEnumerable<(Column Column, decimal Total)> Prove(BankSumEvidence evidence)
    {
        var quarters = evidence.Columns.Where(c => c.IsQuarter).ToList();
        var candidates = quarters
            .Where(c => c.IsPeriodic && evidence.States(c, Noninterest))
            .GroupBy(c => c.Period);
        foreach (var group in candidates)
        {
            if (
                !CurrencyUnits.IsCurrency(group.Key.Unit)
                || group.Any(c => evidence.States(c, NetInterest))
            )
                continue;
            var own = group
                .OrderByDescending(c => c.Filed)
                .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
                .First();
            var nearby = evidence.Columns.Where(c => c.Period.IsSamePeriodAs(own.Period));
            if (Confirm(evidence, own, nearby) is { } total)
                yield return (own, total);
        }
    }

    private static decimal? Confirm(
        BankSumEvidence evidence,
        Column own,
        IEnumerable<Column> columns
    )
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

        // A shifted column can contradict the exact dates, never supply a missing line.
        var witness = evidence.Facts(own, Noninterest)[0];
        var confirmed = false;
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
                return null;

            if (evidence.States(column, NetInterest))
            {
                if (evidence.States(column, Noninterest))
                    return null;
                if (
                    column.IsPeriodic
                    && column.Period == own.Period
                    && column.Accession != own.Accession
                    && evidence.Amount(column, GrossInterest) == gross
                    && evidence.Amount(column, Provision) == provision
                    && evidence.Amount(column, Pretax) == pretax
                    && evidence.Amount(column, Earnings) == earnings
                )
                    confirmed = true;
            }

            // A comparative can round both other income and costs one unit differently.
            // Neither line may move alone, or change the exact income identity.
            if (Disagrees(other, Noninterest) || Disagrees(costs, Costs))
            {
                if (
                    column.Period != own.Period
                    || evidence.Amount(column, Noninterest) is not { } revised
                    || evidence.Amount(column, Costs) is not { } spent
                    || !OneUnit(other, revised)
                    || !OneUnit(costs, spent)
                    || revised - spent != other - costs
                )
                    return null;
            }
        }
        return confirmed ? total : null;

        static bool OneUnit(decimal x, decimal y) =>
            Math.Abs(x - y)
            <= Math.Min(GrossProfitMistag.RoundingUnit(x), GrossProfitMistag.RoundingUnit(y));
    }
}
