using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What the filings state for the exact dates of a line after the loan loss provision
/// (<see cref="BankRevenueAfterProvision"/>), once that line has left the reading.
/// <para>
/// A total the bank tags for those dates goes first, also one a later annual report tags before interest expense under its
/// own fiscal year: CIT's report for 2014 states 3,909.5 million for 2012, where the earlier ones tag 1,057.8 million after
/// the provision. Otherwise the sum of the two lines stands, as the newest reports state both, or in the original reading
/// as the first one did. A smaller tag, an older version of the same one and a comparative of another year never take the
/// place, and a year before interest expense takes no net quarter.
/// </para>
/// </summary>
internal sealed class VacatedBankRevenue(
    BankRevenueCandidates candidates,
    IReadOnlyCollection<FinancialFact> revenue,
    IReadOnlyCollection<FinancialFact> interest,
    IReadOnlyCollection<FinancialFact> other,
    IReadOnlyDictionary<Guid, int> priority,
    Func<FinancialFact, bool> isFee,
    Func<FinancialFact, FinancialFact> confirm,
    bool asOriginallyReported
)
{
    private readonly List<FinancialFact> _lines = [.. interest, .. other];
    private readonly ILookup<BankSumEvidence.Column, decimal> _interest = ByColumn(interest);
    private readonly ILookup<BankSumEvidence.Column, decimal> _other = ByColumn(other);
    private readonly ILookup<RevenuePeriod, FinancialFact> _sums = BankTopLine
        .Sums(interest, other)
        .ToLookup(RevenuePeriod.Of);

    private readonly record struct Place(
        Guid IssuerId,
        string Unit,
        int FiscalYear,
        SecFiscalPeriod FiscalPeriod,
        bool IsYear
    )
    {
        public static Place Of(FinancialFact fact) =>
            new(fact.EquityIssuerId, fact.Unit, fact.FiscalYear, fact.FiscalPeriod, IsLong(fact));
    }

    /// <summary>The totals of later reports put under the stamp of the period itself.</summary>
    public List<FinancialFact> Rehomed { get; } = [];

    /// <summary>The reading with the places filled where a filing proves what belongs there.</summary>
    /// <param name="facts">What the reading keeps.</param>
    /// <param name="leftOut">The lines after the provision it left out.</param>
    public List<FinancialFact> Fill(
        List<FinancialFact> facts,
        IReadOnlyCollection<FinancialFact> leftOut
    )
    {
        var stamped = revenue.Concat(_lines).Where(FiledBankRevenue.IsFiled).ToList();
        var bySpan = stamped.ToLookup(RevenuePeriod.Of);
        // A report stamps its comparatives with its own year, so only the last period under a stamp is the stamp's own.
        var lastEnd = stamped
            .GroupBy(Place.Of)
            .ToDictionary(place => place.Key, place => place.Max(f => f.PeriodEnd));
        var filled = facts.ToList();
        var summedYears = new HashSet<(Guid, string, int)>();
        foreach (var span in leftOut.GroupBy(RevenuePeriod.Of))
        {
            var (standing, dropped) = StandingTag([.. span], facts);
            if (dropped.Count > 0)
                filled = Without(filled, dropped);
            if (standing == null)
            {
                var sums = SumsOf(span.Key);
                standing = SumOf(sums, span);
                if (standing == null)
                {
                    // A sum the reports contradict, or one filed too late for this reading, holds no place either.
                    filled.RemoveAll(f => IsSum(f) && RevenuePeriod.Of(f) == span.Key);
                    continue;
                }
                var held = filled
                    .Where(IsSum)
                    .Where(f => RevenuePeriod.Of(f) == span.Key)
                    .Select(f => new BankSumEvidence.Column(f))
                    .ToHashSet();
                filled.AddRange(sums.Where(f => !held.Contains(new BankSumEvidence.Column(f))));
                summedYears.UnionWith(sums.Select(f => (f.EquityIssuerId, f.Unit, f.FiscalYear)));
            }
            PutUnderItsOwnStamp(standing, bySpan[span.Key], lastEnd, filled);
        }
        AddSumsBesideNetTags(filled, summedYears);
        filled = WithoutNetPartsOfOtherYears(filled, leftOut);
        return WithoutOlderComparatives(filled, leftOut, lastEnd);
    }

    // The tag that stands for the dates: the one the reading would show, unless that is the line left out. Then only
    // another tag that is no part of the total and no replaced version of the line can stand.
    private (FinancialFact Standing, List<FinancialFact> Dropped) StandingTag(
        List<FinancialFact> lines,
        List<FinancialFact> facts
    )
    {
        var period = RevenuePeriod.Of(lines[0]);
        var tags = facts.FindAll(f => !IsSum(f) && RevenuePeriod.Of(f) == period);
        if (tags.Count == 0)
            return (null, []);
        var left = lines.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var first = ByAuthority([.. lines, .. tags])[0];
        if (!left.Contains(first))
            return (first, []);
        var total = lines.Min(line => candidates.NetTotalBeside(line));
        var columns = lines.Select(f => new BankSumEvidence.Column(f)).ToHashSet();
        var dropped = tags.FindAll(tag =>
            asOriginallyReported && tag.FiledDate > first.FiledDate
            || !candidates.IsStandard(tag)
                && (
                    IsPart(tag)
                    || !asOriginallyReported
                        && lines.Exists(line =>
                            line.FinancialConceptId == tag.FinancialConceptId
                            && line.FiledDate >= tag.FiledDate
                        )
                )
        );
        var rest = Without(tags, dropped);
        return (rest.Count == 0 ? null : ByAuthority(rest)[0], dropped);

        // A fee, or a figure the very report that proves the total states below it.
        bool IsPart(FinancialFact tag) =>
            tag.Value < total && (isFee(tag) || columns.Contains(new(tag)));
    }

    // The original reading takes nothing filed after the report whose line left.
    private FinancialFact SumOf(List<FinancialFact> versions, IEnumerable<FinancialFact> lines)
    {
        if (versions.Count == 0)
            return null;
        if (asOriginallyReported)
        {
            var first = ByAuthority(versions)[0];
            return first.FiledDate <= lines.Min(f => f.FiledDate) ? first : null;
        }
        return
            confirm(versions[0]) is { } sum
            && IsWhole(sum)
            && RevenuePeriod.Of(sum) == RevenuePeriod.Of(versions[0])
            ? sum
            : null;
    }

    private void PutUnderItsOwnStamp(
        FinancialFact standing,
        IEnumerable<FinancialFact> versions,
        Dictionary<Place, DateOnly> lastEnd,
        List<FinancialFact> filled
    )
    {
        if (!candidates.IsStandard(standing))
            return;
        var own = versions
            .OrderBy(f => f.FiscalYear)
            // An annual report can file a quarter under the year.
            .ThenBy(f => f.FiscalPeriod == SecFiscalPeriod.FullYear && !IsLong(f))
            .ThenBy(f => f.FiscalPeriod)
            .First();
        var place = Place.Of(own);
        if (lastEnd[place].DayNumber - standing.PeriodEnd.DayNumber > 1)
            return;
        var there = filled.FindAll(f =>
            Place.Of(f) == place && RevenuePeriod.Of(f) == RevenuePeriod.Of(standing)
        );
        // A tag the period's own reports keep was never in question, so no later version takes its place.
        if (
            there.Exists(f => !IsSum(f))
            || IsSum(standing)
                && there.Count > 0
                && FiledBankRevenue.SameWithinRounding(ByAuthority(there)[0].Value, standing.Value)
        )
            return;
        var copy = standing.Restamped(own.FiscalYear, own.FiscalPeriod);
        filled.Add(copy);
        if (!IsSum(copy))
            Rehomed.Add(copy);
    }

    // The other periods of such a year can keep a tag their own lines add up to net. Its sums stand beside it, so the
    // year has one measure under one concept.
    private void AddSumsBesideNetTags(
        List<FinancialFact> filled,
        HashSet<(Guid, string, int)> years
    )
    {
        foreach (
            var year in filled
                .Where(f => !IsSum(f))
                .GroupBy(f => (f.EquityIssuerId, f.Unit, f.FiscalYear))
                .Where(year =>
                    years.Contains(year.Key)
                    && year.All(f => candidates.ReadLines(f) == BankRevenueReading.Net)
                )
                .ToList()
        )
        {
            var held = filled.Where(IsSum).Select(f => new BankSumEvidence.Column(f)).ToHashSet();
            filled.AddRange(
                year.Select(RevenuePeriod.Of)
                    .Distinct()
                    .SelectMany(SumsOf)
                    .Where(sum =>
                        sum.FiscalYear == year.Key.FiscalYear
                        && !held.Contains(new BankSumEvidence.Column(sum))
                    )
            );
        }
    }

    private List<FinancialFact> WithoutNetPartsOfOtherYears(
        List<FinancialFact> filled,
        IReadOnlyCollection<FinancialFact> leftOut
    )
    {
        var years = filled
            .Where(f => IsLong(f) && f.FiscalPeriod == SecFiscalPeriod.FullYear)
            .GroupBy(Place.Of)
            .Select(year =>
                ByAuthority(year.Where(f => f.PeriodEnd == year.Max(own => own.PeriodEnd)))[0]
            )
            .Where(year =>
                candidates.ReadLines(year) == BankRevenueReading.BeforeInterest
                && leftOut.Any(line => IsWithin(line, year))
            )
            .ToList();
        return years.Count == 0
            ? filled
            : filled.FindAll(f => !IsSum(f) || !years.Exists(year => IsWithin(f, year)));

        static bool IsWithin(FinancialFact fact, FinancialFact year) =>
            fact.EquityIssuerId == year.EquityIssuerId
            && fact.Unit == year.Unit
            && fact.PeriodStart >= year.PeriodStart
            && fact.PeriodEnd <= year.PeriodEnd;
    }

    private static List<FinancialFact> WithoutOlderComparatives(
        List<FinancialFact> filled,
        IReadOnlyCollection<FinancialFact> leftOut,
        Dictionary<Place, DateOnly> lastEnd
    )
    {
        var held = filled.Select(f => (Place.Of(f), f.PeriodEnd)).ToHashSet();
        var empty = leftOut
            .Where(line =>
                lastEnd.TryGetValue(Place.Of(line), out var end)
                && end == line.PeriodEnd
                && !held.Contains((Place.Of(line), line.PeriodEnd))
            )
            .GroupBy(Place.Of)
            .ToDictionary(place => place.Key, place => place.Max(line => line.PeriodStart));
        return empty.Count == 0
            ? filled
            : filled.FindAll(f =>
                !empty.TryGetValue(Place.Of(f), out var start) || f.PeriodEnd >= start
            );
    }

    private List<FinancialFact> SumsOf(RevenuePeriod period) => [.. _sums[period].Where(IsWhole)];

    // Both lines of one filing, each at one amount there.
    private bool IsWhole(FinancialFact sum)
    {
        if (
            sum.BankParts is not { IsStated: false, IsVerifiedNegative: false } parts
            || sum.Value <= 0m
            || !CurrencyUnits.IsCurrency(sum.Unit)
            || !FiledBankRevenue.IsFiled(sum)
            || sum.FiledDate < sum.PeriodEnd
        )
            return false;
        var column = new BankSumEvidence.Column(sum);
        return new BankSumEvidence.Column(parts.NetInterestIncome) == column
            && new BankSumEvidence.Column(parts.NoninterestIncome) == column
            && parts.NetInterestIncome.DocumentId == parts.NoninterestIncome.DocumentId
            && StatementQuarterDerivation.OneBasis(parts.NetInterestIncome, parts.NoninterestIncome)
            && _interest[column].Distinct().Count() == 1
            && _other[column].Distinct().Count() == 1;
    }

    private static ILookup<BankSumEvidence.Column, decimal> ByColumn(
        IEnumerable<FinancialFact> line
    ) =>
        line.Where(FiledBankRevenue.IsFiled)
            .ToLookup(f => new BankSumEvidence.Column(f), f => f.Value);

    private IReadOnlyList<FinancialFact> ByAuthority(IEnumerable<FinancialFact> facts) =>
        FinancialFactSeriesShaper.ByAuthority(facts, priority, asOriginallyReported, null);

    private static List<FinancialFact> Without(
        List<FinancialFact> facts,
        List<FinancialFact> dropped
    )
    {
        var left = dropped.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        return facts.FindAll(f => !left.Contains(f));
    }

    private static bool IsSum(FinancialFact fact) =>
        fact.FinancialConceptId == BankTopLine.ConceptId;

    private static bool IsLong(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber >= FiscalPeriodSpanDays.MinAnnual;
}
