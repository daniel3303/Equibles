using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The quarters whose bank sum the filings prove although a later one states another figure for one part of it. A
/// changed part alone does not change the total: Zions' 10-K for 2012 moves 4.232 million of a quarter from interest
/// to other income and earns the same 544.521 million. Each later filing that moves a part needs one proof, all of the
/// same kind; without it the quarter stays contradicted (<see cref="FiledBankRevenue.Confirm"/>).
/// <para>
/// A proof reads exact figures of whole columns, never rounded ones, and only filings the caller holds, so a reader of
/// an earlier day sees no proof filed after it.
/// </para>
/// </summary>
public sealed class BankSumProof
{
    public static readonly BankSumProof None = new([]);

    // Fewer shared lines, or one quarter alone, can agree by chance.
    private const int MinSharedLines = 4;
    private const int MinSharedQuarters = 2;

    private static readonly string[] MisdatedLines =
    [
        NetInterest,
        Noninterest,
        GrossInterest,
        InterestExpense,
        AfterProvision,
        Costs,
        Tax,
        .. Provision,
        .. Pretax,
        .. Earnings,
    ];

    private BankSumProof(List<FinancialFact> sums) => Sums = sums;

    /// <summary>The us-gaap tags whose facts <see cref="Of"/> takes.</summary>
    public static IReadOnlyList<string> EvidenceTags => Tags;

    /// <summary>One proven sum a period, dated and sourced as the filing that proves it.</summary>
    public IReadOnlyList<FinancialFact> Sums { get; }

    /// <summary>The proven sum of the period a figure is for, under the figure's own fiscal stamp; null without one.</summary>
    public FinancialFact For(FinancialFact selected)
    {
        var period = RevenuePeriod.Of(selected);
        return Sums.FirstOrDefault(sum => RevenuePeriod.Of(sum).IsSamePeriodAs(period))
            ?.Restamped(selected.FiscalYear, selected.FiscalPeriod);
    }

    /// <summary>
    /// Whether some quarter's later filing moves a part of its sum, which is when the evidence is worth reading.
    /// </summary>
    public static bool IsNeeded(
        IReadOnlyCollection<FinancialFact> netInterestIncome,
        IReadOnlyCollection<FinancialFact> noninterestIncome
    )
    {
        var parts = netInterestIncome.Concat(noninterestIncome).ToList();
        return netInterestIncome.Count > 0
            && noninterestIncome.Count > 0
            && BankTopLine
                .Sums(netInterestIncome, noninterestIncome)
                .Where(sum => RevenuePeriod.Of(sum).Days <= FiscalPeriodSpanDays.MaxQuarter)
                .DistinctBy(RevenuePeriod.Of)
                .Any(sum =>
                    FiledBankRevenue.Confirm(
                        sum,
                        parts,
                        netInterestIncome.First().FinancialConceptId,
                        noninterestIncome.First().FinancialConceptId
                    ) == null
                );
    }

    /// <param name="facts">The issuer's consolidated flows under <see cref="EvidenceTags"/>, each with its tag.</param>
    public static BankSumProof Of(IEnumerable<(string Tag, FinancialFact Fact)> facts)
    {
        var evidence = new BankSumEvidence(facts);
        var pairs = evidence.Columns.Where(c => c.IsQuarter && IsPair(evidence, c)).ToList();
        var proven = new List<(Column Column, decimal Total)>();
        foreach (var period in pairs.Select(c => c.Period).Distinct())
            if (
                Prove(evidence, period) is { } proof
                && !proven.Exists(p => p.Column.Period.IsSamePeriodAs(proof.Column.Period))
            )
                proven.Add(proof);
        proven.AddRange(FourthQuarters(evidence, proven));
        return proven.Count == 0
            ? None
            : new(proven.ConvertAll(proof => Stated(evidence, proof.Column, proof.Total)));
    }

    private static bool IsPair(BankSumEvidence evidence, Column column) =>
        evidence.Amount(column, NetInterest) != null && evidence.Amount(column, Noninterest) != null;

    private static decimal Sum(BankSumEvidence evidence, Column pair) =>
        evidence.Amount(pair, NetInterest).Value + evidence.Amount(pair, Noninterest).Value;

    // The filings of one period, the most authoritative first, as FiledBankRevenue ranks them.
    private static List<Column> Filings(BankSumEvidence evidence, RevenuePeriod period) =>
        evidence
            .Columns.Where(c =>
                c.Period.IsSamePeriodAs(period) && evidence.States(c, NetInterest, Noninterest)
            )
            .OrderBy(c => c.Rank)
            .ThenByDescending(c => c.Filed)
            .ThenByDescending(c => c.Accession, StringComparer.Ordinal)
            .ThenByDescending(c => (c.Period.Start, c.Period.End))
            .ToList();

    private static bool Moves(BankSumEvidence evidence, Column later, Column pair) =>
        Moves(evidence, later, pair, NetInterest) || Moves(evidence, later, pair, Noninterest);

    private static bool Moves(BankSumEvidence evidence, Column later, Column pair, string part) =>
        evidence.States(later, part)
        && !(
            evidence.Amount(later, part) is { } amount
            && FiledBankRevenue.SameWithinRounding(amount, evidence.Amount(pair, part).Value)
        );

    private static (Column Column, decimal Total)? Prove(BankSumEvidence evidence, RevenuePeriod period)
    {
        var filings = Filings(evidence, period);
        var at = filings.FindIndex(c => IsPair(evidence, c));
        var (pair, above) = (filings[at], filings[..at]);
        var moving = above.FindAll(c => Moves(evidence, c, pair));
        if (moving.Count == 0)
            return null;
        if (HoldsGrossInterest(evidence, pair))
            return OriginalOf(evidence, pair, above, filings[(at + 1)..]) is { } original
                ? (original, Sum(evidence, original))
                : null;

        // A filing that dates the period otherwise proves nothing of this span.
        if (moving.Exists(c => c.Period != pair.Period))
            return null;
        var total = Sum(evidence, pair);
        if (moving.TrueForAll(c => Reclassified(evidence, c) == total))
            return (moving[0], total);
        return
            moving.TrueForAll(c => IsIsolatedSlip(evidence, c, pair))
            || moving.TrueForAll(c => IsMisdatedBlock(evidence, c, pair))
            ? (pair, total)
            : null;
    }

    // A quarter without a provision tags none.
    private static decimal? ProvisionOf(BankSumEvidence evidence, Column column) =>
        evidence.States(column, Provision) ? evidence.Amount(column, Provision) : 0m;

    // Net interest income by the filing's own arithmetic, once for each of the two routes it states.
    private static List<decimal> NetInterestRoutes(BankSumEvidence evidence, Column column) =>
        [
            .. new[]
            {
                evidence.Amount(column, GrossInterest) - evidence.Amount(column, InterestExpense),
                evidence.Amount(column, AfterProvision) + ProvisionOf(evidence, column),
            }
                .Where(route => route != null)
                .Select(route => route.Value),
        ];

    /// <summary>
    /// The total a filing earns on both sides of its own income statement, with a part of it shown on another line:
    /// S&amp;T's 10-K for 2017 leaves 3.617 million of securities gains out of the noninterest income it tags. The
    /// income and the pre-tax income, costs and provision have to be one exact figure, every line signed as filed.
    /// </summary>
    private static decimal? Reclassified(BankSumEvidence evidence, Column column)
    {
        var routes = NetInterestRoutes(evidence, column);
        decimal? net = evidence.States(column, NetInterest)
            ? evidence.Amount(column, NetInterest)
            : routes.Count == 2
                ? routes[0]
                : null;
        if (net == null || routes.Exists(route => route != net))
            return null;
        // Gains are added only beside a tagged total that both routes leave them out of.
        var noninterest = evidence.States(column, Noninterest)
            ? routes.Count == 2
                ? evidence.Amount(column, Noninterest) + evidence.Amount(column, SecuritiesGains)
                : null
            : Split(evidence, column);
        var income = net + noninterest;
        var spent =
            PretaxOf(evidence, column)
            + evidence.Amount(column, Costs)
            + evidence.Amount(column, Provision);
        return income != null && income == spent ? income : null;
    }

    private static decimal? Split(BankSumEvidence evidence, Column column)
    {
        decimal? sum = 0m;
        foreach (var part in NoninterestParts)
            sum += evidence.Amount(column, part);
        return sum;
    }

    // Pre-tax income of domestic operations is the company's only where the filing leaves nothing out of it: no foreign
    // line, and four quarters that add up to a year whose tax and profit close on it, line by line.
    private static decimal? PretaxOf(BankSumEvidence evidence, Column column)
    {
        if (evidence.States(column, Pretax))
            return evidence.States(column, DomesticPretax, ForeignPretax)
                && evidence.Amount(column, [.. Pretax, DomesticPretax]) == null
                ? null
                : evidence.Amount(column, Pretax);
        if (
            evidence.Amount(column, DomesticPretax) is not { } domestic
            || evidence.States(column, ForeignPretax)
            || evidence.YearOf(column) is not { } block
            || evidence.States(block.Year, ForeignPretax)
            || evidence.States(block.Year, Pretax)
                && evidence.Amount(block.Year, [.. Pretax, DomesticPretax]) == null
            || evidence.Amount(block.Year, DomesticPretax) - evidence.Amount(block.Year, Tax)
                is not { } afterTax
            || afterTax != evidence.Amount(block.Year, Profit)
        )
            return null;
        string[] lines = [DomesticPretax, Profit, NetInterest, Costs, GrossInterest];
        return
            lines.All(line => AddsUp(c => evidence.Amount(c, line), evidence.Amount(block.Year, line)))
            && Provision.Any(line => AddsUp(c => evidence.Amount(c, line), evidence.Amount(block.Year, line)))
            && AddsUp(c => Split(evidence, c), evidence.Amount(block.Year, Noninterest))
            ? domestic
            : null;

        bool AddsUp(Func<Column, decimal?> line, decimal? year)
        {
            decimal? sum = 0m;
            foreach (var quarter in block.Quarters)
                sum += line(quarter);
            return sum != null && sum == year;
        }
    }

    // Whether some periodic report states the pair's very figures and proves them: net interest income by both routes,
    // and the sum by its pre-tax income, costs and provision.
    private static bool IsProvenPair(BankSumEvidence evidence, Column pair) =>
        evidence.Columns.Any(c =>
            c.Period == pair.Period
            && c.IsPeriodic
            && IsPair(evidence, c)
            && evidence.Amount(c, NetInterest) == evidence.Amount(pair, NetInterest)
            && evidence.Amount(c, Noninterest) == evidence.Amount(pair, Noninterest)
            && NetInterestRoutes(evidence, c) is { Count: 2 } routes
            && routes.TrueForAll(route => route == evidence.Amount(c, NetInterest))
            && evidence.Amount(c, Pretax)
                + evidence.Amount(c, Costs)
                + ProvisionOf(evidence, c)
                == Sum(evidence, c)
        );

    // CVB's 10-K for 2013 tags one quarter's net interest income 462.960 million where its own year less the other
    // three quarters leaves 62.960 million, the figure first filed, on the same earnings.
    private static bool IsIsolatedSlip(BankSumEvidence evidence, Column later, Column pair)
    {
        if (
            evidence.States(later, Noninterest)
            || evidence.Amount(later, NetInterest) is not { } slip
            || evidence.YearOf(later) is not { } block
            || !IsProvenPair(evidence, pair)
        )
            return false;
        decimal? others = 0m;
        foreach (var quarter in block.Quarters.Where(quarter => quarter != later))
        {
            var amount = evidence.Amount(quarter, NetInterest);
            others += amount;
            if (
                !evidence.Columns.Any(c =>
                    c.Period == quarter.Period
                    && c.Accession != later.Accession
                    && evidence.Amount(c, NetInterest) == amount
                )
            )
                return false;
        }
        var shared = Earnings
            .Where(line => evidence.States(later, line) && evidence.States(pair, line))
            .ToList();
        return evidence.Amount(block.Year, NetInterest) - others is { } own
            && own == evidence.Amount(pair, NetInterest)
            && own != slip
            && shared.Count > 0
            && shared.TrueForAll(line =>
                evidence.Amount(later, line) is { } earned && earned == evidence.Amount(pair, line)
            );
    }

    // Synovus' 10-K for 2013 dates its 2012 quarters to 2011: every line it shares with 2012 is that year's, in each
    // of the quarters, and it states those quarters nowhere else.
    private static bool IsMisdatedBlock(BankSumEvidence evidence, Column later, Column pair)
    {
        return IsProvenPair(evidence, pair) && IsColumnOf(1) != IsColumnOf(-1);

        bool IsColumnOf(int years)
        {
            var (quarters, own) = (0, false);
            foreach (
                var column in evidence
                    .Columns.Where(c =>
                        c == later.For(c.Period)
                        && c.IsQuarter
                        && c.Period.Start.Year == later.Period.Start.Year
                        && evidence.States(c, NetInterest)
                    )
                    .ToList()
            )
            {
                var before = evidence
                    .Columns.Where(c => c.Period == column.Period && c.Filed < column.Filed)
                    .ToList();
                var lines = MisdatedLines.Where(line => evidence.States(column, line)).ToList();
                if (lines.Count(line => before.Exists(c => Differs(c, line))) < 2)
                    continue;
                var dated = column.Period with
                {
                    Start = column.Period.Start.AddYears(years),
                    End = column.Period.End.AddYears(years),
                };
                var theirs = evidence
                    .Columns.Where(c =>
                        c.Period.IsSamePeriodAs(dated)
                        && c.Accession != column.Accession
                        && c.Filed <= column.Filed
                    )
                    .ToList();
                if (
                    lines.Count(line => theirs.Exists(c => evidence.States(c, line))) < MinSharedLines
                    || theirs.Exists(c => lines.Exists(line => Differs(c, line)))
                    || evidence.Columns.Any(c =>
                        c == column.For(c.Period) && c.Period.IsSamePeriodAs(dated)
                    )
                )
                    return false;
                quarters++;
                own |= column == later;

                bool Differs(Column other, string line) =>
                    evidence.States(other, line)
                    && (
                        evidence.Amount(other, line) is not { } amount
                        || amount != evidence.Amount(column, line)
                    );
            }
            return own && quarters >= MinSharedQuarters;
        }
    }

    // The filing's own arithmetic shows its net interest tag to hold interest income before interest expense.
    private static bool HoldsGrossInterest(BankSumEvidence evidence, Column column) =>
        evidence.Amount(column, InterestExpense) is > 0m and var expense
        && evidence.Amount(column, NetInterest) - expense is { } net
        && net == evidence.Amount(column, AfterProvision) + evidence.Amount(column, Provision);

    // Washington Federal's 10-Q for June 2011 tags the prior year's quarter with gross interest. The pair first filed
    // stands only whole, where both its routes prove it and a later annual report repeats its net interest income.
    private static Column? OriginalOf(
        BankSumEvidence evidence,
        Column gross,
        List<Column> above,
        List<Column> below
    )
    {
        var original = below.FirstOrDefault(c =>
            IsPair(evidence, c) && !HoldsGrossInterest(evidence, c)
        );
        if (original.Accession == null)
            return null;
        var net = evidence.Amount(original, NetInterest);
        return
            original.Period == gross.Period
            && NetInterestRoutes(evidence, original) is { Count: 2 } routes
            && routes.TrueForAll(route => route == net)
            && evidence.Amount(original, Noninterest) == evidence.Amount(gross, Noninterest)
            && !above.Exists(c => Moves(evidence, c, original))
            && above.Exists(c =>
                c.Period == original.Period
                && FinancialFactSourcePriority.IsAnnualPeriodicForm(c.Form)
                && evidence.Amount(c, NetInterest) == net
                && NetInterestRoutes(evidence, c) is { Count: > 0 } confirming
                && confirming.TrueForAll(route => route == net)
            )
            ? original
            : null;
    }

    // An annual report that proves its reclassified quarters can state a fourth the same way, which no report states
    // as a pair. It is taken as printed where the year less the other three quarters agrees within rounding.
    private static List<(Column Column, decimal Total)> FourthQuarters(
        BankSumEvidence evidence,
        List<(Column Column, decimal Total)> proven
    )
    {
        var fourths = new List<(Column Column, decimal Total)>();
        foreach (var (column, _) in proven.Where(p => !IsPair(evidence, p.Column)))
        {
            if (evidence.YearOf(column) is not { } block)
                continue;
            var fourth = block.Quarters[3];
            if (
                fourths.Exists(p => p.Column.Period.IsSamePeriodAs(fourth.Period))
                || Filings(evidence, fourth.Period).Exists(c => IsPair(evidence, c))
                || Reclassified(evidence, fourth) is not { } total
                || TotalOf(block.Year.Period) - block.Quarters[..3].Sum(q => TotalOf(q.Period))
                    is not { } remainder
                || !FiledBankRevenue.SameWithinRounding(remainder, total)
            )
                continue;
            fourths.Add((fourth, total));
        }
        return fourths;

        decimal? TotalOf(RevenuePeriod period)
        {
            foreach (var (column, total) in proven)
                if (column.Period.IsSamePeriodAs(period))
                    return total;
            var pair = Filings(evidence, period).Find(c => IsPair(evidence, c));
            return pair.Accession == null ? null : Sum(evidence, pair);
        }
    }

    private static FinancialFact Stated(BankSumEvidence evidence, Column column, decimal total)
    {
        var operands = evidence.Facts(column, BankSumEvidence.Tags);
        var sum = operands[0].Restamped(operands[0].FiscalYear, operands[0].FiscalPeriod);
        sum.FinancialConceptId = BankTopLine.ConceptId;
        sum.Value = total;
        // One report's lines can be stored under several documents; then none is cited.
        if (operands.Exists(f => f.DocumentId != sum.DocumentId))
            sum.DocumentId = null;
        return sum;
    }
}
