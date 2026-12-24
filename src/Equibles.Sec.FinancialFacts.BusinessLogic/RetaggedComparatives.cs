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
/// states it. A comparative the filings' labels already put beside the own report's is not held back.
/// </summary>
public static class RetaggedComparatives
{
    // As ReportedFiscalPeriodResolver: two dates this close name one fiscal year end.
    private const int SameYearEndDays = 14;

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
        var filings = figures
            .Where(figure => figure.End <= figure.Filed)
            .GroupBy(figure => figure.Accession)
            .Select(filing => (Accession: filing.Key, Period: PeriodOf(filing)))
            .Where(filing => filing.Period != null)
            .ToDictionary(filing => filing.Accession, filing => filing.Period.Value);
        var ownReports = figures
            .Where(figure => figure.IsAnnualReport && IsYear(figure) && figure.End <= figure.Filed)
            .GroupBy(figure => (figure.Filed, figure.Accession))
            .Select(report =>
                (report.Key.Filed, report.Key.Accession, End: report.Max(figure => figure.End))
            )
            .GroupBy(report => report.End)
            .ToDictionary(year => year.Key, year => year.Min());
        var own = ownReports.Values.Select(report => report.Accession).ToHashSet();
        var statedByReport = figures
            .Where(figure => own.Contains(figure.Accession))
            .SelectMany(figure => LinesOf(figure).Select(line => (Line: line, Figure: figure)))
            .ToLookup(stated => (stated.Figure.Accession, stated.Line), stated => stated.Figure);
        var reportedBalances = figures
            .Where(figure => figure.IsAnnualReport && IsBalance(figure))
            .SelectMany(figure => LinesOf(figure).Select(line => (line, figure.Unit, figure.End)))
            .ToHashSet();

        for (var index = 0; index < figures.Count; index++)
        {
            var figure = figures[index];
            if (
                (
                    IsBalance(figure)
                        ? IsOffTheYearEnd(figure) || IsRetagged(figure)
                        : IsYear(figure) && IsRetagged(figure)
                ) && LabelOf(figure) is { } label
            )
                held[index] = label;
        }
        return held;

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
                    return label;
            }
            return figure is { FilingYear: { } filingYear, FilingPeriod: { } filingPeriod }
                ? (filingYear, filingPeriod)
                : null;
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
                && !stated.Exists(f =>
                    (f.FilingYear, f.FilingPeriod) == (figure.FilingYear, figure.FilingPeriod)
                );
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

    private static bool IsYear(FiledFigure figure) =>
        figure.End.DayNumber - figure.Start.DayNumber
            is >= FiscalPeriodSpanDays.MinAnnual
                and <= FiscalPeriodSpanDays.MaxAnnual;

    private static bool IsNear(DateOnly left, DateOnly right) =>
        Math.Abs(left.DayNumber - right.DayNumber) <= SameYearEndDays;
}
