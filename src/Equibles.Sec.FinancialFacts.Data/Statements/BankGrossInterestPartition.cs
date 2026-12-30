using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.FiscalPeriods;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>A year's exact quarterly partition that reconciles to gross interest under the net tag.</summary>
internal sealed record BankGrossInterestPartition(
    Column Year,
    Column[] Quarters,
    BankGrossInterestPartition.InterestAmounts Annual
)
{
    internal readonly record struct InterestAmounts(decimal Net, decimal Expense, decimal Gross);

    internal sealed record QuarterCalculation(decimal Net, IReadOnlyList<FinancialFact> Sources);

    internal int FiscalYear =>
        ReportedFiscalPeriodResolver
            .Resolve(Year.Period.Start, Year.Period.End, Year.Period.End.Month, Year.Period.End.Day)
            ?.Year
        ?? Year.Period.End.Year;

    internal SecFiscalPeriod QuarterLabel(Column column) =>
        SecFiscalPeriod.Q1 + Array.IndexOf(Quarters, column);

    internal static Dictionary<Column, BankGrossInterestPartition> Find(
        BankSumEvidence evidence,
        IReadOnlyDictionary<Column, ProvenGrossColumn> proven
    )
    {
        var annualFilings = evidence
            .Columns.Where(c =>
                IsAnnual(c) && c.Period.End <= c.Filed && CurrencyUnits.IsCurrency(c.Period.Unit)
            )
            .GroupBy(c => (c.Accession, c.Filed, c.Form, c.Period.IssuerId, c.Period.Unit));

        var blocks = new List<BankGrossInterestPartition>();
        foreach (var filing in annualFilings)
        {
            var quarters = filing.Where(c => c.IsQuarter).ToLookup(c => c.Period.Start);
            foreach (var year in filing.Where(c => c.IsYear))
            {
                if (
                    proven.ContainsKey(year)
                    || DocumentOf(evidence, year) is not { } document
                    || ReportedAmounts(evidence, year) is not { } annual
                )
                    continue;

                var partitions = Partition(year.Period.Start, 4).Take(2).ToList();
                if (partitions is not [var partition])
                    continue;

                var amounts = partition.Select(c => TaggedQuarter(evidence, c)).ToList();
                if (
                    amounts.Any(a => a == null)
                    || amounts.Sum(a => a.Value.Gross) != annual.Gross
                    || amounts.Sum(a => a.Value.Gross) == annual.Net
                    || amounts.Sum(a => a.Value.Expense) != annual.Expense
                )
                    continue;
                blocks.Add(new(year, partition, annual));

                IEnumerable<Column[]> Partition(DateOnly start, int remaining)
                {
                    foreach (var quarter in quarters[start])
                    {
                        if (
                            quarter.Period.End > year.Period.End
                            || DocumentOf(evidence, quarter) != document
                        )
                            continue;
                        if (remaining == 1)
                        {
                            if (quarter.Period.End == year.Period.End)
                                yield return [quarter];
                        }
                        else if (quarter.Period.End < year.Period.End)
                        {
                            foreach (
                                var tail in Partition(quarter.Period.End.AddDays(1), remaining - 1)
                            )
                                yield return [quarter, .. tail];
                        }
                    }
                }
            }
        }

        // Two plausible year anchors sharing a quarter cannot identify its position in either block.
        var useCount = blocks.SelectMany(b => b.Quarters).ToLookup(c => c);
        return blocks
            .Where(block => block.Quarters.All(c => useCount[c].Count() == 1))
            .SelectMany(block => block.Quarters.Select(c => (Column: c, Block: block)))
            .ToDictionary(item => item.Column, item => item.Block);
    }

    internal static bool IsAnnual(Column column) =>
        column.Form == DocumentType.TenK || column.Form == DocumentType.TenKa;

    internal static Guid? DocumentOf(BankSumEvidence evidence, Column column) =>
        evidence
            .Facts(column, NetInterestEvidenceTags)
            .Select(f => f.DocumentId)
            .Distinct()
            .ToList()
            is [Guid document]
        && document != Guid.Empty
            ? document
            : null;

    internal static InterestAmounts? ReportedAmounts(BankSumEvidence evidence, Column column) =>
        evidence.RawNetInterestAmount(column) is { } net
        && evidence.Amount(column, InterestExpense) is (> 0m and var expense)
        && evidence.Amount(column, GrossInterest) == net + expense
        && AgreesWithIndependentNet(evidence, column, net)
            ? new(net, expense, net + expense)
            : null;

    internal static InterestAmounts? TaggedQuarter(BankSumEvidence evidence, Column column) =>
        evidence.RawNetInterestAmount(column) is { } gross
        && evidence.Amount(column, InterestExpense) is (> 0m and var expense)
        && (
            !evidence.States(column, GrossInterest)
            || evidence.Amount(column, GrossInterest) == gross
        )
        && AgreesWithIndependentNet(evidence, column, gross - expense)
            ? new(gross - expense, expense, gross)
            : null;

    internal List<Column> DirectQuarters(
        BankSumEvidence evidence,
        ILookup<RevenuePeriod, Column> versions,
        Column quarter,
        InterestAmounts expected
    ) =>
        Direct(
            evidence,
            versions[quarter.Period],
            expected,
            quarter == Quarters[3]
                ? c => c.IsPeriodic
                : c => FinancialFactSourcePriority.IsInterimPeriodicForm(c.Form)
        );

    internal QuarterCalculation CalculateFourthQuarter(
        BankSumEvidence evidence,
        ILookup<RevenuePeriod, Column> versions,
        InterestAmounts fourth,
        Func<Column, bool> matchesForm
    )
    {
        // A filing can contradict one line of the calculation even when it cannot supply a replacement.
        var fourthPeriod = Quarters[3].Period;
        if (
            evidence.Columns.Any(c =>
                c.Period.IsSamePeriodAs(fourthPeriod)
                && matchesForm(c)
                && c.Filed >= c.Period.End
                && !evidence.GrossColumns.Contains(c)
                && Contradicts(evidence, c, fourth)
            )
        )
            return null;

        var firstThree = new List<Column>();
        foreach (var quarter in Quarters[..3])
        {
            if (
                TaggedQuarter(evidence, quarter) is not { } expected
                || DirectQuarters(evidence, versions, quarter, expected) is not [var witness, ..]
            )
                return null;
            firstThree.Add(witness);
        }

        var total = new InterestAmounts(
            Annual.Net - fourth.Net,
            Annual.Expense - fourth.Expense,
            Annual.Gross - fourth.Gross
        );
        var nineMonthSpan = Year.Period with { End = Quarters[2].Period.End };
        if (
            Direct(evidence, versions[Year.Period], Annual, IsAnnual, requireAmounts: false)
                is not [.., var annual]
            || Direct(
                evidence,
                versions[nineMonthSpan],
                total,
                c => FinancialFactSourcePriority.IsInterimPeriodicForm(c.Form),
                requireAmounts: false
            )
                is not [var nineMonths, ..]
        )
            return null;

        return new(
            evidence.RawNetInterestAmount(annual).Value
                - evidence.RawNetInterestAmount(nineMonths).Value,
            [
                .. new[] { annual, nineMonths, Year }
                    .Concat(Quarters)
                    .Concat(firstThree)
                    .Distinct()
                    .SelectMany(c =>
                        evidence
                            .RawNetInterest[c]
                            .Concat(evidence.Facts(c, InterestExpense, GrossInterest))
                    )
                    .Distinct(),
            ]
        );
    }

    private List<Column> Direct(
        BankSumEvidence evidence,
        IEnumerable<Column> versions,
        InterestAmounts expected,
        Func<Column, bool> eligibleForm,
        bool requireAmounts = true
    )
    {
        var periodic = versions.Where(c => c.IsPeriodic && c.Filed >= c.Period.End).ToList();
        return periodic
            .Where(c =>
                c.Filed <= Year.Filed
                && eligibleForm(c)
                && !evidence.GrossColumns.Contains(c)
                && DocumentOf(evidence, c) != null
                && (!requireAmounts || ReportedAmounts(evidence, c) == expected)
                && !periodic.Exists(other =>
                    other.Rank <= c.Rank
                    && other.Filed >= c.Filed
                    && Contradicts(evidence, other, expected)
                )
            )
            .OrderByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ToList();
    }

    private static bool Contradicts(
        BankSumEvidence evidence,
        Column column,
        InterestAmounts expected
    )
    {
        if (evidence.ProvenGross.TryGetValue(column, out var proof))
            return proof.ReconciledNet != expected.Net;
        if (evidence.GrossInterestPartitions.ContainsKey(column))
            return TaggedQuarter(evidence, column) != expected;
        if (evidence.GrossColumns.Contains(column))
            return evidence
                .DisprovedBy[column]
                .Any(previous => previous.ReconciledNet != expected.Net);
        return evidence.States(column, NetInterest)
                && evidence.RawNetInterestAmount(column) != expected.Net
            || evidence.States(column, InterestExpense)
                && evidence.Amount(column, InterestExpense) != expected.Expense
            || evidence.States(column, GrossInterest)
                && evidence.Amount(column, GrossInterest) != expected.Gross
            || !AgreesWithIndependentNet(evidence, column, expected.Net);
    }

    private static bool AgreesWithIndependentNet(
        BankSumEvidence evidence,
        Column column,
        decimal net
    ) =>
        !evidence.States(column, AfterProvision)
        || !evidence.States(column, Provision)
        || evidence.Amount(column, AfterProvision) + evidence.Amount(column, Provision) == net;
}
