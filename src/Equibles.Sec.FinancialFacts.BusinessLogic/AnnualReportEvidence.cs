using Equibles.CommonStocks.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.FiscalPeriods;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// One consolidated figure an annual report states; a balance starts on the day it ends. An
/// amendment says whose figures a year holds, never when the company's year ends.
/// </summary>
public sealed record AnnualReportFigure(
    string Tag,
    string Unit,
    DateOnly Start,
    DateOnly End,
    decimal Value,
    string Accession,
    DateOnly Filed,
    bool IsAmendment = false
);

/// <summary>
/// The dates one fiscal calendar holds for. A side no other calendar closes a year on stays open
/// (<see cref="DateOnly.MinValue"/>, <see cref="DateOnly.MaxValue"/>).
/// </summary>
public sealed record FiscalCalendarEra(DateOnly From, DateOnly To, int Month, int Day);

/// <summary>
/// The fiscal calendar a company's annual reports state, for a company no source records a year end
/// for (one that left the market before its company record was read). Two reports have to agree on a
/// year end, each judged by the year it reports: its latest-ending full-year span not after its
/// filing date. The years it repeats beside it only contradict.
/// </summary>
public sealed class AnnualReportEvidence(IReadOnlyCollection<AnnualReportFigure> figures)
{
    public static readonly AnnualReportEvidence None = new([]);

    private const string Assets = "Assets";
    private const string OperatingCashFlow = "NetCashProvidedByUsedInOperatingActivities";

    private static readonly HashSet<string> IncomeTags =
    [
        "NetIncomeLoss",
        "ProfitLoss",
        "OperatingIncomeLoss",
        "Revenues",
        "SalesRevenueNet",
        "RevenueFromContractWithCustomerExcludingAssessedTax",
    ];

    /// <summary>The tags <see cref="StatesAnotherCompany"/> compares.</summary>
    public static readonly IReadOnlyCollection<string> ComparedTags =
    [
        Assets,
        OperatingCashFlow,
        .. IncomeTags,
    ];

    // An annual report is due within months of its year end; a first report filed later than this
    // is a comparative of a year the company never reported itself.
    private const int OwnReportWithinDays = 485;

    // A figure restated for the same company stays within twice the first one; a rescaled one is
    // the same figure in another unit.
    private const decimal AnotherCompanyRatio = 2m;
    private const decimal ScaleTolerance = 0.03m;
    private static readonly decimal[] Scales = [1_000m, 1_000_000m, 0.001m, 0.000001m];

    private readonly List<AnnualReportFigure> years =
    [
        .. figures.Where(figure =>
            !figure.IsAmendment
            && figure.End.DayNumber - figure.Start.DayNumber
                is >= FiscalPeriodSpanDays.MinAnnual
                    and <= FiscalPeriodSpanDays.MaxAnnual
            && !string.IsNullOrWhiteSpace(figure.Accession)
            // A span ending after its filing date is a schedule for a later year.
            && (figure.Filed == default || figure.End <= figure.Filed)
        ),
    ];

    public AnnualReportEvidence With(AnnualReportEvidence other) =>
        new([.. Figures.Concat(other.Figures).Distinct()]);

    private IReadOnlyCollection<AnnualReportFigure> Figures { get; } = figures;

    /// <summary>
    /// The one year end every full-year span of the annual reports closes on; null where fewer than
    /// two reports state it, where one closes elsewhere, or where <see cref="StatesAnotherCompany"/>.
    /// </summary>
    public (int Month, int Day)? YearEnd()
    {
        var own = OwnYears();
        if (own.Select(year => year.End).Distinct().Count() < 2 || StatesAnotherCompany())
            return null;
        var yearEnd = YearEndOf(own[^1].End);
        return years.TrueForAll(year => ClosesOn(year.End, yearEnd)) ? yearEnd : null;
    }

    /// <summary>
    /// The calendars of a company whose annual reports close on several year ends, each from two
    /// agreeing reports in a row; empty where <see cref="YearEnd"/> answers or nothing agrees. A
    /// calendar whose first or last year shares its number with a year closing elsewhere is left
    /// out: one fiscal year cannot hold both, and the filings' own labels keep them apart.
    /// </summary>
    public IReadOnlyList<FiscalCalendarEra> Eras()
    {
        if (YearEnd() != null || StatesAnotherCompany())
            return [];

        var runs = new List<List<(DateOnly Start, DateOnly End)>>();
        foreach (var year in OwnYears())
        {
            if (
                runs.Count > 0
                && runs[^1][^1].End is var last
                && ClosesOn(year.End, YearEndOf(last))
            )
                runs[^1].Add(year);
            else
                runs.Add([year]);
        }
        return
        [
            .. runs.Where(run => run.Select(year => year.End).Distinct().Count() > 1)
                .Select(EraOf)
                .Where(era => era != null),
        ];
    }

    private FiscalCalendarEra EraOf(List<(DateOnly Start, DateOnly End)> run)
    {
        var yearEnd = YearEndOf(run[^1].End);
        var elsewhere = years
            .Select(year => year.End)
            .Where(end => !ClosesOn(end, yearEnd))
            .ToHashSet();
        var numbers = elsewhere.Select(end => FiscalYearOf(end, YearEndOf(end))).ToHashSet();
        if (
            numbers.Contains(FiscalYearOf(run[0].End, yearEnd))
            || numbers.Contains(FiscalYearOf(run[^1].End, yearEnd))
        )
            return null;
        return new FiscalCalendarEra(
            elsewhere.Any(end => end <= run[0].End)
                ? run.Min(year => year.Start)
                : DateOnly.MinValue,
            elsewhere.Any(end => end > run[^1].End) ? run[^1].End : DateOnly.MaxValue,
            yearEnd.Month,
            yearEnd.Day
        );
    }

    /// <summary>
    /// Whether a later annual report gives a year the company already reported as another company's:
    /// a shell and the business that merged into it, or a predecessor's year beside its successor's.
    /// Total assets more than twice apart say so, and operating cash flow does together with an income
    /// line of the same report and year. Placed in its own year, that figure would replace the
    /// company's own, so such a company keeps the labels its filings give.
    /// </summary>
    public bool StatesAnotherCompany()
    {
        var cashFlows = new HashSet<(string Accession, DateOnly End)>();
        var income = new HashSet<(string Accession, DateOnly End)>();
        foreach (
            var stated in Figures
                .Where(IsCompared)
                .GroupBy(figure => (figure.Tag, figure.Unit, figure.Start, figure.End))
        )
        {
            var first = stated.MinBy(figure => (figure.Filed, figure.Accession));
            if (first.Filed.DayNumber - first.End.DayNumber > OwnReportWithinDays)
                continue;
            foreach (var later in stated.Where(figure => figure.Filed > first.Filed))
            {
                if (!IsAnotherCompanys(first.Value, later.Value))
                    continue;
                if (stated.Key.Tag == Assets)
                    return true;
                (stated.Key.Tag == OperatingCashFlow ? cashFlows : income).Add(
                    (later.Accession, later.End)
                );
            }
        }
        return cashFlows.Overlaps(income);
    }

    private static bool IsCompared(AnnualReportFigure figure) =>
        figure.End.DayNumber - figure.Start.DayNumber is var days
        && (
            figure.Tag == Assets
                ? days == 0
                : days is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual
                    && (figure.Tag == OperatingCashFlow || IncomeTags.Contains(figure.Tag))
        );

    private static bool IsAnotherCompanys(decimal own, decimal later)
    {
        var (smaller, larger) = (
            Math.Min(Math.Abs(own), Math.Abs(later)),
            Math.Max(Math.Abs(own), Math.Abs(later))
        );
        return smaller != 0m
            && larger >= AnotherCompanyRatio * smaller
            && !Array.Exists(
                Scales,
                scale => Math.Abs(Math.Abs(later / own) / scale - 1m) < ScaleTolerance
            );
    }

    // One year per report, oldest first.
    private List<(DateOnly Start, DateOnly End)> OwnYears() =>
        [
            .. years
                .GroupBy(year => year.Accession)
                .Select(report =>
                {
                    var end = report.Max(year => year.End);
                    return (
                        Start: report.Where(year => year.End == end).Min(year => year.Start),
                        End: end
                    );
                })
                .Distinct()
                .OrderBy(year => year.End)
                .ThenBy(year => year.Start),
        ];

    private static (int Month, int Day) YearEndOf(DateOnly end)
    {
        var (month, day) = FiscalCalendar.RecordedYearEnd(end.Month, end.Day);
        return (month, day ?? end.Day);
    }

    private static bool ClosesOn(DateOnly end, (int Month, int Day) yearEnd) =>
        HistoricalFiscalCalendar.EndsOnCalendar(end, yearEnd.Month, yearEnd.Day);

    private static int FiscalYearOf(DateOnly end, (int Month, int Day) yearEnd) =>
        ReportedFiscalPeriodResolver.Resolve(end, end, yearEnd.Month, yearEnd.Day)?.Year
        ?? end.Year;
}
