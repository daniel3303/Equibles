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

    /// <summary>
    /// Passes every quarter, one that today's figure stands over too, to list the ones a release has to be looked
    /// up for. Never for a surface.
    /// </summary>
    public static FirstFiledReleaseChecks ToLookUp { get; } =
        new(null, null, false, showsAll: true, shownOtherwise: []);

    public bool ShowsUnchecked { get; }

    /// <summary>
    /// The same checks for a reader that shows <paramref name="rows"/> without them. A quarter read as first
    /// filed at the very figure of one of these is only labelled, which needs no release, only none that
    /// contradicts it.
    /// </summary>
    public FirstFiledReleaseChecks Beside(IEnumerable<FinancialFact> rows) =>
        new(
            _stated,
            _figures,
            ShowsUnchecked,
            _showsAll,
            [.. _shownOtherwise, .. rows.Where(row => row is { FiscalPeriod: SecFiscalPeriod.Q4 })]
        );

    /// <summary>
    /// Whether the releases let a quarter be read as first filed on their own word: they agree, or state nothing
    /// sure and the host shows such quarters.
    /// </summary>
    public bool Passes(FirstFiledYear<FiledFactVersion> year) =>
        _showsAll
        || Of(year) switch
        {
            FirstFiledReleaseOutcome.Agrees => true,
            FirstFiledReleaseOutcome.Unchecked => ShowsUnchecked,
            _ => false,
        };

    public bool Shows(FirstFiledYear<FiledFactVersion> year) =>
        Passes(year)
        || Of(year) != FirstFiledReleaseOutcome.Disagrees
            && _shownOtherwise.Any(row =>
                row.PeriodEnd == year.Year.PeriodEnd
                && row.Unit == year.Year.Fact.Unit
                && row.Value == year.FourthQuarter
            );

    /// <summary>
    /// Whether a quarter as first filed takes the place of <paramref name="today"/>, the one the reader shows
    /// without it: only where there is none, or to label the same figure. No figure goes blank or changes because
    /// a host asked for these quarters.
    /// </summary>
    public bool TakesOver(FinancialFact asFirstFiled, FinancialFact today) =>
        _showsAll
        || today == null
        || (today.PeriodEnd, today.Unit, today.Value)
            == (asFirstFiled.PeriodEnd, asFirstFiled.Unit, asFirstFiled.Value);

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
        // A release in another currency states another amount, and a row that names none may be in any.
        var stated = looked
            .Where(row =>
                row is { Quarter: not null, Year: not null, Unit: not null }
                && row.Unit == year.Year.Fact.Unit
            )
            .ToList();
        if (stated.Count == 0)
            return FirstFiledReleaseOutcome.Unchecked;
        var filed = FiledFigures.Of(year);
        var outcomes = stated.ConvertAll(row => Compare(row, filed));
        return outcomes.Contains(FirstFiledReleaseOutcome.Disagrees)
                ? FirstFiledReleaseOutcome.Disagrees
            : outcomes.Contains(FirstFiledReleaseOutcome.Unchecked)
                ? FirstFiledReleaseOutcome.Unchecked
            : FirstFiledReleaseOutcome.Agrees;
    }

    // The scale is read from the figures' size, never the row: the smallest one at which the release's total is no
    // smaller than the filed figure, which is that total or a part of it. A figure printed too coarsely for its
    // size agrees with too much to say anything, and a zero with everything.
    private static FirstFiledReleaseOutcome Compare(ReleaseStatedRevenue row, FiledFigures filed)
    {
        // A row without both figures states no total to compare.
        if (row.Quarter is not { } statedQuarter || row.Year is not { } statedYear)
            return FirstFiledReleaseOutcome.Unchecked;
        if (statedQuarter == 0m || statedYear == 0m)
            return FirstFiledReleaseOutcome.Unchecked;
        var scale = ReleaseScales
            .All.Where(one =>
                Math.Abs(statedYear) * one >= Math.Abs(filed.Year) * SmallestShareOfFiled
            )
            .DefaultIfEmpty(ReleaseScales.All[^1])
            .First();
        var quarterSlack = row.QuarterRounding * scale + filed.QuarterRounding;
        var yearSlack = row.YearRounding * scale + filed.YearRounding;
        if (
            quarterSlack > Math.Abs(statedQuarter) * scale * LargestSlack
            || yearSlack > Math.Abs(statedYear) * scale * LargestSlack
        )
            return FirstFiledReleaseOutcome.Unchecked;
        return
            Math.Abs(statedQuarter * scale - filed.Quarter) <= quarterSlack
            && Math.Abs(statedYear * scale - filed.Year) <= yearSlack
            ? FirstFiledReleaseOutcome.Agrees
            : FirstFiledReleaseOutcome.Disagrees;
    }

    private const decimal SmallestShareOfFiled = 0.9m;
    private const decimal LargestSlack = 0.02m;

    // The matcher found such a figure by the tag's own values, so its agreement proves nothing.
    private static bool Contradicts(
        ReleaseStatementFigure figure,
        FirstFiledYear<FiledFactVersion> year
    )
    {
        var fact = year.Year.Fact;
        if (
            figure.FinancialConceptId != fact.FinancialConceptId
            || figure.Unit != fact.Unit
            || figure.PeriodEnd != fact.PeriodEnd
        )
            return false;
        var filed = FiledFigures.Of(year);
        var days = figure.PeriodEnd.DayNumber - figure.PeriodStart.DayNumber;
        (decimal Value, decimal Rounding)? expected = days switch
        {
            >= FiscalPeriodSpanDays.MinQuarter and <= FiscalPeriodSpanDays.MaxQuarter => (
                filed.Quarter,
                filed.QuarterRounding
            ),
            >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual => (
                filed.Year,
                filed.YearRounding
            ),
            _ => null,
        };
        return expected is { } own
            && Math.Abs(figure.Value - own.Value) > SharedUnit([figure.Value]) / 2m + own.Rounding;
    }

    // A worked-out quarter carries the rounding of the year and of each period subtracted from it, and a bank's
    // sum that of both its parts in each of them.
    private sealed record FiledFigures(
        decimal Year,
        decimal Quarter,
        decimal YearRounding,
        decimal QuarterRounding
    )
    {
        public static FiledFigures Of(FirstFiledYear<FiledFactVersion> year)
        {
            var filed = year.Subtracted.Prepend(year.Year).Select(period => period.Fact).ToList();
            var shared = SharedUnit(filed.ConvertAll(fact => fact.Value));
            var roundings = filed.ConvertAll(fact =>
                (fact.Decimals is { } decimals ? DeclaredUnit(decimals) : shared)
                * (fact.FinancialConceptId == BankTopLine.ConceptId ? 2 : 1)
                / 2m
            );
            return new(year.Year.Value, year.FourthQuarter, roundings[0], roundings.Sum());
        }
    }

    // The unit a filer says its figure is rounded to. An exact one still counts as rounded to one.
    private static decimal DeclaredUnit(int decimals)
    {
        var unit = 1m;
        for (var place = Math.Max(decimals, -MostRoundedPlaces); place < 0; place++)
            unit *= 10m;
        return unit;
    }

    private const int MostRoundedPlaces = 12;

    // Without that, the unit the figures are rounded to as far as their last digits show it.
    private static decimal SharedUnit(IReadOnlyCollection<decimal> figures) =>
        new[] { 1_000_000m, 100_000m, 10_000m, 1_000m }.FirstOrDefault(
            unit => figures.All(value => value % unit == 0m),
            1m
        );
}
