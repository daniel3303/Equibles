namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Which filed version of each inner period a fiscal year is decomposed against. A year is decomposed
/// against its inner periods as they stood when the year was filed: a later filing can recast those
/// periods on another basis (a 10-Q restating last year's diluted share count after the 10-K), and
/// subtracting the recast periods from the annual report's year mixes the two bases.
/// </summary>
public static class FilingVintage
{
    // The chain tolerance between consecutive periods: a prior year ends at most this many days
    // before the next one starts.
    private const int MaxPriorYearGapDays = 10;

    /// <summary>
    /// One version per period end, the periodic report first, then the latest filing: all as filed by
    /// <paramref name="yearFiled"/> when every period had a version by then, otherwise all latest, so
    /// the periods subtracted never mix two vintages. Part of the public surface for consumers that
    /// decompose a year outside this repository's tools.
    /// </summary>
    public static (List<T> Periods, bool AsFiled) AsFiledWith<T>(
        IEnumerable<T> versions,
        DateOnly yearFiled
    )
        where T : IFiledPeriod
    {
        var periods = versions.GroupBy(version => version.PeriodEnd).ToList();
        var asFiled = periods
            .Select(group => group.Where(version => version.FiledDate <= yearFiled).ToList())
            .ToList();
        return asFiled.All(group => group.Count > 0)
            ? ([.. asFiled.Select(Best)], true)
            : ([.. periods.Select(Best)], false);
    }

    /// <summary>
    /// The cumulative period from <paramref name="start"/> to <paramref name="end"/> as filed by
    /// <paramref name="yearFiled"/>, or null. Part of the public surface for consumers that decompose a
    /// year outside this repository's tools.
    /// </summary>
    public static T AsFiledCumulative<T>(
        IEnumerable<T> versions,
        DateOnly start,
        DateOnly end,
        DateOnly yearFiled
    )
        where T : class, IFiledPeriod
    {
        var asFiled = versions
            .Where(version =>
                version.PeriodStart == start
                && version.PeriodEnd == end
                && version.FiledDate <= yearFiled
            )
            .ToList();
        return asFiled.Count == 0 ? null : Best(asFiled);
    }

    /// <summary>
    /// One version per exact period for a rolling window (year + current year-to-date − prior
    /// year-to-date): a period inside an annual period is taken as filed with that year, and left out
    /// where <see cref="Refuses"/> finds nothing that proves it on that year's basis. Part of the public
    /// surface for consumers that decompose a year outside this repository's tools.
    /// </summary>
    public static List<T> PerExactPeriod<T>(IEnumerable<T> versions)
        where T : class, IFiledPeriod
    {
        var all = versions.ToList();
        var periods = all.GroupBy(version => (version.PeriodStart, version.PeriodEnd)).ToList();
        var years = periods
            .Where(group => IsAnnual(group.Key.PeriodStart, group.Key.PeriodEnd))
            .Select(Best)
            .ToList();
        return periods
            .Select(group =>
            {
                var year = IsAnnual(group.Key.PeriodStart, group.Key.PeriodEnd)
                    ? null
                    : years
                        .Where(year =>
                            year.PeriodStart <= group.Key.PeriodStart
                            && year.PeriodEnd > group.Key.PeriodEnd
                        )
                        .MinBy(year => year.FiledDate);
                var asFiled =
                    year != null
                        ? group.Where(version => version.FiledDate <= year.FiledDate).ToList()
                        : [];
                if (asFiled.Count == 0)
                    return year != null && ChangesBasis(all, year) ? null : Best(group);
                var period = Best(asFiled);
                return Refuses(year, [period], all) ? null : period;
            })
            .Where(period => period != null)
            .ToList();
    }

    /// <summary>
    /// Whether nothing proves the periods subtracted from <paramref name="year"/> on its basis. A year
    /// that changed basis (<see cref="ChangesBasis"/>) is decomposed only against periods that the best
    /// filing since the year took its present figure states alike. Part of the public surface for
    /// consumers that decompose a year outside this repository's tools.
    /// </summary>
    /// <param name="year">The version of the year the series shows.</param>
    /// <param name="subtracted">The periods taken from it: its quarters, or a year-to-date figure.</param>
    /// <param name="versions">Every filed version of the year, the year before it and the periods inside it.</param>
    public static bool Refuses(
        IFiledPeriod year,
        IEnumerable<IFiledPeriod> subtracted,
        IReadOnlyCollection<IFiledPeriod> versions
    )
    {
        if (ProofSince(versions, year) is not { } since)
            return false;
        return !subtracted.All(period =>
            StatedAlike(period, versions.Where(version => version.FiledDate >= since))
        );
    }

    /// <summary>
    /// Whether the year changed its own figure or a filing in the current run recast the year before it.
    /// </summary>
    public static bool ChangesBasis(
        IReadOnlyCollection<IFiledPeriod> versions,
        IFiledPeriod year
    ) => ProofSince(versions, year).HasValue;

    // Walk the annual value's current run back to its start. The newest actual recast of the prior year within
    // that run supersedes its start date, regardless of how many filings later repeat the same annual value.
    private static DateOnly? ProofSince(
        IReadOnlyCollection<IFiledPeriod> versions,
        IFiledPeriod year
    )
    {
        if (RecastsPriorYear(versions, year))
            return year.FiledDate;
        var start = year.FiledDate;
        foreach (
            var version in versions
                .Where(version =>
                    SamePeriod(version, year)
                    && version.FiledDate < year.FiledDate
                    && version.SourceRank <= year.SourceRank
                )
                .GroupBy(version => version.FiledDate)
                .OrderByDescending(filing => filing.Key)
                .Select(Best)
        )
        {
            if (!Agree(version, year))
                return start;
            if (RecastsPriorYear(versions, version))
                return version.FiledDate;
            start = version.FiledDate;
        }
        // Preserve the comparison with the best previous filing even when it ranks below the shown one.
        return RestatesItself(versions, year) ? start : null;
    }

    /// <summary>
    /// Whether <paramref name="year"/> was read from a filing that restates the year before it (its
    /// comparative differs from the version standing before that filing). Such a filing may recast its
    /// own year as well, on a basis its quarters as filed never had: a 10-K that first presents a
    /// discontinued business moves the year while its 10-Qs still hold the business.
    /// </summary>
    public static bool RecastsPriorYear(
        IEnumerable<IFiledPeriod> annualVersions,
        IFiledPeriod year
    ) =>
        annualVersions
            .Where(prior => IsYearBefore(prior, year))
            .GroupBy(prior => (prior.PeriodStart, prior.PeriodEnd))
            .Any(prior =>
            {
                var restated = prior.Where(version => version.FiledDate == year.FiledDate).ToList();
                var standing = prior.Where(version => version.FiledDate < year.FiledDate).ToList();
                return restated.Count > 0
                    && standing.Count > 0
                    && !restated.Any(version => Agree(version, Best(standing)));
            });

    /// <summary>
    /// Whether <paramref name="year"/> restates its own period: the version standing before its filing
    /// states the same exact period at another figure, beyond rounding. A later annual report's
    /// comparative that first presents a discontinued business moves the year, while the quarters
    /// it never re-presents keep the business.
    /// </summary>
    public static bool RestatesItself(IEnumerable<IFiledPeriod> versions, IFiledPeriod year) =>
        versions
            .Where(version =>
                version.PeriodStart == year.PeriodStart
                && version.PeriodEnd == year.PeriodEnd
                && version.FiledDate < year.FiledDate
            )
            .ToList()
            is { Count: > 0 } standing
        && !Agree(year, Best(standing));

    /// <summary>
    /// Under a year that recasts the one before it, each inner period subtracted stands only where a
    /// filing after the year states it alike; otherwise nothing proves it shares the year's basis.
    /// </summary>
    public static bool StandsAfter(
        IEnumerable<IFiledPeriod> subtracted,
        IReadOnlyCollection<IFiledPeriod> versions,
        DateOnly yearFiled
    ) =>
        subtracted.All(period =>
            StatedAlike(period, versions.Where(version => version.FiledDate > yearFiled))
        );

    // The best of these filings states the period alike: one that a better or later filing contradicts
    // proves nothing.
    private static bool StatedAlike(IFiledPeriod period, IEnumerable<IFiledPeriod> filings)
    {
        var stated = filings.Where(version => SamePeriod(version, period)).ToList();
        return stated.Count > 0 && Agree(Best(stated), period);
    }

    /// <summary>
    /// The version that states a period: the periodic report first, then the latest filing, then the
    /// larger figure, so two figures filed the same day under one rank always resolve alike.
    /// </summary>
    public static T Best<T>(IEnumerable<T> versions)
        where T : IFiledPeriod =>
        versions
            .OrderBy(version => version.SourceRank)
            .ThenByDescending(version => version.FiledDate)
            .ThenByDescending(version => version.Value)
            .First();

    // A figure restated within rounding is the same figure: two tenths of a percent, or half a cent
    // a share, that of both figures where a split between their filings leaves them rounded apart.
    private static bool Agree(IFiledPeriod left, IFiledPeriod right) =>
        Agree(
            left.Value,
            right.Value,
            left.Rounding == right.Rounding ? left.Rounding : left.Rounding + right.Rounding
        );

    internal static bool Agree(decimal left, decimal right, decimal rounding = 0.005m) =>
        Math.Abs(left - right)
        <= Math.Max(0.002m * Math.Max(Math.Abs(left), Math.Abs(right)), 1.02m * rounding);

    internal static bool IsYearBefore(IFiledPeriod prior, IFiledPeriod year) =>
        IsAnnual(prior.PeriodStart, prior.PeriodEnd)
        && prior.PeriodEnd < year.PeriodStart
        && year.PeriodStart.DayNumber - prior.PeriodEnd.DayNumber <= MaxPriorYearGapDays;

    internal static bool SamePeriod(IFiledPeriod left, IFiledPeriod right) =>
        left.PeriodStart == right.PeriodStart && left.PeriodEnd == right.PeriodEnd;

    private static bool IsAnnual(DateOnly start, DateOnly end) =>
        end.DayNumber - start.DayNumber
            is >= FiscalPeriodSpanDays.MinAnnual
                and <= FiscalPeriodSpanDays.MaxAnnual;
}
