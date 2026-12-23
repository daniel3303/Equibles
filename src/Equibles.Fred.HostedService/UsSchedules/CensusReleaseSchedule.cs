using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// The Census Bureau lists one calendar year of all its indicators in one table, and turns to the
/// next year during December.
/// </summary>
public partial class CensusReleaseSchedule : IUsReleaseSchedule
{
    // The manufacturers' survey prints twice a month, an advance report and the full one, and FRED
    // files both under one release. Each is its own title here, so losing either refuses the page.
    private static readonly IReadOnlyDictionary<string, int> Titles = new Dictionary<string, int>
    {
        ["Advance Monthly Sales for Retail and Food Services"] = 9,
        ["Manufacturing and Trade: Inventories and Sales"] = 25,
        [
            "New Residential Construction (Building Permits, Housing Starts, and Housing Completions)"
        ] = 27,
        ["Advance Report on Durable Goods--Manufacturers' Shipments, Inventories, and Orders"] = 95,
        ["Full Report - Manufacturers' Shipments, Inventories and Orders"] = 95,
        ["New Residential Sales"] = 97,
        ["Housing Vacancies and Homeownership"] = 296,
    };

    public string Publisher => "Census Bureau";

    public string Address => "https://www.census.gov/economic-indicators/calendar-listview.html";

    public IReadOnlyCollection<int> ReleaseIds { get; } = Titles.Values.ToHashSet();

    public UsScheduleReading Parse(string body)
    {
        var rows = Rows(body);
        var listed = rows.Select(row => row.Title).ToHashSet();
        if (Titles.Keys.FirstOrDefault(title => !listed.Contains(title)) is { } missing)
            throw new InvalidDataException(
                $"The Census Bureau's schedule does not list \"{missing}\"."
            );

        // The table is the whole year for every indicator, so a quarterly release's empty months
        // are stated too.
        var year = ScheduleRange.Months(rows.Min(row => row.Date), rows.Max(row => row.Date));
        var releases = rows.Where(row => Titles.ContainsKey(row.Title))
            .GroupBy(row => Titles[row.Title], row => row.Date)
            .ToDictionary(
                release => release.Key,
                release => new ReleaseScheduleStatement(release.ToHashSet(), [year])
            );
        return new(releases, listed.Count(title => !Titles.ContainsKey(title)));
    }

    private static List<(string Title, DateOnly Date)> Rows(string html)
    {
        var table = CalendarTable().Match(html);
        if (!table.Success)
            throw new InvalidDataException("The Census Bureau's page holds no release calendar.");

        var rows = TableRow()
            .Matches(table.Groups["rows"].Value)
            .Select(row => row.Value)
            .Where(row => !HeaderCell().IsMatch(row))
            .Select(Row)
            .ToList();
        return rows.Count > 0
            ? rows
            : throw new InvalidDataException("The Census Bureau's release calendar is empty.");
    }

    private static (string Title, DateOnly Date) Row(string row)
    {
        var cells = TableCell()
            .Matches(row)
            .Select(cell => Text(cell.Groups["text"].Value))
            .Take(2)
            .ToList();
        if (
            cells.Count < 2
            || cells[0].Length == 0
            || !DateOnly.TryParseExact(
                cells[1],
                "MMMM d, yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
            throw new InvalidDataException(
                "The Census Bureau's release calendar holds a row without its title or date."
            );
        return (cells[0], date);
    }

    private static string Text(string cell) =>
        Whitespace().Replace(WebUtility.HtmlDecode(Tag().Replace(cell, "")), " ").Trim();

    [GeneratedRegex(
        @"<table\b[^>]*\bid=""calendar""[^>]*>(?<rows>.*?)</table>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase
    )]
    private static partial Regex CalendarTable();

    // Up to the next row rather than the closing tag, so a row the page left open is still read.
    [GeneratedRegex(@"<tr\b.*?(?=<tr\b|\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TableRow();

    [GeneratedRegex(@"<th\b", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderCell();

    [GeneratedRegex(
        @"<td\b[^>]*>(?<text>.*?)</td>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase
    )]
    private static partial Regex TableCell();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
