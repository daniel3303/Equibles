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
    bool IsPeriodicReport,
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
/// label of its year's own report, is never held.
/// <para>
/// A comparative under the same tag is held back where it does what no ordinary restatement does:
/// it moves the figure readers show for the year tenfold, across zero or to or from zero; it repeats
/// what its own filing states for another period; or its filing restates the year's weighted share
/// count, which puts every per-share figure and share count of that filing's year on another basis.
/// Any other restatement takes its own year, where the latest filing wins.
/// </para>
/// <para>
/// A quarter and a six- or nine-month span are judged the same way, against the first periodic report
/// of the period they end, and one trip holds that filing's whole line for the fiscal year: a filing
/// restates a line's quarters on one basis, and holding some of them would show the line on two. A
/// restated share count holds the per-share figures and share counts of the year's interim spans. A
/// span without a report of its own is never judged, only held beside one that trips.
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
        var filingLabels = figures
            .GroupBy(figure => figure.Accession)
            .ToDictionary(
                filing => filing.Key,
                filing => filing.Select(LabelOfFiling).FirstOrDefault(label => label != null)
            );
        var filings = figures
            .Where(figure => figure.End <= figure.Filed)
            .GroupBy(figure => figure.Accession)
            .Select(filing => (Accession: filing.Key, Period: PeriodOf(filing)))
            .Where(filing => filing.Period != null)
            .ToDictionary(filing => filing.Accession, filing => filing.Period.Value);
        var ownReports = figures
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
            .GroupBy(report => report.End)
            .ToDictionary(year => year.Key, year => year.Min());
        // A filing can state a payment dated after its period, so an ordinary span says what it covers;
        // the first report of a company formed in the quarter has none.
        var interimReports = figures
            .Where(figure =>
                figure.IsPeriodicReport && !IsBalance(figure) && figure.End <= figure.Filed
            )
            .GroupBy(figure => (figure.Filed, figure.Accession))
            .Select(report =>
                (
                    report.Key.Filed,
                    report.Key.Accession,
                    End: report
                        .Where(figure => IsInterim(figure) || IsYear(figure))
                        .DefaultIfEmpty(report.MaxBy(figure => figure.End))
                        .Max(figure => figure.End)
                )
            )
            .OrderBy(report => (report.Filed, report.Accession))
            .ToList();
        var interimReportByEnd =
            new Dictionary<DateOnly, (DateOnly Filed, string Accession, DateOnly End)?>();
        var own = ownReports.Values.Select(report => report.Accession).ToHashSet();
        var reports = own.Concat(interimReports.Select(report => report.Accession)).ToHashSet();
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
            .Where(figure => reports.Contains(figure.Accession))
            .SelectMany(figure => LinesOf(figure).Select(line => (Line: line, Figure: figure)))
            .ToLookup(stated => (stated.Figure.Accession, stated.Line), stated => stated.Figure);
        var reportedBalances = figures
            .Where(figure => figure.IsAnnualReport && IsBalance(figure))
            .SelectMany(figure => LinesOf(figure).Select(line => (line, figure.Unit, figure.End)))
            .ToHashSet();

        var byConcept = figures.ToLookup(figure => (figure.Taxonomy, figure.Tag, figure.Unit));
        var repeatable = figures
            .Where(figure => SignificantDigits(figure.Value) >= RepeatedDigits)
            .ToLookup(figure =>
                (figure.Accession, figure.Taxonomy, figure.Tag, figure.Unit, figure.Value)
            );
        var restatedYearCounts = figures
            .Where(figure => IsYear(figure) && IsWeightedShareCount(figure) && IsRestated(figure))
            .ToList();
        var restatedShareCounts = restatedYearCounts
            .Select(figure => (figure.Accession, OwnReport(figure).Value.End))
            .ToHashSet();
        var restatedShareYears = restatedYearCounts
            .Where(figure => FiscalYearOf(figure) != null)
            .Select(figure => (figure.Accession, FiscalYearOf(figure).Value))
            .ToHashSet();
        var interimShareCounts = figures
            .Where(figure => IsInterim(figure) && IsWeightedShareCount(figure))
            .ToLookup(figure => figure.Accession);
        var interimComparatives = figures.Where(IsMovedInterimComparative).ToList();
        var trippedLines = interimComparatives
            .Where(figure => IsRetagged(figure) || IsSuspectFigure(figure))
            .SelectMany(ScopesOf)
            .ToHashSet();
        var trippedShareYears = interimComparatives
            .Where(IsOnRestatedInterimShares)
            .Select(figure => (figure.Accession, FiscalYearOf(figure).Value))
            .ToHashSet();

        for (var index = 0; index < figures.Count; index++)
        {
            var figure = figures[index];
            if (
                !HadItsOwnYear(figure)
                && (
                    IsBalance(figure)
                        ? IsOffTheYearEnd(figure) || IsRetagged(figure) || IsSuspect(figure)
                    : IsYear(figure) ? IsRetagged(figure) || IsSuspect(figure)
                    : IsMovedInterimComparative(figure) && IsInTrippedScope(figure)
                )
                && LabelOf(figure) is { } label
            )
                held[index] = label;
        }
        return held;

        // Judged by the own report's label, not the year number: SEC names some years for their start.
        bool HadItsOwnYear(FiledFigure figure) =>
            OwnReport(figure) is { } report && before[figure] == OwnLabel(figure, report.Accession);

        // The label the period had in its own report.
        (int, SecFiscalPeriod)? OwnLabel(FiledFigure figure, string report) =>
            IsInterim(figure)
                ? calendar.ResolveFromFilings(figure.Start, figure.End) ?? filingLabels[report]
                : yearBefore[report];

        // A span the calendar cannot place, or places where its filing is, stays put by itself.
        bool IsMovedInterimComparative(FiledFigure figure) =>
            IsInterim(figure)
            && OwnReport(figure)?.Accession != figure.Accession
            && !HadItsOwnYear(figure)
            && calendar.Resolve(figure.Start, figure.End) is { } label
            && label != LabelOf(figure);

        int? FiscalYearOf(FiledFigure figure) => calendar.Resolve(figure.Start, figure.End)?.Year;

        bool IsInTrippedScope(FiledFigure figure) =>
            ScopesOf(figure).Any(trippedLines.Contains)
            || IsOnShareBasis(figure)
                && trippedShareYears.Contains((figure.Accession, FiscalYearOf(figure).Value));

        // A tag no line lists is a line of its own.
        IEnumerable<(string Accession, int Year, string Line)> ScopesOf(FiledFigure figure) =>
            LinesOf(figure)
                .DefaultIfEmpty($"{figure.Taxonomy}:{figure.Tag}")
                .Select(line => (figure.Accession, FiscalYearOf(figure).Value, line));

        // The span's own count decides where the filing states one, moved or not.
        bool IsOnRestatedInterimShares(FiledFigure figure)
        {
            if (!IsOnShareBasis(figure))
                return false;
            var counts = interimShareCounts[figure.Accession]
                .Where(count => IsNear(count.Start, figure.Start) && IsNear(count.End, figure.End))
                .ToList();
            return counts.Count > 0
                ? counts.Exists(IsRestated)
                : restatedShareYears.Contains((figure.Accession, FiscalYearOf(figure).Value));
        }

        bool IsRestated(FiledFigure figure) =>
            Shown(figure) is { } shown && !IsSameFigure(shown.Value, figure.Value);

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
                    : calendar.Resolve(period.Start, period.End);
                if (
                    label != null
                    && (!figure.IsAnnualReport || label.Value.Period == SecFiscalPeriod.FullYear)
                )
                    // SEC labels some annual reports Q4. A quarter such a report holds back stays there:
                    // under the full year readers would promote it to the fourth quarter.
                    return
                        IsInterim(figure) && LabelOfFiling(figure) is { Period: SecFiscalPeriod.Q4 }
                        ? (label.Value.Year, SecFiscalPeriod.Q4)
                        : label;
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

        bool IsSuspect(FiledFigure figure) => IsSuspectFigure(figure) || IsOnRestatedShares(figure);

        bool IsSuspectFigure(FiledFigure figure) =>
            Shown(figure) is { } shown
            && (IsSuspectMove(shown.Value, figure.Value) || RepeatsAnotherPeriod(figure, shown));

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
                    before[f] == OwnLabel(figure, report.Accession)
                    && IsBalance(f) == IsBalance(figure)
                    && IsYear(f) == IsYear(figure)
                    && IsNear(f.End, figure.End)
                    && IsNear(f.Start, figure.Start)
                )
                .MaxBy(f =>
                    (
                        f.End,
                        IsInterim(figure) ? f.IsPeriodicReport : f.IsAnnualReport,
                        f.Filed,
                        f.Accession
                    )
                );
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
            IsOnShareBasis(figure)
            && OwnReport(figure) is { } report
            && restatedShareCounts.Contains((figure.Accession, report.End));

        (DateOnly Filed, string Accession, DateOnly End)? OwnReport(FiledFigure figure) =>
            IsInterim(figure) ? InterimReport(figure.End) : AnnualReport(figure);

        (DateOnly Filed, string Accession, DateOnly End)? InterimReport(DateOnly end)
        {
            if (!interimReportByEnd.TryGetValue(end, out var report))
                interimReportByEnd[end] = report = interimReports
                    .Where(candidate => IsNear(candidate.End, end))
                    .Select(candidate => ((DateOnly, string, DateOnly)?)candidate)
                    .FirstOrDefault();
            return report;
        }

        (DateOnly Filed, string Accession, DateOnly End)? AnnualReport(FiledFigure figure) =>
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

    private static (int Year, SecFiscalPeriod Period)? LabelOfFiling(FiledFigure figure) =>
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

    private static bool IsWeightedShareCount(FiledFigure figure) =>
        LinesOf(figure).Any(WeightedShareLines.Contains);

    private static bool IsOnShareBasis(FiledFigure figure) =>
        FactSplitBasis.Classify(figure.Taxonomy, figure.Tag, figure.Unit) != FactSplitKind.None;

    // A discrete quarter or a six- or nine-month span.
    private static bool IsInterim(FiledFigure figure) =>
        Days(figure)
            is >= FiscalPeriodSpanDays.MinQuarter
                and <= FiscalPeriodSpanDays.MaxQuarter
                or >= FiscalPeriodSpanDays.MinHalfYear
                and <= FiscalPeriodSpanDays.MaxHalfYear
                or >= FiscalPeriodSpanDays.MinNineMonths
                and <= FiscalPeriodSpanDays.MaxNineMonths;

    private static bool IsYear(FiledFigure figure) =>
        Days(figure) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    private static bool IsNear(DateOnly left, DateOnly right) =>
        Math.Abs(left.DayNumber - right.DayNumber) <= SameYearEndDays;
}
