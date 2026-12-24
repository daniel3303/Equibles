namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth quarter of a year that a later annual report restates without its quarters. The restated
/// year less the quarters mixes two bases, so the quarter is worked out as first filed: the year from
/// its own annual report less the first three quarters as first filed. That holds only where the report
/// shares their basis: it recasts no earlier year, no filing had revised a quarter by then, and the figures
/// are of one scale and sign. It reads one line's
/// figures under one tag, unit, accounting basis and set of dimensions, and it never judges a year the
/// filings do not show restated, nor one whose quarters moved too: there the caller's answer stands.
/// The caller also keeps its own refusals of a stated fourth quarter, a broken chain of quarters and a
/// remainder below zero.
/// </summary>
public static class FirstFiledFourthQuarter
{
    // A fourth quarter of ten times the largest of the first three is another company's year (a shell's
    // quarters before its merger) or a figure tagged on another scale.
    private const decimal ScaleBreak = 10m;

    /// <param name="year">The year as shown.</param>
    /// <param name="quarters">Its first, second and third quarters as shown, in order.</param>
    /// <param name="versions">Every filed version of the line under the one tag: years, quarters and cumulative figures, the prior year included.</param>
    /// <param name="reports">What else the same filings state, other tags included, to tell a year's own report from a later one that repeats it, and a restated year from one it states twice; <paramref name="versions"/> alone when null.</param>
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
        // A figure moved and later moved back counts too, however many reports repeat it since.
        if (
            FilingVintage.Agree(year.Value, first.Value)
            && !FilingVintage.RestatesItself(versions, year)
            && stated
                .Where(version => version.FiledDate < year.FiledDate)
                .All(version => FilingVintage.Agree(version.Value, year.Value))
        )
            return Verdict<T>(FirstFiledOutcome.YearNotRestated);

        // The year's own report states the shown figure too, under another tag: that figure was there from
        // the start, and this tag's was a slip or a part of it.
        if (
            original != null
            && !FilingVintage.Agree(year.Value, original.Value)
            && (reports ?? versions).Any(version =>
                version.SourceRank == 0
                && version.PeriodStart == year.PeriodStart
                && version.PeriodEnd == year.PeriodEnd
                && IsSameFiling(version, original)
                && FilingVintage.Agree(version.Value, year.Value)
            )
        )
            return Verdict<T>(FirstFiledOutcome.YearNotRestated);

        var now = InnerPeriods<T>.StandingOn(DateOnly.MaxValue, year, quarters, versions);
        if (now == null || !now.States(quarters))
            return Verdict<T>(FirstFiledOutcome.QuartersNotStated);
        if (
            FilingVintage.ChangesBasis(versions, year)
            && !FilingVintage.Refuses(year, now.Evidence, versions)
        )
            return Verdict<T>(FirstFiledOutcome.QuartersStandWithRestatement);

        var then = InnerPeriods<T>.StandingOn(first.FiledDate, year, quarters, versions);
        if (then != null && !then.AgreesWith(now))
            return Verdict<T>(FirstFiledOutcome.QuartersRestated);
        if (original == null)
            return Verdict<T>(FirstFiledOutcome.OriginalReportNotOnRecord);
        if (then == null)
            return Verdict<T>(FirstFiledOutcome.QuarterFiledAfterOriginalReport);
        if (Refusal(original, then, versions) is { } refusal)
            return Verdict<T>(refusal);
        if (Math.Sign(year.Value) * Math.Sign(original.Value) < 0)
            return Verdict<T>(FirstFiledOutcome.SignsDiffer);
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
            && Refusal(original, then, versions) == null
            && then.Subtracted.Sum(period => period.Value)
                == quarters.Sum(quarter => quarter.Value);
    }

    // Why the original report's year does not share the basis of the quarters filed before it, or null.
    private static FirstFiledOutcome? Refusal<T>(
        T original,
        InnerPeriods<T> quarters,
        IReadOnlyCollection<T> versions
    )
        where T : class, IFiledPeriod
    {
        if (FilingVintage.RecastsPriorYear(versions, original))
            return FirstFiledOutcome.OriginalReportRecastsPriorYear;
        if (!quarters.AddUp || quarters.WereRevised(versions, original.FiledDate))
            return FirstFiledOutcome.QuarterRevisedBeforeOriginalReport;
        var nineMonths = quarters.Subtracted.Sum(period => period.Value);
        if (Math.Sign(original.Value) * Math.Sign(nineMonths) < 0)
            return FirstFiledOutcome.SignsDiffer;
        return
            original.Value - nineMonths >= ScaleBreak * quarters.Largest
            && original.Value != nineMonths
            ? FirstFiledOutcome.ScaleBreak
            : null;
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
        private readonly List<T> _read = [];

        /// <summary>Each quarter's own version, or the cumulative figure it is only stated inside.</summary>
        public List<T> Evidence { get; } = [];

        /// <summary>The figures that make up the first nine months.</summary>
        public List<T> Subtracted { get; private set; } = [];

        /// <summary>Whether each cumulative figure is the sum of its quarters: one that is not recasts a quarter.</summary>
        public bool AddUp { get; private set; } = true;

        public decimal Largest => _quarters.Max(Math.Abs);

        /// <summary>Whether a filing by <paramref name="day"/>, of no lower rank, states a figure read here otherwise.</summary>
        public bool WereRevised(IReadOnlyCollection<T> versions, DateOnly day) =>
            _read.Any(read =>
                versions.Any(version =>
                    version.PeriodStart == read.PeriodStart
                    && version.PeriodEnd == read.PeriodEnd
                    && version.FiledDate <= day
                    && version.SourceRank <= read.SourceRank
                    && !FilingVintage.Agree(version.Value, read.Value)
                )
            );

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
                standing._read.AddRange(new[] { discrete, toDate }.OfType<T>());
                if (toDate != null)
                    standing._toDate[quarter.PeriodEnd] = toDate.Value;
                standing.Evidence.Add(version);
                if (discrete != null)
                {
                    standing._quarters.Add(discrete.Value);
                    standing.Subtracted.Add(discrete);
                    standing.AddUp &=
                        toDate == null || AgreeAsPrinted(toDate.Value, standing._quarters);
                    continue;
                }
                standing._quarters.Add(
                    toDate.Value - standing.Subtracted.Sum(period => period.Value)
                );
                standing.Subtracted = [toDate];
            }

            // Nine months recast over first quarters that keep their old figures: both need proof.
            if (!standing.AddUp && On(year.PeriodStart, quarters[^1].PeriodEnd) is { } nineMonths)
                standing.Evidence.Add(nineMonths);
            return standing;

            T On(DateOnly start, DateOnly end) =>
                FilingVintage.AsFiledCumulative(versions, start, end, day);
        }

        // Figures printed in thousands or millions add up to within half of one each.
        private static bool AgreeAsPrinted(decimal toDate, IReadOnlyList<decimal> quarters)
        {
            var unit = 1m;
            foreach (var printed in new[] { 1_000m, 1_000_000m })
            {
                if (quarters.Append(toDate).All(value => value % printed == 0m))
                    unit = printed;
            }
            return FilingVintage.Agree(toDate, quarters.Sum(), unit * (quarters.Count + 1) / 2m);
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
