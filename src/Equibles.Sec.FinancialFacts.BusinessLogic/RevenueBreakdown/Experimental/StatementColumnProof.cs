#nullable enable

using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Whether a filing's own statement states a figure for its exact span and currency.
/// <see cref="PresentedLine.Shows"/> compares only the period end and the amount, so a quarter or another
/// currency's figure of the same amount passes it.
/// </summary>
internal static partial class StatementColumnProof
{
    // A filer's start can be a few days off its weeks; less than half a week never reaches the next count.
    private const int WeeksSlackDays = 3;

    /// <summary>
    /// The figures of <paramref name="facts"/>, all of one filing and <paramref name="tag"/>, that a column of
    /// <paramref name="payload"/> states. A column that fits two spans names neither.
    /// </summary>
    public static IEnumerable<FinancialFact> StatedIn(
        ReportedStatementPayload payload,
        string tag,
        IReadOnlyCollection<FinancialFact> facts
    )
    {
        var row = payload.Rows.SingleOrDefault(r =>
            r.PresentationContext == null
            && !r.IsAbstract
            && r.Taxonomy == "us-gaap"
            && r.Concept == tag
            && r.Values.Any(value => value != null)
        );
        if (row == null)
            return [];
        return payload
            .Columns.Zip(row.Values)
            .Where(cell => cell.Second != null)
            .Select(cell =>
                facts.Where(fact => States(cell.First, cell.Second!.Value, fact)).ToList()
            )
            .Where(stated => stated.Count == 1)
            .Select(stated => stated[0]);
    }

    private static bool States(ReportedStatementColumn column, decimal shown, FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && !column.IsInstant
        && IsSpanOf(column, fact.PeriodStart, fact.PeriodEnd)
        // An unknown currency or scale is ambiguous, never the figure's.
        && string.Equals(column.Currency, fact.Unit, StringComparison.OrdinalIgnoreCase)
        && column.Scale is > 0 and var scale
        && Math.Abs(Math.Abs(shown) * scale - Math.Abs(fact.Value)) * 2 <= scale;

    /// <summary>
    /// Whether a span is the one the column names. SEC names a 52- or 53-week year "12 Months Ended", so months
    /// read as the statements' own matcher reads them; a column that counts weeks is held to that count.
    /// </summary>
    public static bool IsSpanOf(ReportedStatementColumn column, DateOnly start, DateOnly end)
    {
        if (!OffStatementFigures.IsPeriodOf(column, start, end))
            return false;
        var weeks = Weeks().Match(column.Duration);
        return !weeks.Success
            || Math.Abs(
                int.Parse(weeks.Groups[1].Value, CultureInfo.InvariantCulture) * 7
                    - (end.DayNumber - start.DayNumber + 1)
            ) <= WeeksSlackDays;
    }

    [GeneratedRegex(@"(\d+)\s+Week", RegexOptions.IgnoreCase)]
    private static partial Regex Weeks();
}
