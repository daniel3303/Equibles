using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The year a European annual report states although some of its figures are dated later, such as a dividend
/// declared after the year.
/// </summary>
public sealed record EsefReportYear(DateOnly Start, DateOnly End)
{
    // A report of another period states a whole balance sheet or income statement later than its last full year.
    private const int LaterLinesOfAnotherPeriod = 5;

    /// <summary>
    /// The latest full year, ended by the filing day, that carries the statement itself: total assets on its last
    /// day and a profit or loss for exactly that period. Null when there is none, and when the later figures are
    /// themselves a statement, because the report then describes a later period.
    /// </summary>
    public static EsefReportYear Find(
        IEnumerable<ParsedXbrlFact> facts,
        string issuerLei,
        DateOnly filingDay
    )
    {
        var figures = OfIssuer(facts, issuerLei);
        var balanceDays = figures
            .Where(fact => fact.IsInstant && IsTotalAssets(fact))
            .Select(fact => fact.PeriodEnd)
            .ToHashSet();
        var year = figures
            .Where(fact =>
                fact.Tag == "ProfitLoss"
                && !fact.IsInstant
                && IsFullYear(fact.PeriodStart, fact.PeriodEnd)
                && fact.PeriodEnd <= filingDay
                && balanceDays.Contains(fact.PeriodEnd)
            )
            .Select(fact => new EsefReportYear(fact.PeriodStart, fact.PeriodEnd))
            .Distinct()
            .OrderByDescending(period => period.End)
            // A wrongly typed first day can leave a second profit on the same last day.
            .ThenByDescending(period =>
                figures.Count(fact =>
                    fact.PeriodStart == period.Start && fact.PeriodEnd == period.End
                )
            )
            .ThenBy(period => period.Start)
            .FirstOrDefault();
        return year != null && year.AllowsLater(figures) ? year : null;
    }

    public static bool IsFullYear(DateOnly start, DateOnly end) =>
        end.DayNumber - start.DayNumber is >= 350 and <= 380;

    /// <summary>
    /// Last day a report may publish figures for, or null to defer. This excludes later figures,
    /// including refusals and dimensions. It never establishes the report's period.
    /// </summary>
    public static DateOnly? FigureCutoff(DocumentType form, DateOnly periodEnd, DateOnly filingDay)
    {
        if (form?.IsEsef() != true)
            return null;
        var filed = Usable(filingDay) ? filingDay : (DateOnly?)null;
        if (form != DocumentType.EsefAnnualReport || !Usable(periodEnd))
            return filed;
        return filed < periodEnd ? filed : periodEnd;
    }

    internal static bool Usable(DateOnly day) =>
        day != DateOnly.MinValue && day != DateOnly.MaxValue;

    /// <summary>The figures that end by the last day, whatever their dimensions; the later ones are not published.</summary>
    public static List<ParsedXbrlFact> EndingBy(
        IEnumerable<ParsedXbrlFact> facts,
        DateOnly lastDay
    ) => facts.Where(fact => fact.PeriodEnd <= lastDay).ToList();

    // Only the group's own figures in the IFRS taxonomy, stated without a dimension, are evidence of a year.
    internal static List<ParsedXbrlFact> OfIssuer(
        IEnumerable<ParsedXbrlFact> facts,
        string issuerLei
    ) =>
        string.IsNullOrEmpty(issuerLei)
            ? []
            : facts
                .Where(fact =>
                    string.Equals(
                        fact.ConsolidatedLei,
                        issuerLei,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && fact.Dimensions.Count == 0
                    && !string.IsNullOrEmpty(fact.Unit)
                    && Uri.TryCreate(fact.Namespace, UriKind.Absolute, out var address)
                    && address.Scheme is "http" or "https"
                    && address.Host == "xbrl.ifrs.org"
                    && address.AbsolutePath.EndsWith("/ifrs-full", StringComparison.Ordinal)
                )
                .ToList();

    private bool AllowsLater(List<ParsedXbrlFact> figures)
    {
        var later = figures.Where(fact => fact.PeriodEnd > End).ToList();
        if (later.Any(fact => IsBalance(fact) && IsTotalAssets(fact)))
            return false;
        var counted = later.Where(fact => !IsDeclaredDividend(fact)).ToList();
        return counted
                .Where(IsBalance)
                .GroupBy(fact => fact.PeriodEnd)
                .All(day => DistinctLines(day) < LaterLinesOfAnotherPeriod)
            && DistinctLines(counted.Where(fact => !IsBalance(fact) && fact.PeriodStart > Start))
                < LaterLinesOfAnotherPeriod;
    }

    private static int DistinctLines(IEnumerable<ParsedXbrlFact> facts) =>
        facts.Select(fact => fact.Tag).Distinct(StringComparer.Ordinal).Count();

    // Some reports state a day as a period that starts and ends on it.
    private static bool IsBalance(ParsedXbrlFact fact) =>
        fact.IsInstant || fact.PeriodStart == fact.PeriodEnd;

    private static bool IsTotalAssets(ParsedXbrlFact fact) =>
        fact.Tag is "Assets" or "EquityAndLiabilities";

    private static bool IsDeclaredDividend(ParsedXbrlFact fact) =>
        fact.Tag.StartsWith(
            "DividendsProposedOrDeclaredBeforeFinancialStatementsAuthoris",
            StringComparison.Ordinal
        );
}
