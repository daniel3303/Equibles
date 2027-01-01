using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// One consolidated figure of a filing with the fiscal label SEC sends for that filing. A balance
/// starts on the day it ends.
/// </summary>
public sealed record FiledFigure(
    FactTaxonomy Taxonomy,
    string Tag,
    string Unit,
    DateOnly Start,
    DateOnly End,
    decimal Value,
    string Accession,
    DateOnly Filed,
    bool IsAnnualReport,
    int? FilingYear,
    SecFiscalPeriod? FilingPeriod
);

/// <summary>
/// The figures a recovered year end must not move into their own fiscal year. A line's readers take
/// the best-ranked tag a year holds, so a later report's comparative under another tag than the one
/// the year's own report states the line with would replace that report's figure, whatever it
/// measures. A balance dated days after a year end, the opening one under a new accounting standard
/// or the one on an offering's closing date, would replace the closing balance the same way, and so
/// would the balance that ends a transition period. Each stays with the period of the filing that
/// states it. A figure the recovery does not move, because it already had the
/// label of its year's own report, is never held. Having the year number the recovery arrives at is
/// not enough: a filing stamped with the year it starts in gives its comparative that number while
/// the year's own report still has another, so the two compete only once that report moves. Such a
/// comparative stays subject to the holds, and a held one follows its filing's recovered year.
/// <para>
/// A comparative under the same tag is held back where it does what no ordinary restatement does:
/// it moves the figure readers show for the year tenfold, across zero or to or from zero; it repeats
/// what its own filing states for another period; or its filing restates the year's weighted share
/// count, which puts every per-share figure and share count of that filing's year on another basis.
/// An annual comparative that repeats the figure of the year's own report is held back too where its
/// filing stamps it as a fourth quarter: it says nothing new, and that stamp belongs to the filing.
/// So is an annual comparative its own filing contradicts, where no own report of the year states its
/// tag: with nothing in that year beside it, a figure tagged at the wrong scale would be the year's.
/// There a comparative or balance another filing states a thousand or a million times larger or smaller
/// is held back too, and so is that other figure: nothing says which of the two has the right scale. A zero beside an
/// amount another filing states for it is held alone, and so is revenue or a whole column its own filing's figures
/// contradict (<see cref="FilingContradictions"/>).
/// Any other restatement takes its own year, where the latest filing wins. A quarter or another span
/// shorter than a year is never moved, so there is nothing of it to hold.
/// </para>
/// </summary>
public static class HeldComparatives
{
    // As ReportedFiscalPeriodResolver: two dates this close name one fiscal year end.
    private const int SameYearEndDays = 14;

    private const decimal SuspectMove = 10m;

    // As FilingVintage: a figure restated within two tenths of a percent is the same figure.
    private const decimal SameFigure = 0.002m;

    // A shorter number can fall on two periods by chance.
    private const int RepeatedDigits = 4;

    // A year is 52 or 53 weeks long, so two spans this close cover the same length.
    private const int SameLengthDays = 15;

    private const decimal Contradiction = 100m;

    // No ordinary share earns this much a year; the few that do are not a hundred times their own income.
    private const decimal SuspectPerShare = 1_000m;

    private const decimal HalfACent = 0.005m;

    // Thousands and millions are the scales a filing states; ten or a hundred times is a reverse split.
    private static readonly decimal[] Scales = [1_000m, 1_000_000m];

    private const decimal ScaleTolerance = 0.005m;

    private static readonly string[] CommonIncomeTags =
    [
        "NetIncomeLossAvailableToCommonStockholdersBasic",
        "NetIncomeLossAvailableToCommonStockholdersDiluted",
    ];

    private static readonly string[] NetIncomeTags = ["NetIncomeLoss", "ProfitLoss"];

    private static readonly string[] PerShareTags =
    [
        "EarningsPerShareBasic",
        "EarningsPerShareDiluted",
        "EarningsPerShareBasicAndDiluted",
    ];

    private static readonly string[] WeightedShareTags =
    [
        "WeightedAverageNumberOfSharesOutstandingBasic",
        "WeightedAverageNumberOfDilutedSharesOutstanding",
        "WeightedAverageNumberOfShareOutstandingBasicAndDiluted",
    ];

    private static readonly string[] WeightedShareLines =
    [
        "weighted-average-shares-basic",
        "weighted-average-shares-diluted",
    ];

    private static readonly ILookup<(FactTaxonomy, string), string> LinesByConcept =
        FinancialConceptAliases
            .SupportedAliases.SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var concepts)
                    ? concepts.Select(concept => (Alias: alias, concept.Taxonomy, concept.Tag))
                    : []
            )
            .ToLookup(line => (line.Taxonomy, line.Tag), line => line.Alias);

    /// <summary>
    /// The fiscal label of each figure held back, by its position in <paramref name="figures"/>.
    /// </summary>
    public static Dictionary<int, (int Year, SecFiscalPeriod Period)> Find(
        IReadOnlyList<FiledFigure> figures,
        HistoricalFiscalCalendar calendar
    )
    {
        var held = new Dictionary<int, (int, SecFiscalPeriod)>();
        var before = figures.Distinct().ToDictionary(figure => figure, LabelBefore);
        var filings = figures
            .Where(figure => figure.End <= figure.Filed)
            .GroupBy(figure => figure.Accession)
            .Select(filing => (Accession: filing.Key, Period: PeriodOf(filing)))
            .Where(filing => filing.Period != null)
            .ToDictionary(filing => filing.Accession, filing => filing.Period.Value);
        var annualReports = figures
            .Where(figure => figure.IsAnnualReport && figure.End <= figure.Filed)
            .GroupBy(figure => (figure.Filed, figure.Accession))
            .Select(report =>
                (
                    report.Key.Filed,
                    report.Key.Accession,
                    // A company's first report can cover less than a year, or state balances alone.
                    End: report
                        .Where(IsYear)
                        .DefaultIfEmpty(report.MaxBy(f => (!IsBalance(f), f.End)))
                        .Max(f => f.End)
                )
            )
            .ToList();
        var ownReports = annualReports
            .GroupBy(report => report.End)
            .ToDictionary(year => year.Key, year => year.Min());
        var own = ownReports.Values.Select(report => report.Accession).ToHashSet();
        // The label the closing balance of each own report had, which a short first period may not share.
        var yearBefore = figures
            .Where(figure => own.Contains(figure.Accession) && figure.End <= figure.Filed)
            .GroupBy(figure => figure.Accession)
            .Select(report =>
                report.MaxBy(figure =>
                    (
                        figure.FilingPeriod == SecFiscalPeriod.FullYear,
                        !IsBalance(figure),
                        figure.End
                    )
                )
            )
            .ToDictionary(
                figure => figure.Accession,
                figure =>
                    calendar.ResolveFromFilings(figure.End, figure.End) ?? LabelOfFiling(figure)
            );
        var statedByReport = figures
            .Where(figure => own.Contains(figure.Accession))
            .SelectMany(figure => LinesOf(figure).Select(line => (Line: line, Figure: figure)))
            .ToLookup(stated => (stated.Figure.Accession, stated.Line), stated => stated.Figure);
        var reportedBalances = figures
            .Where(figure => figure.IsAnnualReport && IsBalance(figure))
            .SelectMany(figure => LinesOf(figure).Select(line => (line, figure.Unit, figure.End)))
            .ToHashSet();

        // The figures the income tests of a contradiction read, by the filing and period that state them.
        var beside = figures
            .Where(figure =>
                figure.Taxonomy == FactTaxonomy.UsGaap
                && (
                    CommonIncomeTags.Contains(figure.Tag)
                    || NetIncomeTags.Contains(figure.Tag)
                    || WeightedShareTags.Contains(figure.Tag)
                )
            )
            .ToLookup(figure => (figure.Accession, figure.Start, figure.End));

        var contradictions = new FilingContradictions(figures);

        var byConcept = figures
            .Where(figure => IsBalance(figure) || IsYear(figure))
            .ToLookup(figure => (figure.Taxonomy, figure.Tag, figure.Unit));
        var repeatable = figures
            .Where(figure => SignificantDigits(figure.Value) >= RepeatedDigits)
            .ToLookup(figure =>
                (figure.Accession, figure.Taxonomy, figure.Tag, figure.Unit, figure.Value)
            );
        var restatedShareCounts = figures
            .Where(figure => IsYear(figure) && LinesOf(figure).Any(WeightedShareLines.Contains))
            .Where(figure => Shown(figure) is { } shown && !IsSameFigure(shown.Value, figure.Value))
            .Select(figure => (figure.Accession, OwnReport(figure).Value.End))
            .ToHashSet();

        for (var index = 0; index < figures.Count; index++)
        {
            var figure = figures[index];
            var repeats =
                figure.FilingPeriod == SecFiscalPeriod.Q4
                && IsYear(figure)
                && RepeatsOwnReport(figure);
            if (
                IsContradicted(figure)
                || IsAtAnotherScaleElsewhere(figure)
                || IsAnAmountElsewhere(figure)
                || contradictions.Contains(figure) && IsNewWithoutOwnReport(figure)
            )
            {
                // As before the year end was recovered, whatever that label is.
                held[index] = before[figure].Value;
                continue;
            }
            if (
                !HadItsOwnYear(figure)
                && (
                    IsBalance(figure)
                        ? IsOffTheYearEnd(figure) || IsRetagged(figure) || IsSuspect(figure)
                        : IsYear(figure) && (repeats || IsRetagged(figure) || IsSuspect(figure))
                )
                // A repeated figure keeps the very label its filing gives it.
                && ((repeats ? LabelOfFiling(figure) : null) ?? LabelOf(figure)) is { } label
            )
                held[index] = label;
        }
        return held;

        // Judged by the own report's label, not the year number: SEC names some years for their start.
        bool HadItsOwnYear(FiledFigure figure) =>
            OwnReport(figure) is { } report && before[figure] == yearBefore[report.Accession];

        (int, SecFiscalPeriod)? LabelBefore(FiledFigure figure) =>
            calendar.ResolveFromFilings(figure.Start, figure.End) ?? LabelOfFiling(figure);

        // An annual report is the year it ends, a short or transition period included. Where the
        // calendar has no such year, the filing's own label stands.
        (int, SecFiscalPeriod)? LabelOf(FiledFigure figure)
        {
            if (filings.TryGetValue(figure.Accession, out var period))
            {
                var label = figure.IsAnnualReport
                    ? calendar.Resolve(period.End, period.End)
                    : calendar.ResolveFiling(period.Start, period.End);
                if (
                    label != null
                    && (!figure.IsAnnualReport || label.Value.Period == SecFiscalPeriod.FullYear)
                )
                    return label;
            }
            return LabelOfFiling(figure);
        }

        // Only a calendar with eras leaves a balance unplaced.
        bool IsOffTheYearEnd(FiledFigure figure) =>
            calendar.Resolve(figure.Start, figure.End) is not { } label
            || label.Period == SecFiscalPeriod.FullYear
                && !ownReports.ContainsKey(figure.End)
                && LinesOf(figure)
                    .Any(line =>
                        Enumerable
                            .Range(1, SameYearEndDays)
                            .Any(days =>
                                reportedBalances.Contains(
                                    (line, figure.Unit, figure.End.AddDays(-days))
                                )
                            )
                    );

        bool IsRetagged(FiledFigure figure) =>
            OwnReport(figure) is { } report
            && report.Accession != figure.Accession
            && figure.Filed > report.Filed
            && LinesOf(figure).Any(line => WouldReplace(figure, report, line));

        bool RepeatsOwnReport(FiledFigure figure) =>
            OwnReport(figure) is { } report
            && report.Accession != figure.Accession
            && figure.Filed > report.Filed
            && byConcept[(figure.Taxonomy, figure.Tag, figure.Unit)]
                .Any(f =>
                    f.Accession == report.Accession
                    && IsYear(f)
                    && IsNear(f.End, figure.End)
                    && IsNear(f.Start, figure.Start)
                    && IsSameFigure(f.Value, figure.Value)
                );

        bool IsSuspect(FiledFigure figure) =>
            Shown(figure) is { } shown
                && (IsSuspectMove(shown.Value, figure.Value) || RepeatsAnotherPeriod(figure, shown))
            || IsOnRestatedShares(figure);

        bool IsContradicted(FiledFigure figure) =>
            figure.Taxonomy == FactTaxonomy.UsGaap
            && (CommonIncomeTags.Contains(figure.Tag) || PerShareTags.Contains(figure.Tag))
            && IsYear(figure)
            && IsNewWithoutOwnReport(figure)
            && ContradictedBy(
                figure,
                beside[(figure.Accession, figure.Start, figure.End)].ToList()
            );

        bool IsAtAnotherScaleElsewhere(FiledFigure figure) =>
            (IsYear(figure) || IsBalance(figure))
            && byConcept[(figure.Taxonomy, figure.Tag, figure.Unit)]
                .Any(f =>
                    f.Accession != figure.Accession
                    && (f.Start, f.End) == (figure.Start, figure.End)
                    && IsAnotherScale(f.Value, figure.Value)
                )
            && IsNewWithoutOwnReport(figure);

        bool IsAnAmountElsewhere(FiledFigure figure) =>
            figure.Value == 0m
            && (IsYear(figure) || IsBalance(figure))
            && byConcept[(figure.Taxonomy, figure.Tag, figure.Unit)]
                .Any(f =>
                    f.Value != 0m
                    && f.Accession != figure.Accession
                    && (f.Start, f.End) == (figure.Start, figure.End)
                )
            && IsNewWithoutOwnReport(figure);

        // A figure the recovery would newly place in a year no own report of which states its tag.
        bool IsNewWithoutOwnReport(FiledFigure figure) =>
            before[figure] is { } label
            && calendar.Resolve(figure.Start, figure.End) is { } placed
            && placed != label
            && !annualReports.Exists(report =>
                IsNear(report.End, figure.End)
                && byConcept[(figure.Taxonomy, figure.Tag, figure.Unit)]
                    .Any(f =>
                        f.Accession == report.Accession
                        && IsBalance(f) == IsBalance(figure)
                        && IsNear(f.End, figure.End)
                    )
            );

        // The figure readers show for the year before this comparative joins it: that of the latest
        // filing already labelled like the year's own report, which is the report itself or an
        // amendment, and a periodic report before the 8-K that recasts it.
        FiledFigure Shown(FiledFigure figure)
        {
            if (
                OwnReport(figure) is not { } report
                || report.Accession == figure.Accession
                || figure.Filed <= report.Filed
            )
                return null;
            return byConcept[(figure.Taxonomy, figure.Tag, figure.Unit)]
                .Where(f =>
                    before[f] == yearBefore[report.Accession]
                    && IsBalance(f) == IsBalance(figure)
                    && IsNear(f.End, figure.End)
                    && IsNear(f.Start, figure.Start)
                )
                .MaxBy(f => (f.End, f.IsAnnualReport, f.Filed, f.Accession));
        }

        bool RepeatsAnotherPeriod(FiledFigure figure, FiledFigure shown) =>
            figure.Value != shown.Value
            && repeatable[
                (figure.Accession, figure.Taxonomy, figure.Tag, figure.Unit, figure.Value)
            ]
                .Any(f =>
                    !IsNear(f.End, figure.End) && Math.Abs(Days(f) - Days(figure)) <= SameLengthDays
                );

        bool IsOnRestatedShares(FiledFigure figure) =>
            FactSplitBasis.Classify(figure.Taxonomy, figure.Tag, figure.Unit) != FactSplitKind.None
            && OwnReport(figure) is { } report
            && restatedShareCounts.Contains((figure.Accession, report.End));

        (DateOnly Filed, string Accession, DateOnly End)? OwnReport(FiledFigure figure) =>
            ownReports
                .Values.Where(report => IsNear(report.End, figure.End))
                .OrderBy(report => Math.Abs(report.End.DayNumber - figure.End.DayNumber))
                .Select(report => ((DateOnly, string, DateOnly)?)report)
                .FirstOrDefault();

        bool WouldReplace(
            FiledFigure figure,
            (DateOnly Filed, string Accession, DateOnly End) report,
            string line
        )
        {
            var stated = statedByReport[(report.Accession, line)]
                .Where(f =>
                    f.Unit == figure.Unit
                    && IsBalance(f) == IsBalance(figure)
                    && IsNear(f.End, figure.End)
                    && IsNear(f.Start, figure.Start)
                )
                .ToList();
            return stated.Count > 0
                && !stated.Exists(f => (f.Taxonomy, f.Tag) == (figure.Taxonomy, figure.Tag))
                && !stated.Exists(f => before[f] == before[figure]);
        }
    }

    // Three tests, on absolute values of one filing and period: income available to common holders at least a
    // hundred times all its net income; a per-share figure of a thousand or more and at least a hundred times the
    // income a share that filing's own figures give; and income available to common holders that is that income a
    // share, a per-share figure under a money tag.
    private static bool ContradictedBy(FiledFigure figure, List<FiledFigure> beside)
    {
        var value = Math.Abs(figure.Value);
        List<decimal> Values(string[] tags, string unit) =>
            [
                .. beside
                    .Where(f => tags.Contains(f.Tag) && f.Unit == unit && f.Value != 0m)
                    .Select(f => Math.Abs(f.Value)),
            ];
        var shares = Values(WeightedShareTags, "shares");
        if (PerShareTags.Contains(figure.Tag))
        {
            var currency = figure.Unit.Split('/')[0];
            var income = Values([.. NetIncomeTags, .. CommonIncomeTags], currency);
            return value >= SuspectPerShare
                && income.Count > 0
                && shares.Count > 0
                && value >= Contradiction * income.Max() / shares.Min();
        }
        var netIncome = Values(NetIncomeTags, figure.Unit);
        return netIncome.Count > 0
            && (
                value >= Contradiction * netIncome.Max()
                || value != 0m
                    // A single unit or share makes the income a share the income itself.
                    && !netIncome.Exists(income => IsSameFigure(income, value))
                    && netIncome.Exists(income =>
                        shares.Exists(count =>
                            Math.Abs(value - income / count)
                            <= Math.Max(HalfACent, SameFigure * value)
                        )
                    )
            );
    }

    private static bool IsAnotherScale(decimal left, decimal right)
    {
        var (smaller, larger) = (
            Math.Min(Math.Abs(left), Math.Abs(right)),
            Math.Max(Math.Abs(left), Math.Abs(right))
        );
        return smaller > 0m
            && Scales.Any(scale =>
                Math.Abs(larger - smaller * scale) <= ScaleTolerance * smaller * scale
            );
    }

    // The latest period a filing states, the shortest one that ends then.
    private static (DateOnly Start, DateOnly End)? PeriodOf(IEnumerable<FiledFigure> filing) =>
        filing
            .Where(figure => !IsBalance(figure))
            .OrderByDescending(figure => figure.End)
            .ThenByDescending(figure => figure.Start)
            .Select(figure => ((DateOnly, DateOnly)?)(figure.Start, figure.End))
            .FirstOrDefault();

    private static IEnumerable<string> LinesOf(FiledFigure figure) =>
        LinesByConcept[(figure.Taxonomy, figure.Tag)];

    private static bool IsBalance(FiledFigure figure) => figure.Start == figure.End;

    private static int Days(FiledFigure figure) => figure.End.DayNumber - figure.Start.DayNumber;

    private static (int, SecFiscalPeriod)? LabelOfFiling(FiledFigure figure) =>
        figure is { FilingYear: { } year, FilingPeriod: { } period } ? (year, period) : null;

    private static bool IsSuspectMove(decimal shown, decimal later)
    {
        if (shown == 0m || later == 0m)
            return shown != later;
        var (smaller, larger) = (
            Math.Min(Math.Abs(shown), Math.Abs(later)),
            Math.Max(Math.Abs(shown), Math.Abs(later))
        );
        return shown > 0m != later > 0m || larger >= SuspectMove * smaller;
    }

    private static bool IsSameFigure(decimal left, decimal right) =>
        Math.Abs(left - right) <= SameFigure * Math.Max(Math.Abs(left), Math.Abs(right));

    private static int SignificantDigits(decimal value) =>
        value
            .ToString(CultureInfo.InvariantCulture)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal)
            .Trim('0')
            .Length;

    private static bool IsYear(FiledFigure figure) =>
        Days(figure) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    private static bool IsNear(DateOnly left, DateOnly right) =>
        Math.Abs(left.DayNumber - right.DayNumber) <= SameYearEndDays;
}
