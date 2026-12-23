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
        var lines = FundReportLineReader.Read(text, titles);
        var owners = new int[lines.Count];
        Array.Fill(owners, None);

        new TitledPartAssigner(lines, owners, titles).Assign();
        AssignNumberedPages(lines, owners);
        AssignTables(lines, owners);
        return Collect(text, lines, owners, funds);
    }

    // "Fund | 12" and then "Fund | 13": whether that line heads its page or closes it, the text between is the fund's.
    // This also holds for notes and board reviews that a report repeats for each fund under a shared title.
    private static void AssignNumberedPages(List<FundReportLine> lines, int[] owners)
    {
        var previous = None;
        for (var index = 0; index < lines.Count; index++)
        {
            if (lines[index].Kind != FundReportLineKind.NumberedPage)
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
    private static void AssignTables(List<FundReportLine> lines, int[] owners)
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
                if (
                    row < end
                    && lines[row].Kind
                        is not (FundReportLineKind.RowTitle or FundReportLineKind.SharedColumns)
                )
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
                    row < end && lines[row].Kind == FundReportLineKind.RowTitle
                        ? lines[row].Funds[0]
                        : None;
            }
            index = end;
        }
    }

    private static List<FundSection> Collect(
        string text,
        List<FundReportLine> lines,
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
}
