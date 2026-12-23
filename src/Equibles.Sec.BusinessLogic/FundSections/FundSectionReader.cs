using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// Finds which parts of a filing's stored text belong to which of the funds its header declares. The positions are
/// those of the text itself, as on <see cref="Data.Models.Chunks.Chunk"/>. A part opens under a title naming one fund
/// and closes at the next title, whether that names another fund, several, or a part of the report with no fund.
/// Whatever is shared or unclear is in no section.
/// </summary>
public static class FundSectionReader
{
    private const int None = -1;

    // The legend Form N-1A requires at the start of each fund's shareholder report.
    private static readonly Regex Legend = new(
        "shareholderreportcontains(?:important)?informationabout(?:the)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    // "7. Income Taxes" and "Note 7 - Income Taxes".
    private static readonly Regex Note = new(
        @"^[\s|*#_]*(?:(?i:note)\s*(?<number>[0-9]{1,2})\s*[.):–—-]?|(?<number>[0-9]{1,2})\s*[.):–—-])\s*[*_]*\s*\p{Lu}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    private const int LegendReach = 400;
    private const int LongestName = 120;
    private const int LongestTitleTable = 8;

    public static IReadOnlyList<FundSection> Read(
        string text,
        IReadOnlyList<DeclaredFundSeries> funds
    )
    {
        if (string.IsNullOrWhiteSpace(text) || funds is not { Count: > 0 })
            return [];
        // A filing for one fund is that fund's from the first line to the last.
        if (funds.Count == 1)
            return [new FundSection(funds[0].SeriesId, 0, text.Length)];

        var titles = new FundTitleReader(funds);
        var lines = ReadLines(text, titles);
        var owners = new int[lines.Count];
        Array.Fill(owners, None);

        AssignTitledParts(lines, owners, titles);
        AssignNumberedPages(lines, owners);
        AssignTables(lines, owners);
        return Collect(text, lines, owners, funds);
    }

    // The part under a title. Neighbouring title lines are read as one, so the fund's name, the statement's and the
    // date may come in any order, and a list of funds never opens a part for its last one.
    private static void AssignTitledParts(List<Line> lines, int[] owners, FundTitleReader titles)
    {
        var open = None;
        var painted = 0;
        var note = 0;
        var noteAt = None;

        void Switch(int at, int to)
        {
            Array.Fill(owners, open, painted, at - painted);
            painted = at;
            open = to;
        }

        for (var index = 0; index < lines.Count; )
        {
            var line = lines[index];
            // A numbered note that goes on from one before the fund's title is the shared notes resuming after a table
            // or passage about that fund.
            if (line.Note is { } number)
            {
                var goesOn = note > 0 && number == note + 1;
                if (goesOn && noteAt < painted && open != None && line.Kind != LineKind.Title)
                    Switch(index, None);
                if (goesOn || number == 1)
                    (note, noteAt) = (number, index);
            }
            if (line.Kind == LineKind.Legend)
            {
                var fund = line.Funds.Count == 1 ? line.Funds[0] : None;
                if (fund != open)
                    Switch(
                        fund == None
                            ? index
                            : Math.Max(painted, TitleAbove(lines, index, fund, titles)),
                        fund
                    );
                index++;
                continue;
            }
            if (line.Kind is LineKind.SharedColumns or LineKind.FormItem)
            {
                if (open != None)
                    Switch(index, None);
                index++;
                continue;
            }
            if (
                open != None
                && line.UndeclaredName is { } other
                && !titles.IsPieceOf(open, other)
            )
                Switch(index, None);
            if (line.Kind != LineKind.Title)
            {
                index++;
                continue;
            }

            var end = EndOfTitle(lines, index);

            // The open fund's name first is the foot of its last page, when another name follows.
            var start = index;
            var named = Named(lines, start, end);
            if (named.Count > 1 && named[0] == open)
            {
                start = FirstOther(lines, start, end, open);
                named = Named(lines, start, end);
            }

            if (named.Count > 1)
                Switch(start, None);
            else if (named.Count == 1 && named[0] != open)
                Switch(start, named[0]);
            else if (named.Count == 0 && open != None)
            {
                var part = Enumerable
                    .Range(start, end - start)
                    .FirstOrDefault(at => lines[at].OpensPart, None);
                if (part != None)
                    Switch(part, None);
            }
            index = end;
        }
        Switch(lines.Count, None);
    }

    private static int EndOfTitle(List<Line> lines, int start)
    {
        var end = start + 1;
        var last = start;
        while (end < lines.Count)
        {
            if (lines[end].Kind == LineKind.Title)
            {
                last = end++;
                continue;
            }
            if (lines[end].Kind == LineKind.Blank)
            {
                end++;
                continue;
            }

            // A list of funds can hold one whose name the header writes differently. It must not cut the list in two,
            // or the fund after it would take everything that follows.
            var next = end + 1;
            while (next < lines.Count && lines[next].Kind == LineKind.Blank)
                next++;
            if (
                next == lines.Count
                || !lines[end].IsShort
                || lines[next].Kind != LineKind.Title
                || lines[last].Funds.Count == 0
                || lines[next].Funds.Count == 0
                || lines[next].Funds.SequenceEqual(lines[last].Funds)
            )
                break;
            end = next;
        }
        return end;
    }

    // A legend names its fund in full where the title above it may set the name over two lines.
    private static int TitleAbove(List<Line> lines, int legend, int fund, FundTitleReader titles)
    {
        var start = legend;
        for (var above = legend - 1; above >= 0; above--)
        {
            var line = lines[above];
            if (line.Kind == LineKind.Blank)
                continue;
            if (line.InTable || line.Kind == LineKind.PageBreak || !titles.IsPieceOf(fund, line.Key))
                break;
            start = above;
        }
        return start;
    }

    private static List<int> Named(List<Line> lines, int start, int end) =>
        lines
            .Skip(start)
            .Take(end - start)
            .Where(line => line.Kind == LineKind.Title)
            .SelectMany(line => line.Funds)
            .Distinct()
            .ToList();

    private static int FirstOther(List<Line> lines, int start, int end, int fund)
    {
        while (start < end && !lines[start].Funds.Any(other => other != fund))
            start++;
        return start;
    }

    // "Fund | 12" and then "Fund | 13": whether that line heads its page or closes it, the text between is the fund's.
    // This also holds for notes and board reviews that a report repeats for each fund under a shared title.
    private static void AssignNumberedPages(List<Line> lines, int[] owners)
    {
        var previous = None;
        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].Kind != LineKind.NumberedPage)
                continue;
            var page = lines[index];
            if (
                previous != None
                && lines[previous].Funds[0] == page.Funds[0]
                && lines[previous].Page + 1 == page.Page
            )
                Array.Fill(owners, page.Funds[0], previous, index - previous + 1);
            previous = index;
        }
    }

    // A fund's name alone in a table row heads the rows below it, and only those: such tables stand in shared notes too.
    private static void AssignTables(List<Line> lines, int[] owners)
    {
        for (var index = 0; index < lines.Count; )
        {
            if (!lines[index].InTable)
            {
                index++;
                continue;
            }
            var end = index;
            while (end < lines.Count && lines[end].InTable)
                end++;

            var fund = None;
            var from = index;
            for (var row = index; row <= end; row++)
            {
                if (row < end && lines[row].Kind is not (LineKind.RowTitle or LineKind.SharedColumns))
                    continue;
                // Names over names are a list of funds, not titles of rows, also when figures stand beside them.
                var rows = lines.GetRange(from, row - from);
                if (
                    fund != None
                    && rows.Any(line => line.HasFigure)
                    && !rows.Any(line => line.NamesOtherThan(fund))
                )
                    Array.Fill(owners, fund, from, row - from);
                from = row;
                fund =
                    row < end && lines[row].Kind == LineKind.RowTitle ? lines[row].Funds[0] : None;
            }
            index = end;
        }
    }

    private static List<FundSection> Collect(
        string text,
        List<Line> lines,
        int[] owners,
        IReadOnlyList<DeclaredFundSeries> funds
    )
    {
        var sections = new List<FundSection>();
        for (var index = 0; index < lines.Count; )
        {
            var end = index + 1;
            while (end < lines.Count && owners[end] == owners[index])
                end++;
            if (owners[index] != None)
            {
                var stop = end < lines.Count ? lines[end].Start : text.Length;
                sections.Add(
                    new FundSection(funds[owners[index]].SeriesId, lines[index].Start, stop)
                );
            }
            index = end;
        }
        return sections;
    }

    private static List<Line> ReadLines(string text, FundTitleReader titles)
    {
        var lines = new List<Line>();
        var position = 0;
        while (position < text.Length)
        {
            var lineEnd = text.IndexOf('\n', position);
            if (lineEnd < 0)
                lineEnd = text.Length;
            var raw = text[position..lineEnd];
            var line = ReadLine(raw, position, titles);
            if (Note.Match(raw) is { Success: true } note)
                line.Note = int.Parse(note.Groups["number"].ValueSpan);
            lines.Add(line);
            position = lineEnd + 1;
        }
        JoinTitleTables(text, lines, titles);
        return lines;
    }

    private static Line ReadLine(string raw, int start, FundTitleReader titles)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('|'))
            return ReadRow(trimmed, start, titles);

        var key = FundTitleKey.Of(trimmed);
        // A rule is a page break in these reports, and a number alone the page's: titles on its two sides are apart.
        if (key.Length == 0)
            return new Line(start, trimmed.Length == 0 ? LineKind.Blank : LineKind.PageBreak);
        if (key.Length <= 4 && key.All(char.IsAsciiDigit))
            return new Line(start, LineKind.PageBreak);

        if (FundReportWords.IsFormItem(key))
            return new Line(start, LineKind.FormItem);

        var opening = key.Length > LegendReach ? key[..LegendReach] : key;
        if (Legend.Match(opening) is { Success: true } legend)
        {
            var fund = titles.NamedAt(key, legend.Index + legend.Length);
            return new Line(start, LineKind.Legend) { Funds = fund is { } one ? [one] : [] };
        }

        var funds = titles.Read(key);
        if (funds is { Count: 1 } && PageOf(key, titles) is { } page)
            return new Line(start, LineKind.NumberedPage) { Funds = funds, Page = page };
        var opensPart = funds is not { Count: > 0 } && FundReportWords.OpensPart(key);
        return funds == null && !opensPart
            ? new Line(start, LineKind.Other)
            {
                Key = key,
                IsShort = key.Length <= LongestName && !trimmed.EndsWith('.'),
                UndeclaredName = UndeclaredTitle.NameIn(trimmed, key),
            }
            : new Line(start, LineKind.Title)
            {
                Key = key,
                Funds = funds ?? [],
                OpensPart = opensPart,
            };
    }

    private static Line ReadRow(string row, int start, FundTitleReader titles)
    {
        var cells = Cells(row).Select(FundTitleKey.Of).Where(cell => cell.Length > 0).ToList();
        if (cells.Count == 0)
            return new Line(start, LineKind.Blank) { InTable = true };

        var named = cells
            .Select(titles.Read)
            .Where(funds => funds is { Count: 1 })
            .Select(funds => funds[0])
            .ToList();
        if (named.Distinct().Count() > 1)
            return new Line(start, LineKind.SharedColumns) { InTable = true };

        int? cellFund = named.Count > 0 ? named[0] : null;
        var key = string.Concat(cells);
        var titled = titles.Read(key);
        // A figure beside the name makes the row a line of data about the fund, not a title over the rows below.
        var hasFigure = cells.Any(cell => cell.All(char.IsAsciiDigit));
        var opensPart = titled is not { Count: > 0 } && FundReportWords.OpensPart(key);
        var isTitle = (titled != null || opensPart) && !hasFigure;
        return new Line(start, isTitle && titled is { Count: 1 } ? LineKind.RowTitle : LineKind.Other)
        {
            InTable = true,
            Funds = titled ?? [],
            OpensPart = opensPart && !hasFigure,
            IsTitleRow = isTitle,
            HasFigure = hasFigure,
            CellFund = cellFund,
            Key = key,
            UndeclaredName =
                titled == null && !opensPart && !hasFigure && cells.Distinct().Count() == 1
                    ? UndeclaredTitle.NameIn(row.Trim('|', ' '), cells[0])
                    : null,
        };
    }

    // Some reports set a title as a table with nothing else in it. Such a table is title lines like any other.
    private static void JoinTitleTables(string text, List<Line> lines, FundTitleReader titles)
    {
        for (var index = 0; index < lines.Count; )
        {
            var end = index;
            while (end < lines.Count && lines[end].InTable)
                end++;
            if (end == index)
            {
                index++;
                continue;
            }
            var rows = lines.GetRange(index, end - index);
            if (ReadWhole(text, lines, index, rows, titles) is { } whole)
            {
                foreach (var row in rows)
                {
                    row.InTable = false;
                    row.Kind = LineKind.Blank;
                    row.UndeclaredName = null;
                }
                rows[0].Kind = LineKind.Title;
                rows[0].Funds = whole;
            }
            else if (
                rows.All(row => row.IsTitleRow || row.Kind == LineKind.Blank)
                && rows.Any(row => row.IsTitleRow)
            )
            {
                foreach (var row in rows)
                {
                    row.InTable = false;
                    if (row.IsTitleRow)
                        row.Kind = LineKind.Title;
                }
            }

            // Only at the head of a table is a name its title; further down it is a holding or a line of a list.
            var beforeHead = true;
            foreach (var row in rows)
            {
                if (!beforeHead)
                    row.UndeclaredName = null;
                else if (
                    row.Kind != LineKind.Blank
                    && !row.IsTitleRow
                    && row.UndeclaredName == null
                )
                    beforeHead = false;
            }
            index = end;
        }
    }

    // The rows can make one title that no row is alone: the fund's name over its class and ticker, or the registrant's
    // name beside a fund's that is set over two rows.
    private static IReadOnlyList<int> ReadWhole(
        string text,
        List<Line> lines,
        int index,
        List<Line> rows,
        FundTitleReader titles
    )
    {
        if (rows.Count > LongestTitleTable || rows.Any(row => row.HasFigure))
            return null;
        var key = string.Concat(rows.Select(row => row.Key));
        if (titles.Read(key) is { Count: 1 } alone)
            return alone;

        var last = index + rows.Count;
        var end = last < lines.Count ? lines[last].Start : text.Length;
        var isTitle = text[rows[0].Start..end]
            .Split('|', '\n')
            .Where(cell => FundTitleKey.Of(cell).Length > 0)
            .All(UndeclaredTitle.IsSetAsTitle);
        if (!isTitle || titles.ReadUnderFamily(key) is not { } named)
            return null;
        return named.Count == 1 || rows.All(row => row.Kind != LineKind.SharedColumns)
            ? named
            : null;
    }

    // "Fund | 12" or "12 | Fund" and nothing else.
    private static int? PageOf(string key, FundTitleReader titles)
    {
        var digits = 0;
        while (digits < key.Length && char.IsAsciiDigit(key[digits]))
            digits++;
        if (digits is > 0 and <= 3 && titles.IsName(key[digits..]))
            return int.Parse(key[..digits]);

        var last = key.Length;
        while (last > 0 && char.IsAsciiDigit(key[last - 1]) && key.Length - last < 3)
        {
            last--;
            if (titles.IsName(key[..last]))
                return int.Parse(key[last..]);
        }
        return null;
    }

    private static IEnumerable<string> Cells(string row) =>
        Regex.Split(row.Trim('|'), @"(?<!\\)\|");

    private enum LineKind
    {
        Other,
        Blank,
        PageBreak,
        Title,
        Legend,
        FormItem,
        NumberedPage,
        RowTitle,
        SharedColumns,
    }

    private sealed class Line(int start, LineKind kind)
    {
        public int Start { get; } = start;
        public LineKind Kind { get; set; } = kind;
        public string Key { get; init; } = "";
        public IReadOnlyList<int> Funds { get; set; } = [];
        public bool HasFigure { get; init; }
        public bool IsShort { get; init; }
        public bool OpensPart { get; init; }
        public bool IsTitleRow { get; init; }
        public bool InTable { get; set; }
        public int Page { get; init; }
        public int? Note { get; set; }

        /// <summary>The fund one cell of the row names, whatever else the row holds.</summary>
        public int? CellFund { get; init; }

        /// <summary>See <see cref="UndeclaredTitle"/>.</summary>
        public string UndeclaredName { get; set; }

        public bool NamesOtherThan(int fund) =>
            Funds.Any(named => named != fund) || (CellFund is { } one && one != fund);
    }
}
