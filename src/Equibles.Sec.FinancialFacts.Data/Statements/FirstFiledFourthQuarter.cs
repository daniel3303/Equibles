namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth quarter of a year that a later annual report restates without its quarters. The restated
/// year less the quarters mixes two bases, so the quarter is worked out as first filed: the year from
/// its own annual report less the first three quarters as they stood that day. It reads one line's
/// figures under one tag, unit, accounting basis and set of dimensions, and it never judges a year the
/// filings do not show restated, nor one whose quarters moved too: there the caller's answer stands.
/// The caller also keeps its own refusals of a stated fourth quarter, a broken chain of quarters and a
/// remainder below zero.
/// </summary>
public static class FirstFiledFourthQuarter
{
    /// <param name="year">The year as shown.</param>
    /// <param name="quarters">Its first, second and third quarters as shown, in order.</param>
    /// <param name="versions">Every filed version of the line under the one tag: years, quarters and cumulative figures, the prior year included.</param>
    /// <param name="reports">What else the same filings state, other tags included, to tell a year's own report from a later one that repeats it; <paramref name="versions"/> alone when null.</param>
    public static FirstFiledYear<T> Judge<T>(
        T year,
        IReadOnlyList<T> quarters,
        IReadOnlyCollection<T> versions,
        IReadOnlyCollection<T> reports = null
    )
        where T : class, IFiledPeriod
    {
        var stated = AnnualVersions(year, versions);
        if (stated.Count == 0)
            return Verdict<T>(FirstFiledOutcome.YearNotRestated);

        var original = OriginalReport(year, stated, reports ?? versions);
        // Without the original, the earliest annual figure still shows that a later one moved it.
        var first = original ?? stated[0];
        if (
            FilingVintage.Agree(year.Value, first.Value)
            && !FilingVintage.RestatesItself(versions, year)
        )
            return Verdict<T>(FirstFiledOutcome.YearNotRestated);

        var now = InnerPeriods<T>.StandingOn(DateOnly.MaxValue, year, quarters, versions);
        if (now == null || !now.States(quarters))
            return Verdict<T>(FirstFiledOutcome.QuartersNotStated);
        // Judged from the filing that brought the shown figure, not from its latest repetition: the next
        // year's 10-Qs that follow a corrected annual report are filed before the next annual report.
        if (FilingVintage.StandsAfter(now.Evidence, versions, FirstStatedOn(year, stated)))
            return Verdict<T>(FirstFiledOutcome.QuartersStandWithRestatement);

        var then = InnerPeriods<T>.StandingOn(first.FiledDate, year, quarters, versions);
        if (then != null && !then.AgreesWith(now))
            return Verdict<T>(FirstFiledOutcome.QuartersRestated);
        if (original == null)
            return Verdict<T>(FirstFiledOutcome.OriginalReportNotOnRecord);
        if (then == null)
            return Verdict<T>(FirstFiledOutcome.QuarterFiledAfterOriginalReport);
        if (
            FilingVintage.RecastsPriorYear(versions, original)
            && !FilingVintage.StandsAfter(then.Evidence, versions, original.FiledDate)
        )
            return Verdict<T>(FirstFiledOutcome.OriginalReportRecastsPriorYear);
        return new FirstFiledYear<T>(FirstFiledOutcome.AsFirstFiled, original, then.Subtracted);
    }

    /// <summary>
    /// Whether a fourth quarter worked out as <paramref name="year"/> less <paramref name="quarters"/>
    /// already is the one first filed: the year at its own annual report's figure, and quarters that
    /// have not moved since. For a caller that shows the year another way, as a later report under
    /// another tag does (<see cref="LaterReportRevenue"/>).
    /// </summary>
    public static bool IsAsFirstFiled<T>(
        T year,
        IReadOnlyList<T> quarters,
        IReadOnlyCollection<T> versions,
        IReadOnlyCollection<T> reports = null
    )
        where T : class, IFiledPeriod
    {
        var original = OriginalReport(year, AnnualVersions(year, versions), reports ?? versions);
        if (original == null || original.Value != year.Value)
            return false;
        var then = InnerPeriods<T>.StandingOn(original.FiledDate, year, quarters, versions);
        return then != null
            && then.Subtracted.Sum(period => period.Value)
                == quarters.Sum(quarter => quarter.Value);
    }

    private static FirstFiledYear<T> Verdict<T>(FirstFiledOutcome outcome)
        where T : class, IFiledPeriod => new(outcome, null, []);

    // The annual reports' own versions of the exact year, first filed first: an earnings release, a proxy
    // or a quarterly report repeating the year ranks lower and first files nothing.
    private static List<T> AnnualVersions<T>(T year, IReadOnlyCollection<T> versions)
        where T : class, IFiledPeriod =>
        versions
            .Where(version =>
                version.SourceRank == 0
                && version.PeriodStart == year.PeriodStart
                && version.PeriodEnd == year.PeriodEnd
            )
            .OrderBy(version => version.FiledDate)
            .ThenByDescending(version => version.Value)
            .ToList();

    // The earliest annual report that is no amendment, unless it states a period after the year too: then
    // it is a later year's report, and the year's own one is not on record.
    private static T OriginalReport<T>(T year, List<T> stated, IReadOnlyCollection<T> reports)
        where T : class, IFiledPeriod =>
        stated.FirstOrDefault(version => version.IsOriginalAnnualReport) is { } earliest
        && !reports.Any(period =>
            period.PeriodEnd > year.PeriodEnd && IsSameFiling(period, earliest)
        )
            ? earliest
            : null;

    // The first of the unbroken run of versions that ends at the shown figure.
    private static DateOnly FirstStatedOn<T>(T year, List<T> stated)
        where T : class, IFiledPeriod =>
        stated
            .Where(version => version.FiledDate <= year.FiledDate)
            .Reverse()
            .TakeWhile(version => FilingVintage.Agree(version.Value, year.Value))
            .Select(version => version.FiledDate)
            .DefaultIfEmpty(year.FiledDate)
            .Last();

    private static bool IsSameFiling(IFiledPeriod left, IFiledPeriod right) =>
        string.IsNullOrEmpty(left.AccessionNumber) || string.IsNullOrEmpty(right.AccessionNumber)
            ? left.FiledDate == right.FiledDate
            : left.AccessionNumber == right.AccessionNumber;

    /// <summary>A year's first three quarters as the filings of one day state them.</summary>
    private sealed class InnerPeriods<T>
        where T : class, IFiledPeriod
    {
        private readonly List<decimal> _quarters = [];
        private readonly Dictionary<DateOnly, decimal> _toDate = [];

        /// <summary>Each quarter's own version, or the cumulative figure it is only stated inside.</summary>
        public List<T> Evidence { get; } = [];

        /// <summary>The figures that make up the first nine months.</summary>
        public List<T> Subtracted { get; private set; } = [];

        /// <summary>Null where a quarter has no version by <paramref name="day"/>.</summary>
        public static InnerPeriods<T> StandingOn(
            DateOnly day,
            T year,
            IReadOnlyList<T> quarters,
            IReadOnlyCollection<T> versions
        )
        {
            var standing = new InnerPeriods<T>();
            foreach (var quarter in quarters)
            {
                var discrete = On(quarter.PeriodStart, quarter.PeriodEnd);
                var toDate = On(year.PeriodStart, quarter.PeriodEnd);
                if ((discrete ?? toDate) is not { } version)
                    return null;
                if (toDate != null)
                    standing._toDate[quarter.PeriodEnd] = toDate.Value;
                standing.Evidence.Add(version);
                if (discrete != null)
                {
                    standing._quarters.Add(discrete.Value);
                    standing.Subtracted.Add(discrete);
                    continue;
                }
                standing._quarters.Add(
                    toDate.Value - standing.Subtracted.Sum(period => period.Value)
                );
                standing.Subtracted = [toDate];
            }

            // Nine months recast in the third quarter's report, over first quarters that keep their old
            // figures: the nine months are on the basis nearest the year's.
            var nineMonths = On(year.PeriodStart, quarters[^1].PeriodEnd);
            if (
                nineMonths != null
                && !FilingVintage.Agree(
                    nineMonths.Value,
                    standing.Subtracted.Sum(period => period.Value)
                )
            )
            {
                standing.Evidence.Add(nineMonths);
                standing.Subtracted = [nineMonths];
            }
            return standing;

            T On(DateOnly start, DateOnly end) =>
                FilingVintage.AsFiledCumulative(versions, start, end, day);
        }

        public bool States(IReadOnlyList<T> quarters) =>
            _quarters.Zip(quarters).All(pair => FilingVintage.Agree(pair.First, pair.Second.Value));

        public bool AgreesWith(InnerPeriods<T> other) =>
            _quarters.Zip(other._quarters).All(pair => FilingVintage.Agree(pair.First, pair.Second))
            && _toDate.All(own =>
                !other._toDate.TryGetValue(own.Key, out var value)
                || FilingVintage.Agree(own.Value, value)
            );
    }
}
