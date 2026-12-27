using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>
/// The figures path: every row that states revenue or net income for the fourth quarter beside the full year,
/// in a table whose columns are dated or named by quarter ("4Q25" beside "Full Year"). It returns candidates
/// and never chooses between them: the full year the annual report files does.
/// </summary>
public static partial class ReleaseFourthQuarterReader
{
    // A header cell has to say nothing but the period: "Prior year", "Adjusted" or a segment's name beside it
    // makes the column another one.
    [GeneratedRegex(
        @"^((fiscal )?(fourth|4th) (fiscal )?(quarter|qtr)( ended| ending)?|q4( fy| fiscal( year)?)?|4q( fy)?|(quarter|qtr) (4|four))$"
    )]
    private static partial Regex NamedQuarterPattern();

    [GeneratedRegex(
        @"^((the )?(full |total |fiscal |full fiscal )?years?( ended| ending)?|fy|ty|(twelve|12) months?( ended| ending)?|(52|53|fifty (two|three)) weeks?( ended| ending)?)$"
    )]
    private static partial Regex NamedYearPattern();

    // Words that leave the period as it is.
    [GeneratedRegex(
        @"^((three months?|quarters?|quarterly|(13|14|thirteen|fourteen) weeks?)( ended| ending)?|(as )?reported|actual|gaap|unaudited|audited|preliminary|(us )?dollars|(dollars |amounts )?in (millions|thousands|billions))?$"
    )]
    private static partial Regex NeutralHeadingPattern();

    // "4Q25", "Q4 FY25", "Q4'25", "FY25": a year of two digits counts only where it hangs on a period's name.
    [GeneratedRegex(
        @"\b(?<period>4q|q4|(?:q4 ?)?fy|(?:fourth |4th )?quarter|qtr 4|(?:full |fiscal )?year) ?['’]?(?<year>\d{2})\b"
    )]
    private static partial Regex ShortYearPattern();

    [GeneratedRegex(
        @"\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.? ?\d{1,2}(?!\d),?"
    )]
    private static partial Regex DayPattern();

    // A footnote's mark, and what divides the words. A bracket's words stay: "(non-GAAP)" names another measure.
    [GeneratedRegex(@"\((\d{1,2}|[a-z])\)|[^a-z0-9'’]")]
    private static partial Regex HeadingNoisePattern();

    [GeneratedRegex(@"\b(un)?audited\b|(?<!\bnon )\bgaap\b")]
    private static partial Regex BasisWordPattern();

    [GeneratedRegex(
        @"^(consolidated |total )?net (income|loss|earnings|profit)( (or )?(income|loss|earnings))?( and (total )?comprehensive (income|loss))?( including (non ?controlling|minority) interests?| attributable to .+)?$"
    )]
    private static partial Regex NetIncomeLabelPattern();

    // The holders of one class, or a part of the company: not the line the income statement files as net income.
    [GeneratedRegex(
        @"attributable to .*\b(non ?controlling|noncontrolling|minority|common|ordinary|preferred|preference|participating|redeemable|unitholders?|units?|partners|continuing|discontinued)\b"
    )]
    private static partial Regex OtherHoldersPattern();

    [GeneratedRegex(@"\btax(able)?[\s\-\u2010-\u2015]+equivalent|\bfte\b", RegexOptions.IgnoreCase)]
    private static partial Regex TaxEquivalentPattern();

    /// <summary>
    /// Every row of the release that states revenue or net income for the fourth quarter and for the full year
    /// ended <paramref name="fiscalYearEnd"/>.
    /// </summary>
    /// <param name="fiscalYear">The number the company itself gives that year.</param>
    /// <param name="currency">The unit the company files in; a table in another one is left out.</param>
    public static IReadOnlyList<ReleaseFourthQuarterFigure> ReadFigures(
        string releaseText,
        DateOnly releaseFiled,
        DateOnly fiscalYearEnd,
        int fiscalYear,
        string currency = null
    )
    {
        var age = releaseFiled.DayNumber - fiscalYearEnd.DayNumber;
        if (string.IsNullOrWhiteSpace(releaseText) || age is < 0 or > MaxDaysAfterYearEnd)
            return [];

        return ReleaseTable
            .ReadAll(releaseText)
            .SelectMany(table => Figures(table, fiscalYearEnd, fiscalYear, currency))
            .DistinctBy(figure =>
                (figure.Line, figure.Label.ToUpperInvariant(), figure.Quarter, figure.Year)
            )
            .ToList();
    }

    private static IEnumerable<ReleaseFourthQuarterFigure> Figures(
        ReleaseTable table,
        DateOnly fiscalYearEnd,
        int fiscalYear,
        string currency
    )
    {
        var headings = PeriodHeading.ReadAll(table, fiscalYearEnd, fiscalYear);
        // Two headings over one period are two measures.
        if (
            headings.Where(heading => heading.IsQuarter).ToList() is not [var quarter]
            || headings.Where(heading => heading.IsYear).ToList() is not [var year]
        )
            return [];

        var statement = new Statement(fiscalYearEnd, true, true, [])
        {
            Titles = table.Titles,
            Headers = [.. table.HeaderRows.SelectMany(cells => cells).Select(ReleaseTable.Clean)],
        };
        if (
            IsInAnotherCurrency(statement, currency)
            || table.HeaderRows.Any(cells =>
                NonGaapSectionPattern().IsMatch(ReleaseTable.Clean(cells[0]))
            )
        )
            return [];

        var leading = LeadingHeadings(table);
        return table
            .Rows.Select(source =>
                source with
                {
                    Headings = [.. leading, .. source.Headings ?? []],
                }
            )
            .Select(source => new Row(
                source,
                source.Heading,
                (quarter.Of(source), year.Of(source))
            ))
            .Where(row =>
                row is { Quarter: not null, Year: not null, IsNonGaap: false }
                && (row.Quarter.Value != 0m || row.Year.Value != 0m)
                && !row.Is(PerSharePattern(), null)
                && !row.Is(ShareCountPattern(), null)
            )
            .Select(row => (Row: row, Line: LineOf(row)))
            .Where(read => read.Line != null)
            .Select(read => new ReleaseFourthQuarterFigure(
                read.Line.Value,
                fiscalYearEnd,
                read.Row.Quarter.Value,
                read.Row.Year.Value,
                read.Row.Quarter.HalfUnit,
                read.Row.Year.HalfUnit,
                Words(read.Row.Source.Label) == "total"
                    ? $"{read.Row.Heading}: {read.Row.Source.Label}"
                    : read.Row.Source.Label,
                read.Row.Source.Line,
                Quote(read.Row.Source, null)
            ));
    }

    private static ReleaseFourthQuarterLine? LineOf(Row row)
    {
        if (
            !AsidePattern()
                .Matches(row.Source.Label.ToLowerInvariant())
                .All(aside => HarmlessAsidePattern().IsMatch(aside.Value[1..^1].Trim()))
        )
            return null;
        if (IsRevenue(row) && !IsInterestOnly(row))
            return ReleaseFourthQuarterLine.Revenue;
        var words = Words(row.Source.Label);
        return
            NetIncomeLabelPattern().IsMatch(words)
            && !OtherHoldersPattern().IsMatch(words)
            && !TaxEquivalentPattern().IsMatch(row.Source.Label)
            && !(row.Source.Headings ?? []).Any(TaxEquivalentPattern().IsMatch)
            ? ReleaseFourthQuarterLine.NetIncome
            : null;
    }

    // The table keeps a label above its first figures as a header row: "Net sales" over the kinds of sales.
    private static List<string> LeadingHeadings(ReleaseTable table) =>
        table
            .HeaderRows.AsEnumerable()
            .Reverse()
            .Select(cells => cells.Select(ReleaseTable.Clean).ToList())
            .TakeWhile(cells => cells.Skip(1).All(cell => cell.Length == 0))
            .Select(cells => cells[0])
            .Where(label => label.Length > 0)
            .Reverse()
            .ToList();

    /// <summary>One heading over the quarter or the year asked for, with the columns under it.</summary>
    private sealed record PeriodHeading(bool IsQuarter, bool IsYear, List<int> Columns)
    {
        /// <summary>The one figure a row states under the heading; a currency sign can stand in a column of its own.</summary>
        public Printed Of(ReleaseTableRow row)
        {
            var stated = Columns.Where(row.Values.ContainsKey).ToList();
            return stated.Count == 1 ? Printed.Of(row, stated[0]) : null;
        }

        public static List<PeriodHeading> ReadAll(
            ReleaseTable table,
            DateOnly fiscalYearEnd,
            int fiscalYear
        )
        {
            var columns = table.Rows.SelectMany(row => row.Values.Keys).Distinct().Order().ToList();
            var over = columns.ToDictionary(column => column, column => CellsOver(table, column));
            // A cell over every column, and a title in the first cell, is about the table, not about one column.
            var shared = over.Values.Aggregate(
                (IEnumerable<HeaderCell>)over.Values.FirstOrDefault() ?? [],
                (common, cells) => common.Intersect(cells)
            );
            var about = shared
                .Concat(over.Values.SelectMany(cells => cells.Where(cell => cell.Index == 0)))
                .Distinct()
                .ToHashSet();
            // "Quarters Ended" names one quarter a column only over columns that end on different days.
            var pluralNamesOne =
                over.Values.Select(cells =>
                        ColumnHeader.Read(0, [.. cells.Select(cell => cell.Text)])
                    )
                    .Where(header => header.IsPluralQuarter)
                    .DistinctBy(header => header.End)
                    .Count() > 1;
            var headings = columns
                .Select(column =>
                    (
                        Column: column,
                        Cells: over[column].Where(cell => !about.Contains(cell)).ToList()
                    )
                )
                .Where(read => read.Cells.Count > 0)
                .Select(read =>
                    (
                        read.Column,
                        Period: ColumnPeriod.Of(
                            [.. read.Cells.Select(cell => cell.Text)],
                            [
                                .. over[read.Column]
                                    .Where(cell => cell.Index > 0)
                                    .Select(cell => cell.Text),
                            ],
                            fiscalYearEnd,
                            pluralNamesOne
                        ),
                        read.Cells
                    )
                )
                .Where(read => read.Period != null)
                .GroupBy(read => string.Join('|', read.Cells))
                .Select(group =>
                    (group.First().Period, Columns: group.Select(read => read.Column).ToList())
                )
                .ToList();

            // No column says its year: the table does where it names one year alone and each period once.
            var tableYears = about
                .Select(cell => cell.Text)
                .Concat(table.HeaderRows.Select(cells => ReleaseTable.Clean(cells[0])))
                .Concat(table.Titles)
                .SelectMany(ColumnPeriod.YearsIn)
                .Distinct()
                .ToList();
            var yearless = headings
                .Where(heading => heading.Period.Years.Count == 0 && !heading.Period.IsDated)
                .ToList();
            var fixedByTable =
                tableYears is [var only]
                && only == fiscalYear
                && yearless.Count(heading => heading.Period.IsQuarter) == 1
                && yearless.Count(heading => !heading.Period.IsQuarter) == 1;
            return headings
                .Where(heading =>
                    heading.Period.IsDated
                    || heading.Period.Years.SequenceEqual([fiscalYear])
                    || heading.Period.Years.Count == 0 && fixedByTable
                )
                .Select(heading => new PeriodHeading(
                    heading.Period.IsQuarter,
                    !heading.Period.IsQuarter,
                    heading.Columns
                ))
                .ToList();
        }

        // Per header row, the last filled cell at or left of the column, since a spanning cell keeps only its
        // first index. One that starts left of a cell already read above it belongs to the group before.
        private static List<HeaderCell> CellsOver(ReleaseTable table, int column)
        {
            var read = new List<HeaderCell>();
            var from = 0;
            for (var row = 0; row < table.HeaderRows.Count; row++)
            {
                var cells = table.HeaderRows[row];
                for (var i = Math.Min(column, cells.Length - 1); i >= from; i--)
                {
                    var text = ReleaseTable.Clean(cells[i]);
                    if (text.Length == 0)
                        continue;
                    read.Add(new HeaderCell(row, i, text));
                    from = i;
                    break;
                }
            }
            return read;
        }
    }

    private sealed record HeaderCell(int Row, int Index, string Text);

    /// <summary>The fourth quarter or the full year a column's header cells name, and the years they state.</summary>
    private sealed record ColumnPeriod(bool IsQuarter, bool IsDated, List<int> Years)
    {
        /// <summary>Null where the cells name another period, two, none, or anything beside a period.</summary>
        /// <param name="own">The cells over this column and not over every other one.</param>
        /// <param name="all">Those and the cells over every column, which name the period where its own do not.</param>
        public static ColumnPeriod Of(
            List<string> own,
            List<string> all,
            DateOnly fiscalYearEnd,
            bool pluralNamesOne
        )
        {
            var dated = ColumnHeader.Read(0, all);
            if (dated.End is { } end && dated.IsQuarter != dated.IsYear)
                return
                    (pluralNamesOne || !dated.IsPluralQuarter)
                    && Math.Abs(end.DayNumber - fiscalYearEnd.DayNumber)
                        <= ReleaseFourthQuarterRevenue.YearEndToleranceDays
                    ? new ColumnPeriod(dated.IsQuarter, true, [])
                    : null;

            return Named(own) ?? Named(all);
        }

        private static ColumnPeriod Named(List<string> parts)
        {
            var names = parts.Select(NameOf).ToList();
            var quarters = names.Count(NamedQuarterPattern().IsMatch);
            var years = names.Count(NamedYearPattern().IsMatch);
            var neutral = names.Count(NeutralHeadingPattern().IsMatch);
            return quarters + years == 1 && neutral == names.Count - 1
                ? new ColumnPeriod(quarters == 1, false, [.. parts.SelectMany(YearsIn).Distinct()])
                : null;
        }

        public static IEnumerable<int> YearsIn(string text) =>
            YearPattern()
                .Matches(text)
                .Select(match => int.Parse(match.Groups[1].Value))
                .Concat(
                    ShortYearPattern()
                        .Matches(Plain(text))
                        .Select(match => 2000 + int.Parse(match.Groups["year"].Value))
                );

        // What the cell says beside its years and days.
        private static string NameOf(string text)
        {
            var name = ShortYearPattern().Replace(Plain(text), "${period}");
            foreach (Regex aside in (Regex[])[DayPattern(), YearPattern(), BasisWordPattern()])
                name = aside.Replace(name, " ");
            return SpacePattern().Replace(name, " ").Trim();
        }

        private static string Plain(string text) =>
            SpacePattern()
                .Replace(HeadingNoisePattern().Replace(text.ToLowerInvariant(), " "), " ")
                .Trim();
    }
}
