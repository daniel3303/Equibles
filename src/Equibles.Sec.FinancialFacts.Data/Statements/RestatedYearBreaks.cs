using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The years of an annual series whose change from the year before them compares two bases, because a
/// later annual report restates one of the two (<see cref="LaterReportRevenue"/>): the year of a business
/// since sold beside one that still holds it. The change stands where one report states both years as
/// shown, and where the restatement is too small to move it. A change over several years compares two
/// bases when it crosses one of these years, whichever years it starts and ends in.
/// </summary>
public static class RestatedYearBreaks
{
    // Half the last digit a growth rate prints, in percent.
    private const decimal UnseenGrowthChange = 0.05m;

    // A small company's round millions are not a rounding of each other.
    private const decimal SameFigureShare = 0.005m;

    /// <summary>The first year on the far side of each break, as rows of <paramref name="shown"/>.</summary>
    /// <param name="shown">One issuer's series as shown, its restated years replaced; quarters are ignored.</param>
    /// <param name="filed">Each restated row of <paramref name="shown"/> with the figure the year's own report filed.</param>
    /// <param name="reports">The issuer's revenue facts as filed, those of the filings the restated rows come from among them.</param>
    public static List<FinancialFact> Find(
        IEnumerable<FinancialFact> shown,
        IReadOnlyDictionary<FinancialFact, decimal> filed,
        IEnumerable<FinancialFact> reports
    )
    {
        if (filed.Count == 0)
            return [];
        // A tag a filing states at two figures for one period states neither.
        var stated = reports
            .Where(f => f.PeriodType == FactPeriodType.Duration)
            .GroupBy(f =>
                (f.AccessionNumber, f.Unit, f.PeriodStart, f.PeriodEnd, f.FinancialConceptId)
            )
            .Where(tag => tag.Select(f => f.Value).Distinct().Count() == 1)
            .Select(tag => tag.First())
            .ToLookup(f => (f.AccessionNumber, f.Unit, f.PeriodStart, f.PeriodEnd), f => f.Value);
        return shown
            .Where(IsYear)
            .GroupBy(f => f.Unit)
            .Select(unit => unit.OrderBy(f => f.PeriodEnd).ThenBy(f => f.PeriodStart).ToList())
            .SelectMany(years =>
                years.Skip(1).Zip(years).Where(pair => !OneBasis(pair.First, pair.Second))
            )
            .Select(pair => pair.First)
            .ToList();

        bool OneBasis(FinancialFact year, FinancialFact before) =>
            !filed.ContainsKey(year) && !filed.ContainsKey(before)
            || RestatesBeside(year, before)
            || RestatesBeside(before, year)
            || SameGrowth(year, before);

        // The report that restates one year states the other as shown.
        bool RestatesBeside(FinancialFact restated, FinancialFact other) =>
            filed.ContainsKey(restated) && States(restated.AccessionNumber, other);

        bool States(string report, FinancialFact year) =>
            !string.IsNullOrEmpty(report)
            && (
                year.AccessionNumber == report
                || stated[(report, year.Unit, year.PeriodStart, year.PeriodEnd)]
                    .Any(value => IsSameFigure(value, year.Value))
            );

        bool SameGrowth(FinancialFact year, FinancialFact before) =>
            Growth(Filed(year), Filed(before)) is { } own
            && Growth(year.Value, before.Value) is { } later
            && Math.Abs(later - own) < UnseenGrowthChange;

        decimal Filed(FinancialFact year) => filed.GetValueOrDefault(year, year.Value);
    }

    // Between positive figures only: a year first filed at zero has no growth to compare with.
    private static decimal? Growth(decimal value, decimal before) =>
        value > 0m && before > 0m ? (value - before) / before * 100m : null;

    private static bool IsSameFigure(decimal left, decimal right) =>
        left == right
        || GrossProfitMistag.SameFigure(left, right)
            && Math.Abs(left - right)
                <= Math.Max(Math.Abs(left), Math.Abs(right)) * SameFigureShare;

    private static bool IsYear(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.FullYear
        && fact.PeriodType == FactPeriodType.Duration
        && fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
            is >= FiscalPeriodSpanDays.MinAnnual
                and <= FiscalPeriodSpanDays.MaxAnnual;
}
