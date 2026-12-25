using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What one issuer's year-end releases state of its fourth quarters of revenue, against which a quarter read
/// as first filed is checked before any surface shows it. A tag can cover a part of revenue from its first
/// filing on, which no filed figure gives away; the release's total does.
/// </summary>
public sealed class FirstFiledReleaseChecks
{
    private readonly IReadOnlyCollection<ReleaseStatedRevenue> _stated;
    private readonly IReadOnlyCollection<ReleaseStatementFigure> _figures;
    private readonly bool _showsAll;
    private readonly IReadOnlyCollection<FinancialFact> _shownOtherwise;

    /// <summary>The checks of one issuer, from what its releases state.</summary>
    /// <param name="stated">The issuer's looked-up years; null where the host stores none.</param>
    /// <param name="figures">Figures the issuer's releases state, each placed on a tag by that tag's own past values.</param>
    /// <param name="showsUnchecked">Whether a quarter no release states is shown.</param>
    public FirstFiledReleaseChecks(
        IReadOnlyCollection<ReleaseStatedRevenue> stated,
        IReadOnlyCollection<ReleaseStatementFigure> figures = null,
        bool showsUnchecked = false
    )
        : this(stated, figures, showsUnchecked, showsAll: false, shownOtherwise: []) { }

    private FirstFiledReleaseChecks(
        IReadOnlyCollection<ReleaseStatedRevenue> stated,
        IReadOnlyCollection<ReleaseStatementFigure> figures,
        bool showsUnchecked,
        bool showsAll,
        IReadOnlyCollection<FinancialFact> shownOtherwise
    )
    {
        _stated = stated;
        _figures = figures ?? [];
        ShowsUnchecked = showsUnchecked;
        _showsAll = showsAll;
        _shownOtherwise = shownOtherwise;
    }

    /// <summary>For a reader without a store of releases: every quarter stays blank.</summary>
    public static FirstFiledReleaseChecks NoStore { get; } = new(null);

    /// <summary>Passes every quarter, to list the ones a release has to be looked up for. Never for a surface.</summary>
    public static FirstFiledReleaseChecks ToLookUp { get; } =
        new(null, null, false, showsAll: true, shownOtherwise: []);

    public bool ShowsUnchecked { get; }

    /// <summary>
    /// The same checks for a reader that shows <paramref name="rows"/> without them. A quarter read as first
    /// filed at the very figure of one of these is only labelled, so it stays unless a release contradicts it.
    /// </summary>
    public FirstFiledReleaseChecks Beside(IEnumerable<FinancialFact> rows) =>
        new(
            _stated,
            _figures,
            ShowsUnchecked,
            _showsAll,
            [.. rows.Where(row => row is { FiscalPeriod: SecFiscalPeriod.Q4 })]
        );

    public bool Shows(FirstFiledYear<FiledFactVersion> year) =>
        _showsAll
        || Of(year) switch
        {
            FirstFiledReleaseOutcome.Agrees => true,
            FirstFiledReleaseOutcome.Disagrees => false,
            FirstFiledReleaseOutcome.Unchecked when ShowsUnchecked => true,
            _ => _shownOtherwise.Any(row =>
                row.PeriodEnd == year.Year.PeriodEnd
                && row.Unit == year.Year.Fact.Unit
                && row.Value == year.FourthQuarter
            ),
        };

    /// <summary>The outcome for a quarter <see cref="FirstFiledFourthQuarter.Judge"/> reads as first filed.</summary>
    public FirstFiledReleaseOutcome Of(FirstFiledYear<FiledFactVersion> year)
    {
        if (_stated == null)
            return FirstFiledReleaseOutcome.NoReleaseStore;
        if (_figures.Any(figure => Contradicts(figure, year)))
            return FirstFiledReleaseOutcome.Disagrees;

        var end = year.Year.PeriodEnd;
        var looked = _stated.Where(row => row.PeriodEnd == end).ToList();
        if (looked.Count == 0)
            return FirstFiledReleaseOutcome.NotLookedUp;
        var stated = looked.Where(row => row.Quarter != null && row.Year != null).ToList();
        if (stated.Count == 0)
            return FirstFiledReleaseOutcome.Unchecked;
        var filed = new FiledFigures(
            year.Year.Value,
            year.FourthQuarter,
            FiledUnit([year.Year.Value, .. year.Subtracted.Select(period => period.Value)]),
            year.Subtracted.Count
        );
        var outcomes = stated.ConvertAll(row => Compare(row, filed));
        return outcomes.Contains(FirstFiledReleaseOutcome.Disagrees)
                ? FirstFiledReleaseOutcome.Disagrees
            : outcomes.Contains(FirstFiledReleaseOutcome.Unchecked)
                ? FirstFiledReleaseOutcome.Unchecked
            : FirstFiledReleaseOutcome.Agrees;
    }

    /// <summary>
    /// Whether a release read for the quarter's year states another figure. A surface leaves such a quarter
    /// blank however it came to it: as first filed, at today's figure, by its own tag or as a bank's sum.
    /// </summary>
    public bool Contradicts(FinancialFact quarter)
    {
        if (
            _stated == null
            || quarter.PeriodEnd.DayNumber - quarter.PeriodStart.DayNumber
                is < FiscalPeriodSpanDays.MinQuarter
                    or > FiscalPeriodSpanDays.MaxQuarter
        )
            return false;
        var sources = quarter.WorkedOutFrom ?? [];
        var filed = new FiledFigures(
            sources is [var year, ..] ? year.Value : null,
            quarter.Value,
            FiledUnit(sources.Count == 0 ? [quarter.Value] : [.. sources.Select(f => f.Value)]),
            Math.Max(0, sources.Count - 1)
        );
        return _figures.Any(figure =>
                figure.FinancialConceptId == quarter.FinancialConceptId
                && figure.Unit == quarter.Unit
                && figure.PeriodEnd == quarter.PeriodEnd
                && figure.PeriodEnd.DayNumber - figure.PeriodStart.DayNumber
                    is >= FiscalPeriodSpanDays.MinQuarter
                        and <= FiscalPeriodSpanDays.MaxQuarter
                && Math.Abs(figure.Value - quarter.Value)
                    > FiledUnit([figure.Value]) / 2m + filed.QuarterRounding
            )
            || _stated.Any(row =>
                row.PeriodEnd == quarter.PeriodEnd
                && row is { Quarter: not null, Year: not null }
                // The year only tells the scale: a later report can have restated it.
                && Compare(row, filed, quarterOnly: true) == FirstFiledReleaseOutcome.Disagrees
            );
    }

    // The scale is read from the figures' size, never the row: the smallest one at which the release's total is no
    // smaller than the filed figure, which is that total or a part of it. A figure printed too coarsely for its
    // size agrees with too much to say anything, and a zero with everything.
    private static FirstFiledReleaseOutcome Compare(
        ReleaseStatedRevenue row,
        FiledFigures filed,
        bool quarterOnly = false
    )
    {
        // A row without both figures states no total to compare.
        if (row.Quarter is not { } statedQuarter || row.Year is not { } statedYear)
            return FirstFiledReleaseOutcome.Unchecked;
        var (stated, measure) = filed.Year is { } year
            ? (statedYear, year)
            : (statedQuarter, filed.Quarter);
        if (statedQuarter == 0m || statedYear == 0m)
            return FirstFiledReleaseOutcome.Unchecked;
        var scale = ReleaseScales
            .All.Where(one => Math.Abs(stated) * one >= Math.Abs(measure) * SmallestShareOfFiled)
            .DefaultIfEmpty(ReleaseScales.All[^1])
            .First();
        var quarterSlack = row.QuarterRounding * scale + filed.QuarterRounding;
        var yearSlack = row.YearRounding * scale + filed.Unit / 2m;
        if (
            quarterSlack > Math.Abs(statedQuarter) * scale * LargestSlack
            || !quarterOnly && yearSlack > Math.Abs(statedYear) * scale * LargestSlack
        )
            return FirstFiledReleaseOutcome.Unchecked;
        return
            Math.Abs(statedQuarter * scale - filed.Quarter) <= quarterSlack
            && (
                quarterOnly
                || filed.Year is { } filedYear
                    && Math.Abs(statedYear * scale - filedYear) <= yearSlack
            )
            ? FirstFiledReleaseOutcome.Agrees
            : FirstFiledReleaseOutcome.Disagrees;
    }

    private const decimal SmallestShareOfFiled = 0.9m;
    private const decimal LargestSlack = 0.02m;

    // A worked-out quarter carries the rounding of the year and of each period subtracted from it.
    private sealed record FiledFigures(decimal? Year, decimal Quarter, decimal Unit, int Subtracted)
    {
        public decimal QuarterRounding => Unit * (Subtracted + 1) / 2m;
    }

    // The matcher found such a figure by the tag's own values, so its agreement proves nothing.
    private static bool Contradicts(
        ReleaseStatementFigure figure,
        FirstFiledYear<FiledFactVersion> year
    )
    {
        var filed = year.Year.Fact;
        if (
            figure.FinancialConceptId != filed.FinancialConceptId
            || figure.Unit != filed.Unit
            || figure.PeriodEnd != filed.PeriodEnd
        )
            return false;
        var days = figure.PeriodEnd.DayNumber - figure.PeriodStart.DayNumber;
        decimal? expected = days switch
        {
            >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter =>
                year.FourthQuarter,
            >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual => filed.Value,
            _ => null,
        };
        var unit = FiledUnit([filed.Value, .. year.Subtracted.Select(period => period.Value)]);
        return expected is { } value
            && Math.Abs(figure.Value - value)
                > FiledUnit([figure.Value]) / 2m + unit * (year.Subtracted.Count + 1) / 2m;
    }

    // The unit the figures are rounded to, as far as their last digits show it.
    private static decimal FiledUnit(IReadOnlyCollection<decimal> figures) =>
        new[] { 1_000_000m, 100_000m, 1_000m }.FirstOrDefault(
            unit => figures.All(value => value % unit == 0m),
            1m
        );
}
