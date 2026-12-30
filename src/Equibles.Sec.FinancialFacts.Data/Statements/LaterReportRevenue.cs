using System.Globalization;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using ConceptRef = Equibles.Sec.FinancialFacts.Data.Statements.FinancialConceptAliases.ConceptRef;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The annual revenue a later annual report restates under another tag. The revenue alias ranks its
/// tags, so an older report's figure under a better-ranked one outranks the comparative a newer report
/// presents: a listed shell's zero over the revenue of the company that merged into it, or a year
/// that still holds a business since sold. The newest annual report whose own income statement proves
/// the comparative states the year: the figure is the cell of the row that statement presents as
/// revenue (<see cref="HeadlineRevenue"/>), for the identical start, end and unit.
/// <para>
/// It replaces rows already picked, after quarters are worked out from them. The quarters of a
/// restated year stay on the basis of their own reports, so one taken off the restated figure would
/// mix two. A reader of a past day passes only what was filed by that day.
/// </para>
/// </summary>
public static class LaterReportRevenue
{
    /// <summary>
    /// The facts that could replace a year in <paramref name="shown"/>, whose filings' statements the
    /// caller loads for <see cref="Replace"/>; empty where no statement can change the answer.
    /// <paramref name="stated"/> is the alias's facts, every fiscal stamp included, since a report
    /// stamps its comparatives into its own year.
    /// </summary>
    public static List<FinancialFact> Candidates(
        IEnumerable<FinancialFact> shown,
        IEnumerable<FinancialFact> stated
    )
    {
        var later = stated
            .Where(f => IsYear(f) && FinancialFactSourcePriority.IsAnnualPeriodicForm(f.Form))
            .Where(f => !string.IsNullOrEmpty(f.AccessionNumber))
            .ToLookup(PeriodOf);
        return shown
            .Where(IsYear)
            .Select(year =>
                later[PeriodOf(year)].Where(f => f.FiledDate > year.FiledDate).ToList() is { } filed
                && filed.Exists(f =>
                    f.FinancialConceptId != year.FinancialConceptId && f.Value != year.Value
                )
                    ? filed
                    : []
            )
            .SelectMany(filed => filed)
            .ToList();
    }

    /// <summary>
    /// <paramref name="shown"/> with each year the newest proven report restates under another tag
    /// replaced by that report's figure, under the fiscal stamp the year is shown with. A bank's summed
    /// top line (<see cref="BankTopLine"/>) keeps its measure, and one tag's own restatements keep the
    /// series' order.
    /// </summary>
    public static List<FinancialFact> Replace(
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<FinancialFact> candidates,
        IReadOnlyDictionary<Guid, ConceptRef> conceptsById,
        IEnumerable<PresentedIncomeStatement> statements
    )
    {
        var headlines = statements
            .GroupBy(statement => (statement.EquityIssuerId, statement.AccessionNumber))
            .Select(filing => (filing.Key, Headline: HeadlineOf(filing)))
            .Where(filing => filing.Headline.Row != null)
            .ToDictionary(filing => filing.Key, filing => filing.Headline);
        var proven = candidates
            .Where(f =>
                headlines.TryGetValue((f.EquityIssuerId, f.AccessionNumber), out var headline)
                && conceptsById.TryGetValue(f.FinancialConceptId, out var concept)
                && FilerStatementLines.ConceptOf(headline.Row) is { } row
                && (row.Taxonomy, row.Tag) == (concept.Taxonomy, concept.Tag)
                && IsOwnCell(f, headline.Statement, headline.Row)
            )
            .ToLookup(PeriodOf);
        var stated = candidates.ToLookup(PeriodOf);
        return [.. shown.Select(year => IsYear(year) ? Restated(year) ?? year : year)];

        FinancialFact Restated(FinancialFact year)
        {
            var later = proven[PeriodOf(year)]
                .Where(f => f.FiledDate > year.FiledDate)
                .OrderByDescending(f => f.FiledDate)
                .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                .FirstOrDefault();
            if (
                later == null
                || later.FinancialConceptId == year.FinancialConceptId
                || later.Value == year.Value
                // A nil line in a later report is no restated revenue.
                || later.Value == 0m
            )
                return null;
            // A report that states the shown figure too restates nothing: it presents two measures (a
            // brewer's sales before and after excise tax), and the series keeps the one it shows. A zero
            // beside a presented revenue is no measure of it.
            return
                year.Value != 0m
                && stated[PeriodOf(year)]
                    .Any(f => f.AccessionNumber == later.AccessionNumber && f.Value == year.Value)
                ? null
                : later.Restamped(year.FiscalYear, year.FiscalPeriod);
        }
    }

    /// <summary>
    /// <paramref name="rows"/> with the worked-out fourth quarter of each year in
    /// <paramref name="restated"/> marked <see cref="FinancialFact.AsFirstFiled"/>, where the year's own
    /// report and the quarters of that day prove it (<see cref="FourthQuarterProof.AsFirstFiled"/>): it was
    /// worked out before the year was replaced. One the company's releases do not pass
    /// (<see cref="FirstFiledReleaseChecks.Passes"/>) keeps its figure without the mark.
    /// <paramref name="stated"/> is the alias's facts, every fiscal stamp included.
    /// </summary>
    public static List<FinancialFact> MarkFirstFiledQuarters(
        IEnumerable<FinancialFact> rows,
        IReadOnlyCollection<FinancialFact> restated,
        IReadOnlyCollection<FinancialFact> stated,
        FirstFiledReleaseChecks firstFiled
    ) =>
        [
            .. rows.Select(row =>
                row is { FiscalPeriod: SecFiscalPeriod.Q4, WorkedOutFrom: not null }
                && !row.AsFirstFiled
                && restated.Any(year =>
                    year.PeriodEnd == row.PeriodEnd
                    && year.PeriodStart <= row.PeriodStart
                    && year.Unit == row.Unit
                )
                && FourthQuarterProof.AsFirstFiled(row, stated) is { } first
                && firstFiled.Passes(first)
                    ? row.MarkedAsFirstFiled()
                    : row
            ),
        ];

    // The filing's first income statement; a filer without a separate one presents its revenue at the
    // top of the statement of comprehensive income.
    private static (ReportedStatementPayload Statement, ReportedStatementRow Row) HeadlineOf(
        IEnumerable<PresentedIncomeStatement> filing
    )
    {
        var statement = filing
            .Where(s =>
                s.Kind is ReportedStatementKind.Income or ReportedStatementKind.ComprehensiveIncome
            )
            .OrderBy(s => s.Kind)
            .ThenBy(s => s.Position)
            .Select(s => s.Payload)
            .FirstOrDefault();
        return (statement, HeadlineRevenue.Find(statement));
    }

    // The row's cell for the fact's exact period, as a comparative: the statement also states a later year.
    // The cell is the fact's own within half of the last digit the row prints.
    private static bool IsOwnCell(
        FinancialFact fact,
        ReportedStatementPayload statement,
        ReportedStatementRow row
    ) =>
        OffStatementFigures.ColumnFor(statement, fact.PeriodStart, fact.PeriodEnd) is { } index
        && statement.Columns[index] is { Scale: { } scale and > 0 } column
        && !StatesOtherWeeks(column, fact)
        && string.Equals(column.Currency, fact.Unit, StringComparison.OrdinalIgnoreCase)
        && index < row.Values.Count
        && row.Values[index] is { } value
        && Math.Abs(value * scale - fact.Value) <= scale * PrintedStep(row) / 2m
        && statement.Columns.Exists(other => other.PeriodEnd > fact.PeriodEnd);

    // Decimals a row prints narrow its cells; round figures never widen them past the column's scale.
    private static decimal PrintedStep(ReportedStatementRow row)
    {
        var step = 1m;
        while (step > SmallestPrintedStep && row.Values.Exists(value => (value ?? 0m) % step != 0m))
            step /= 10m;
        return step;
    }

    private const decimal SmallestPrintedStep = 0.000001m;

    // The column matcher allows days a length in months cannot tell; a length in weeks tells a year of
    // 52 from one of 53.
    private static bool StatesOtherWeeks(ReportedStatementColumn column, FinancialFact fact) =>
        column.Duration?.Split(' ') is [var count, "Weeks", ..]
        && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var weeks)
        && weeks
            != (int)Math.Round((fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber + 1) / 7m);

    private static bool IsYear(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.FullYear
        && fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && fact.FinancialConceptId != BankTopLine.ConceptId
        && fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber
            is >= FiscalPeriodSpanDays.MinAnnual
                and <= FiscalPeriodSpanDays.MaxAnnual;

    private static (Guid, DateOnly, DateOnly, string) PeriodOf(FinancialFact fact) =>
        (fact.EquityIssuerId, fact.PeriodStart, fact.PeriodEnd, fact.Unit);
}
