using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>Reads a filing's stored text into lines and marks those that title a fund or a part of the report.</summary>
internal static class FundReportLineReader
{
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

    public static List<FundReportLine> Read(string text, FundTitleReader titles)
    {
        var lines = new List<FundReportLine>();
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
        CorroborateTickerHeadings(lines);
        return lines;
    }

    private static FundReportLine ReadLine(string raw, int start, FundTitleReader titles)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('|'))
            return ReadRow(trimmed, start, titles);

        var key = FundTitleKey.Of(trimmed);
        // A rule is a page break in these reports, and a number alone the page's: titles on its two sides are apart.
        if (key.Length == 0)
            return new FundReportLine(
                start,
                trimmed.Length == 0 ? FundReportLineKind.Blank : FundReportLineKind.PageBreak
            );
        if (key.Length <= 4 && key.All(char.IsAsciiDigit))
            return new FundReportLine(start, FundReportLineKind.PageBreak);

        if (FundReportWords.IsFormItem(key))
            return new FundReportLine(start, FundReportLineKind.FormItem) { Key = key };

        var opening = key.Length > LegendReach ? key[..LegendReach] : key;
        if (Legend.Match(opening) is { Success: true } legend)
        {
            var fund = titles.FirstNamed(key, legend.Index + legend.Length, LegendReach);
            return new FundReportLine(start, FundReportLineKind.Legend)
            {
                Key = key,
                Funds = fund is { } one ? [one] : [],
            };
        }

        var funds = titles.Read(key);
        if (funds is { Count: 1 } && PageOf(key, titles) is { } page)
            return new FundReportLine(start, FundReportLineKind.NumberedPage)
            {
                Key = key,
                Funds = funds,
                Page = page,
            };
        var opensPart = funds is not { Count: > 0 } && FundReportWords.OpensPart(key);
        var isShort = key.Length <= LongestName && !trimmed.EndsWith('.');
        var tickerFund =
            funds is { Count: > 0 } || opensPart ? null : titles.ReadTickerHeading(trimmed, key);
        return funds == null && !opensPart
            ? new FundReportLine(start, FundReportLineKind.Other)
            {
                Key = key,
                IsShort = isShort,
                IsTitleText = isShort && UndeclaredTitle.IsTitleLine(trimmed),
                TickerFund = tickerFund,
                UndeclaredName = UndeclaredTitle.NameIn(trimmed, key),
            }
            : new FundReportLine(start, FundReportLineKind.Title)
            {
                Key = key,
                Funds = funds ?? [],
                OpensPart = opensPart,
                TickerFund = tickerFund,
            };
    }

    private static FundReportLine ReadRow(string row, int start, FundTitleReader titles)
    {
        var cells = Cells(row).Select(FundTitleKey.Of).Where(cell => cell.Length > 0).ToList();
        if (cells.Count == 0)
            return new FundReportLine(start, FundReportLineKind.Blank) { InTable = true };

        var named = cells
            .Select(titles.Read)
            .Where(funds => funds is { Count: 1 })
            .Select(funds => funds[0])
            .ToList();
        if (named.Distinct().Count() > 1)
            return new FundReportLine(start, FundReportLineKind.SharedColumns) { InTable = true };

        int? cellFund = named.Count > 0 ? named[0] : null;
        var key = string.Concat(cells);
        var titled = titles.Read(key);
        // A figure beside the name makes the row a line of data about the fund, not a title over the rows below.
        var hasFigure = cells.Any(cell => cell.All(char.IsAsciiDigit));
        var opensPart = titled is not { Count: > 0 } && FundReportWords.OpensPart(key);
        var isTitle = (titled != null || opensPart) && !hasFigure;
        return new FundReportLine(
            start,
            isTitle && titled is { Count: 1 }
                ? FundReportLineKind.RowTitle
                : FundReportLineKind.Other
        )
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
    private static void JoinTitleTables(
        string text,
        List<FundReportLine> lines,
        FundTitleReader titles
    )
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
                    row.Kind = FundReportLineKind.Blank;
                    row.UndeclaredName = null;
                }
                rows[0].Kind = FundReportLineKind.Title;
                rows[0].Funds = whole;
            }
            else if (
                rows.All(row => row.IsTitleRow || row.Kind == FundReportLineKind.Blank)
                && rows.Any(row => row.IsTitleRow)
            )
            {
                foreach (var row in rows)
                {
                    row.InTable = false;
                    if (row.IsTitleRow)
                        row.Kind = FundReportLineKind.Title;
                }
            }

            // Only at the head of a table is a name its title; further down it is a holding or a line of a list.
            var beforeHead = true;
            foreach (var row in rows)
            {
                if (!beforeHead)
                    row.UndeclaredName = null;
                else if (
                    row.Kind != FundReportLineKind.Blank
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
        List<FundReportLine> lines,
        int index,
        List<FundReportLine> rows,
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
        return named.Count == 1 || rows.All(row => row.Kind != FundReportLineKind.SharedColumns)
            ? named
            : null;
    }

    // A standalone ticker heading opens its fund only when the fund's own title stands immediately beside it.
    private static void CorroborateTickerHeadings(List<FundReportLine> lines)
    {
        var corroborated = new List<(int Index, int Fund)>();
        for (var index = 0; index < lines.Count; index++)
        {
            if (
                !lines[index].InTable
                && lines[index].TickerFund is { } fund
                && HasAdjacentFundTitle(lines, index, fund)
            )
                corroborated.Add((index, fund));
        }

        foreach (var (index, fund) in corroborated)
        {
            var line = lines[index];
            line.Kind = FundReportLineKind.Title;
            line.Funds = [fund];
            line.OpensPart = false;
            line.UndeclaredName = null;
        }
    }

    private static bool HasAdjacentFundTitle(List<FundReportLine> lines, int start, int fund) =>
        ReachesFundTitle(lines, start, fund, step: 1)
        || ReachesFundTitle(lines, start, fund, step: -1);

    private static bool ReachesFundTitle(List<FundReportLine> lines, int start, int fund, int step)
    {
        for (var index = start + step; index >= 0 && index < lines.Count; index += step)
        {
            var line = lines[index];
            if (line.InTable)
                return false;
            if (line.Kind == FundReportLineKind.Blank || line.TickerFund == fund)
                continue;
            if (line.Kind == FundReportLineKind.Title && !line.OpensPart)
            {
                if (line.Funds.Count == 0)
                    continue;
                return line.Funds.Count == 1 && line.Funds[0] == fund;
            }
            return false;
        }
        return false;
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
}
