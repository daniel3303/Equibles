using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.FiscalPeriods;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Uses a reported annual span or exact-period filing metadata before current metadata. A company with
/// no current metadata takes the calendars its annual reports agree on (<see cref="AnnualReportEvidence"/>),
/// for its full years and balances alone: a shorter span keeps the label it has without them, since most
/// of the quarters they would place have no report of their own to judge the figure against.
/// </summary>
public sealed class HistoricalFiscalCalendar(
    IReadOnlyCollection<(DateOnly Start, DateOnly End)> annualPeriods,
    IReadOnlyCollection<ParsedFiscalYearEnd> reportedYearEnds,
    int? currentMonth,
    int? currentDay,
    bool requiresHistoricalEvidence = false,
    IReadOnlyList<FiscalCalendarEra> eras = null,
    bool yearEndFromReports = false
)
{
    public bool RequiresHistoricalEvidence { get; } = requiresHistoricalEvidence;

    /// <summary>Whether part of the history is placed by calendars read from the annual reports.</summary>
    public bool HasEras => eras is { Count: > 0 };

    private bool KeepsLabel(DateOnly start, DateOnly end) =>
        (yearEndFromReports || HasEras)
        && end.DayNumber - start.DayNumber
            is not (0 or (>= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual));

    // After a calendar change, the newest annual span that already ends on the current calendar shows the change is
    // done, so a period starting after it follows that calendar. A fund that files only N-CSR, N-CSRS and prospectuses
    // states no year end anywhere else, and its every later fact was refused (Ellington Credit's NAV per share after
    // its March 2025 annual report).
    private readonly DateOnly? adoptedAfter = AdoptedAfter(
        annualPeriods,
        currentMonth,
        currentDay,
        requiresHistoricalEvidence
    );

    public bool HasEvidence(DateOnly start, DateOnly end) =>
        annualPeriods.Any(period => start >= period.Start && end <= period.End)
        || reportedYearEnds.Any(observation => Applies(observation, start, end));

    public bool RefusesCalendar(DateOnly start, DateOnly end)
    {
        var annualEnds = annualPeriods
            .Where(p => start >= p.Start && end <= p.End)
            .Select(p => p.End)
            .Distinct()
            .ToArray();
        if (annualEnds.Length > 0 || KeepsLabel(start, end))
            return annualEnds.Length > 1;
        var calendars = reportedYearEnds
            .Where(p => Applies(p, start, end))
            .Select(p => (p.Month, p.Day))
            .Distinct()
            .Count();
        return calendars > 1
            || (RequiresHistoricalEvidence && calendars == 0 && !FollowsAdoptedCalendar(start));
    }

    /// <summary>Whether two calendars claim the period, as opposed to none being known for it.</summary>
    public bool IsContradicted(DateOnly start, DateOnly end)
    {
        var annualEnds = annualPeriods
            .Where(p => start >= p.Start && end <= p.End)
            .Select(p => p.End)
            .Distinct()
            .Count();
        return annualEnds > 1
            || annualEnds == 0
                && reportedYearEnds
                    .Where(p => Applies(p, start, end))
                    .Select(p => (p.Month, p.Day))
                    .Distinct()
                    .Count() > 1;
    }

    /// <summary>Whether an annual span ends on the given year end, within 14 days for 52/53-week years.</summary>
    public static bool EndsOnCalendar(DateOnly annualEnd, int? month, int? day)
    {
        if (month is not { } m || day is not { } d || m is < 1 or > 12 || d is < 1 or > 31)
            return false;
        return new[] { annualEnd.Year - 1, annualEnd.Year, annualEnd.Year + 1 }
            .Where(year => year is >= 1 and <= 9999)
            .Any(year =>
                Math.Abs(
                    new DateOnly(year, m, Math.Min(d, DateTime.DaysInMonth(year, m))).DayNumber
                        - annualEnd.DayNumber
                ) <= 14
            );
    }

    private static DateOnly? AdoptedAfter(
        IReadOnlyCollection<(DateOnly Start, DateOnly End)> annualPeriods,
        int? month,
        int? day,
        bool requiresHistoricalEvidence
    )
    {
        if (!requiresHistoricalEvidence || annualPeriods.Count == 0)
            return null;
        var newest = annualPeriods.Max(period => period.End);
        return EndsOnCalendar(newest, month, day) ? newest : null;
    }

    private bool FollowsAdoptedCalendar(DateOnly start) =>
        adoptedAfter is { } after && start > after;

    public string Fingerprint { get; } =
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        "|",
                        new[]
                        {
                            FormattableString.Invariant(
                                $"{currentMonth}:{currentDay}:{requiresHistoricalEvidence}"
                            ),
                        }
                            // A calendar adopted after the newest annual span places facts that were refused, so
                            // it re-arms their import.
                            .Concat(
                                AdoptedAfter(
                                    annualPeriods,
                                    currentMonth,
                                    currentDay,
                                    requiresHistoricalEvidence
                                )
                                    is { } adopted
                                    ?
                                    [
                                        $"C:{adopted.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
                                    ]
                                    : Array.Empty<string>()
                            )
                            .Concat(
                                annualPeriods
                                    .Distinct()
                                    .OrderBy(p => p.Start)
                                    .ThenBy(p => p.End)
                                    .Select(p =>
                                        $"A:{p.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{p.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
                                    )
                            )
                            .Concat(
                                reportedYearEnds
                                    .Select(p => (p.PeriodStart, p.PeriodEnd, p.Month, p.Day))
                                    .Distinct()
                                    .OrderBy(p => p.PeriodEnd)
                                    .ThenBy(p => p.PeriodStart)
                                    .ThenBy(p => p.Month)
                                    .ThenBy(p => p.Day)
                                    .Select(p =>
                                        FormattableString.Invariant(
                                            $"F:{p.PeriodStart:yyyy-MM-dd}:{p.PeriodEnd:yyyy-MM-dd}:{p.Month}:{p.Day}"
                                        )
                                    )
                            )
                            .Concat(
                                (eras ?? []).Select(era =>
                                    FormattableString.Invariant(
                                        $"E:{era.From:yyyy-MM-dd}:{era.To:yyyy-MM-dd}:{era.Month}:{era.Day}"
                                    )
                                )
                            )
                            // Shorter spans are labelled otherwise once a source states the same year end.
                            .Concat(yearEndFromReports ? ["R"] : Array.Empty<string>())
                    )
                )
            )
        );

    public (int Year, SecFiscalPeriod Period)? Resolve(DateOnly start, DateOnly end) =>
        Resolve(start, end, filingsOnly: KeepsLabel(start, end));

    /// <summary>The place of the period a whole filing covers, a quarter included.</summary>
    public (int Year, SecFiscalPeriod Period)? ResolveFiling(DateOnly start, DateOnly end) =>
        Resolve(start, end, filingsOnly: false);

    /// <summary>
    /// The label the stored annual reports alone give a period, as before any year end is recorded or
    /// read from them.
    /// </summary>
    public (int Year, SecFiscalPeriod Period)? ResolveFromFilings(DateOnly start, DateOnly end) =>
        Resolve(start, end, filingsOnly: true);

    private (int Year, SecFiscalPeriod Period)? Resolve(
        DateOnly start,
        DateOnly end,
        bool filingsOnly
    )
    {
        var annualEnds = annualPeriods
            .Where(period => start >= period.Start && end <= period.End)
            .Select(period => period.End)
            .Distinct()
            .ToArray();
        if (annualEnds.Length > 1)
            return null;
        if (annualEnds.Length == 1)
            return ReportedFiscalPeriodResolver.Resolve(
                start,
                end,
                annualEnds[0].Month,
                annualEnds[0].Day,
                classifyInterimInstants: true
            );

        if (filingsOnly)
            return null;

        var sourceCalendars = reportedYearEnds
            .Where(observation => Applies(observation, start, end))
            .Select(observation => (observation.Month, observation.Day))
            .Distinct()
            .ToArray();
        if (sourceCalendars.Length > 1)
            return null;
        if (
            sourceCalendars.Length == 0
            && RequiresHistoricalEvidence
            && !FollowsAdoptedCalendar(start)
        )
            return null;
        var (month, day) =
            sourceCalendars.Length == 1
                ? ((int?)sourceCalendars[0].Month, (int?)sourceCalendars[0].Day)
            : currentMonth == null && EraOf(start, end) is { } era ? (era.Month, era.Day)
            : (currentMonth, currentDay);
        return ReportedFiscalPeriodResolver.Resolve(
            start,
            end,
            month,
            day,
            classifyInterimInstants: true
        );
    }

    // A period that crosses from one calendar into the next, or that two of them hold, has none.
    private FiscalCalendarEra EraOf(DateOnly start, DateOnly end)
    {
        var holding = (eras ?? []).Where(era => start >= era.From && end <= era.To).ToArray();
        return holding.Length == 1 ? holding[0] : null;
    }

    private static bool Applies(ParsedFiscalYearEnd observation, DateOnly start, DateOnly end) =>
        observation.PeriodEnd == end
        || (start >= observation.PeriodStart && end <= observation.PeriodEnd);
}
