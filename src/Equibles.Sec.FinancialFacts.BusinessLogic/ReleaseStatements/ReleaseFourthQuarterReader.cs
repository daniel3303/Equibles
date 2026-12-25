using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>
/// The fourth quarter's earnings per share as a year-end release states them, beside the full-year
/// figures of the same rows. Every amount is as printed, at the release's own scale.
/// </summary>
/// <param name="Income">The line whose amount is the basic figure times the basic share count.</param>
/// <param name="SourceLine">Line of the release text the quoted row stands on (1-based).</param>
/// <param name="SourceRow">The diluted row as the release prints it, else the basic one.</param>
public sealed record ReleaseFourthQuarter(
    DateOnly PeriodEnd,
    decimal BasicEps,
    decimal? DilutedEps,
    decimal YearBasicEps,
    decimal? YearDilutedEps,
    decimal Income,
    decimal YearIncome,
    int SourceLine,
    string SourceRow
);

/// <summary>
/// Reads the fourth quarter's earnings per share from a release's income statement, with no model. The
/// statement has to print a three-months and a full-year column that end on the same day, side by side
/// or in two tables with the same lines, and the basic figure times the basic share count has to give
/// one of its income lines in both columns: that proves the row, its columns and its scale. Whatever is
/// adjusted, partial, per unit or stated twice at different values is not read.
/// </summary>
public static partial class ReleaseFourthQuarterReader
{
    // A year-end release comes before the annual report is due; a later one reports a later quarter.
    private const int MaxDaysAfterYearEnd = 130;

    private static readonly decimal[] Ratios = [1m, 0.001m, 1_000m, 0.000001m, 1_000_000m];

    [GeneratedRegex(
        @"\b(three|3)[\s-]+months?|\bquarters?\s*ended|\b(thirteen|fourteen|13|14)[\s-]+weeks?|\bfourth\s+quarter\b",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex QuarterPattern();

    [GeneratedRegex(
        @"\b(twelve|12)[\s-]+months?|\byears?\s*ended|\b(52|53)[\s-]+weeks?|\bfifty[\s-]+(two|three)[\s-]+weeks?|\b(full|fiscal)\s+year",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex YearSpanPattern();

    // A span of several quarters, or no span of its own.
    [GeneratedRegex(
        @"\b(one|two|four|five|six|seven|eight|nine|ten|eleven|[1245-9]|10|11)[\s-]+months?|\b(2[5-8]|39|4[01]|twenty[\s-]+(five|six|seven|eight)|thirty[\s-]+nine|forty([\s-]+one)?)[\s-]+weeks?|\b(two|three|four|2|3|4|both|all|last|first)\s+((fiscal|consecutive|full)\s+)?quarters\b|\bhalf\b|\bto[\s-]+date\b|\bytd\b|\bchange|\bvariance|\bincrease",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex OtherColumnPattern();

    // "Quarters Ended" names one quarter a column only over columns that end on different days.
    [GeneratedRegex(@"\bquarters\s*ended", RegexOptions.IgnoreCase)]
    private static partial Regex PluralQuarterPattern();

    [GeneratedRegex(
        @"\badjust(ed|ments?)\b|\bnon[\s\-\u2010-\u2015]*gaap|\bpro[\s\-\u2010-\u2015]*forma",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex NonGaapPattern();

    // A section of adjusted figures; "adjustments to reconcile" heads a cash flow statement.
    [GeneratedRegex(
        @"\badjusted\b|\bnon[\s\-\u2010-\u2015]*gaap|\bpro[\s\-\u2010-\u2015]*forma",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex NonGaapSectionPattern();

    [GeneratedRegex(
        @"(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.?\s*(\d{1,2})(?!\d)",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex MonthDayPattern();

    [GeneratedRegex(@"(?<!\d)(20\d{2})(?!\d)")]
    private static partial Regex YearPattern();

    [GeneratedRegex(
        @"\bcore\b|operating (income|earnings|loss)|distribut|dividend|continuing|discontinued|cash (earnings|eps)|excluding|before|book value|tangible|\bffo\b|funds from|\badss?\b|depositary|\bunits?\b|normalized|extraordinary|cumulative|\beffect\b|undistributed|allocat",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex OtherMeasurePattern();

    [GeneratedRegex(
        @"weighted|\bshares? (used|outstanding)|number of .*shares|average .*shares|shares .*outstanding|shares used",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex ShareCountPattern();

    [GeneratedRegex(
        @"\bper\b.*\b(share|stock)|\beps\b|\ba share\b|\bshare\b.*(earnings|income|loss)",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex PerSharePattern();

    [GeneratedRegex(
        @"\bnet\b.*(income|loss|earnings|profit)|(income|loss|earnings|profit).*(attributable|available|applicable)|profit for",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex IncomePattern();

    [GeneratedRegex(@"\bbasic\b", RegexOptions.IgnoreCase)]
    private static partial Regex BasicPattern();

    [GeneratedRegex(
        @"(?<!\b(un|non|not|pre|before)[\s\-\u2010-\u2015]*)\bdiluted\b|\bassuming\s+(full\s+)?dilution\b",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex DilutedPattern();

    [GeneratedRegex(@"\bbasic\b|dilut", RegexOptions.IgnoreCase)]
    private static partial Regex NamesKindPattern();

    // The words a line changes with the sign of its amounts.
    [GeneratedRegex(@"\(?\b(income|loss|earnings|profit)\b\)?(\s*/\s*)?", RegexOptions.IgnoreCase)]
    private static partial Regex SignWordPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();

    /// <summary>The one fourth quarter the release proves, or null.</summary>
    public static ReleaseFourthQuarter Read(string releaseText, DateOnly releaseFiled)
    {
        var read = Statements(releaseText, releaseFiled)
            .Select(statement => ReadStatement(statement.Rows, statement.End))
            .Where(quarter => quarter != null)
            .ToList();

        // Two statements that differ (a parent and its subsidiary, two share classes) prove neither.
        return
            read.Select(quarter =>
                    (
                        quarter.BasicEps,
                        quarter.DilutedEps,
                        quarter.YearBasicEps,
                        quarter.YearDilutedEps
                    )
                )
                .Distinct()
                .Count() == 1
            ? read[0]
            : null;
    }

    // The release's tables that state the quarter beside the year.
    private static List<Statement> Statements(string releaseText, DateOnly releaseFiled)
    {
        if (string.IsNullOrWhiteSpace(releaseText))
            return [];

        var tables = ReleaseTable.ReadAll(releaseText);
        var statements = tables
            .Select(
                (table, index) =>
                    Statement.Read(table, tables.ElementAtOrDefault(index + 1), releaseFiled)
            )
            .Where(statement => statement != null)
            .ToList();
        // Some releases print the quarter and the year as two statements with the same lines.
        var years = statements.Where(statement => !statement.HasQuarter).ToList();
        return statements
            .Where(statement => statement.HasQuarter && statement.HasYear)
            .Concat(
                statements
                    .Where(statement => statement.HasQuarter && !statement.HasYear)
                    .SelectMany(quarter =>
                        years.Where(year => year.End == quarter.End).Select(quarter.Beside)
                    )
            )
            .ToList();
    }

    private static ReleaseFourthQuarter ReadStatement(List<Row> rows, DateOnly end)
    {
        var perShare = rows.Where(row => row.Is(PerSharePattern(), ShareCountPattern())).ToList();
        var counts = rows.Where(row => row.Is(ShareCountPattern(), null)).ToList();
        if (
            !TryPick(perShare, BasicPattern(), out var basic)
            || !TryPick(perShare, DilutedPattern(), out var diluted)
            || !TryPick(counts, BasicPattern(), out var shares)
            || basic is not { Quarter: { } basicEps, Year: { } yearBasicEps }
            || shares is not { Quarter: { Value: > 0 } count, Year: { Value: > 0 } yearCount }
        )
            return null;
        // Dilution never improves a figure; a diluted one above the basic is another measure.
        if (
            diluted is not null
            && (
                diluted.Quarter is not { } dilutedEps
                || diluted.Year is null
                || dilutedEps.Value > basicEps.Value
            )
        )
            return null;

        var income = rows.Where(row =>
                !row.Is(PerSharePattern(), null)
                && !row.Is(ShareCountPattern(), null)
                && IncomePattern().IsMatch(row.Source.Label)
                && !OtherMeasurePattern().IsMatch(row.Source.Label)
                && !row.IsNonGaap
                && row.Quarter is not null
                && row.Year is not null
            )
            .SelectMany(row =>
                Ratios
                    .Where(ratio =>
                        Foots(basicEps, count, row.Quarter, ratio)
                        && Foots(yearBasicEps, yearCount, row.Year, ratio)
                    )
                    .Select(ratio =>
                        (
                            row,
                            Gap: Math.Abs(
                                yearBasicEps.Value * yearCount.Value - row.Year.Value * ratio
                            )
                        )
                    )
            )
            .OrderBy(match => match.Gap)
            .Select(match => match.row)
            .FirstOrDefault();
        if (income == null)
            return null;

        var quoted = (diluted ?? basic).Source;
        return new ReleaseFourthQuarter(
            end,
            basicEps.Value,
            diluted?.Quarter.Value,
            yearBasicEps.Value,
            diluted?.Year.Value,
            income.Quarter.Value,
            income.Year.Value,
            quoted.Line,
            Quote(quoted, (diluted ?? basic).Heading)
        );
    }

    // The one row of a kind. False where rows of that kind state different figures; null where none does.
    private static bool TryPick(List<Row> rows, Regex kind, out Row picked)
    {
        var stated = rows.Where(row => row.IsKind(kind) && (row.Quarter ?? row.Year) != null)
            .ToList();
        picked = stated.FirstOrDefault();
        return stated.Select(row => (row.Quarter?.Value, row.Year?.Value)).Distinct().Count() <= 1;
    }

    // Each figure is printed to its last digit, and the product carries both roundings.
    private static bool Foots(Printed eps, Printed count, Printed income, decimal ratio)
    {
        var rounding =
            eps.HalfUnit * count.Value
            + Math.Abs(eps.Value) * count.HalfUnit
            + income.HalfUnit * ratio;
        return Math.Abs(eps.Value * count.Value - income.Value * ratio) <= rounding * 1.01m;
    }

    private static string Quote(ReleaseTableRow row, string heading)
    {
        var cells = row.Cells.Select(ReleaseTable.Clean).Where(cell => cell.Length > 0);
        var text = SpacePattern()
            .Replace(string.Join(' ', heading == null ? cells : cells.Prepend(heading)), " ");
        return text.Length <= 512 ? text : text[..512];
    }

    /// <summary>One table's lines over the latest fiscal period its columns end on.</summary>
    private sealed record Statement(DateOnly End, bool HasQuarter, bool HasYear, List<Row> Rows)
    {
        /// <summary>The short lines above the table.</summary>
        public IReadOnlyList<string> Titles { get; init; } = [];

        /// <summary>The header texts over the columns read and over the labels.</summary>
        public List<string> Headers { get; init; } = [];

        public static Statement Read(ReleaseTable table, ReleaseTable next, DateOnly releaseFiled)
        {
            var columns = table
                .Rows.SelectMany(row => row.Values.Keys)
                .Distinct()
                .Order()
                .Select(column => ColumnHeader.Read(column, table.HeaderPartsOver(column)))
                .ToList();
            var oneQuarterAColumn =
                columns.Where(header => header.IsQuarter).DistinctBy(header => header.End).Count()
                > 1;
            var headers = columns
                .Select(header =>
                    header.IsPluralQuarter && !oneQuarterAColumn
                        ? header with
                        {
                            IsQuarter = false,
                        }
                        : header
                )
                .ToList();
            var ends = headers
                .Where(header => (header.IsQuarter || header.IsYear) && header.End <= releaseFiled)
                .Select(header => header.End)
                .OfType<DateOnly>()
                .ToList();
            if (
                ends.Count == 0
                || releaseFiled.DayNumber - ends.Max().DayNumber > MaxDaysAfterYearEnd
            )
                return null;

            var end = ends.Max();
            var quarter = headers.Where(header => header.IsQuarter && header.End == end).ToList();
            var year = headers.Where(header => header.IsYear && header.End == end).ToList();
            // One header over several columns is the currency sign beside its figure; two headers over
            // one period are two measures.
            if (
                quarter.DistinctBy(header => header.Text).Count() > 1
                || year.DistinctBy(header => header.Text).Count() > 1
            )
                return null;

            var rows = table
                .Rows.Select(row => new Row(
                    row,
                    row.Heading,
                    (Only(row, quarter), Only(row, year))
                ))
                .ToList();
            // Some releases print the share counts in a table of their own under the statement, with no
            // header: its figures stand in the statement's column order.
            if (next != null && Continues(next))
            {
                var order = headers.Select(header => header.Text).Distinct().ToList();
                var heading = next
                    .HeaderRows.SelectMany(cells => cells)
                    .Select(ReleaseTable.Clean)
                    .LastOrDefault(cell => cell.Any(char.IsLetter));
                rows.AddRange(
                    next.Rows.Where(row => row.Values.Count == order.Count)
                        .Select(row => new Row(
                            row,
                            row.Heading ?? heading,
                            (InOrder(row, quarter, order), InOrder(row, year, order))
                        ))
                );
            }

            return new Statement(end, quarter.Count > 0, year.Count > 0, rows)
            {
                Titles = table.Titles,
                Headers =
                [
                    .. table.HeaderRows.SelectMany(cells =>
                        cells.Take(headers[0].Column).Select(ReleaseTable.Clean)
                    ),
                    .. quarter.Concat(year).Select(header => header.Text),
                ],
            };
        }

        /// <summary>This quarter's lines, each beside the same line of the year's own statement.</summary>
        public Statement Beside(Statement year)
        {
            var annual = year.Rows.ToLookup(row => row.SignlessLabel);
            return new Statement(
                End,
                true,
                true,
                Rows.Select(row =>
                        annual[row.SignlessLabel].ToList() is [var same]
                            ? new Row(row.Source, row.Heading, (row.Quarter, same.Year))
                            : null
                    )
                    .Where(row => row != null)
                    .ToList()
            )
            {
                Titles = [.. Titles, .. year.Titles],
                Headers = [.. Headers, .. year.Headers],
            };
        }

        private static bool Continues(ReleaseTable table) =>
            table.Rows.Count > 0
            && table
                .HeaderRows.SelectMany(cells => cells)
                .All(cell =>
                    !YearPattern().IsMatch(cell)
                    && !QuarterPattern().IsMatch(cell)
                    && !YearSpanPattern().IsMatch(cell)
                );

        private static Printed Only(ReleaseTableRow row, List<ColumnHeader> columns)
        {
            var stated = columns.Where(header => row.Values.ContainsKey(header.Column)).ToList();
            return stated.Count == 1 ? Printed.Of(row, stated[0].Column) : null;
        }

        private static Printed InOrder(
            ReleaseTableRow row,
            List<ColumnHeader> columns,
            List<string> order
        ) =>
            columns.Count == 0
                ? null
                : Printed.Of(
                    row,
                    row.Values.Keys.Order().ElementAt(order.IndexOf(columns[0].Text))
                );
    }

    private sealed record Printed(decimal Value, decimal HalfUnit)
    {
        public static Printed Of(ReleaseTableRow row, int column)
        {
            var value = row.Values[column];
            return new Printed(value, new decimal(5, 0, 0, false, (byte)(value.Scale + 1)));
        }
    }

    private sealed class Row(
        ReleaseTableRow source,
        string heading,
        (Printed Quarter, Printed Year) figures
    )
    {
        public ReleaseTableRow Source => source;
        public string Heading => heading;
        public Printed Quarter => figures.Quarter;
        public Printed Year => figures.Year;

        /// <summary>The row, or a heading it stands under, names an adjusted figure.</summary>
        public bool IsNonGaap =>
            NonGaapPattern().IsMatch($"{heading} {source.Label}")
            || (source.Headings ?? []).Any(NonGaapSectionPattern().IsMatch);

        public string SignlessLabel =>
            SpacePattern()
                .Replace(SignWordPattern().Replace($"{heading} {source.Label}", " "), " ")
                .Trim()
                .ToUpperInvariant();

        // A label that names its own measure needs no heading; "Basic" under "Net loss per share:" does.
        public bool Is(Regex measure, Regex unless)
        {
            var named =
                PerSharePattern().IsMatch(source.Label) || ShareCountPattern().IsMatch(source.Label)
                    ? source.Label
                    : $"{heading} {source.Label}";
            return measure.IsMatch(named)
                && (unless == null || !unless.IsMatch(named))
                && !OtherMeasurePattern().IsMatch($"{heading} {source.Label}")
                && !IsNonGaap;
        }

        public bool IsKind(Regex kind) =>
            kind.IsMatch(
                NamesKindPattern().IsMatch(source.Label)
                    ? source.Label
                    : $"{heading} {source.Label}"
            );
    }

    private sealed record ColumnHeader(
        int Column,
        string Text,
        bool IsQuarter,
        bool IsYear,
        bool IsPluralQuarter,
        DateOnly? End
    )
    {
        public static ColumnHeader Read(int column, List<string> parts)
        {
            var text = SpacePattern().Replace(string.Join(' ', parts), " ").Trim();
            // The lowest header row that names one span; a title over the whole table names both.
            var spans = parts
                .Select(part =>
                    (Quarter: QuarterPattern().IsMatch(part), Year: YearSpanPattern().IsMatch(part))
                )
                .LastOrDefault(span => span.Quarter != span.Year);
            // A count can stand a header row above its unit, so the parts are read together too.
            var other =
                parts.Append(text).Any(OtherColumnPattern().IsMatch)
                || NonGaapPattern().IsMatch(text);
            return new ColumnHeader(
                column,
                text,
                spans.Quarter && !other,
                spans.Year && !other,
                PluralQuarterPattern().IsMatch(text),
                EndOf(parts)
            );
        }

        private static DateOnly? EndOf(List<string> parts)
        {
            var year = parts
                .Select(part => YearPattern().Matches(part).LastOrDefault())
                .LastOrDefault(m => m != null);
            var day = parts
                .Select(part => MonthDayPattern().Matches(part).LastOrDefault())
                .LastOrDefault(m => m != null);
            return
                year != null
                && day != null
                && DateOnly.TryParseExact(
                    $"{day.Groups[1].Value} {day.Groups[2].Value} {year.Value}",
                    "MMM d yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var end
                )
                ? end
                : null;
        }
    }
}
