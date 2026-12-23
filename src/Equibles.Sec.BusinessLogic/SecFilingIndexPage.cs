using AngleSharp.Html.Parser;

namespace Equibles.Sec.BusinessLogic;

/// <summary>One document a filing's index page lists, with the type the filer gave it.</summary>
public sealed record SecFilingIndexDocument(
    string Sequence,
    string Description,
    string FileName,
    string Type
);

/// <summary>
/// Reads the documents table of an EDGAR filing index page (<c>{accession}-index.htm</c>). The
/// "Data Files" table (XBRL) is left out: it holds no exhibit a reader opens.
/// </summary>
public static class SecFilingIndexPage
{
    public static IReadOnlyList<SecFilingIndexDocument> Documents(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return [];
        var page = new HtmlParser().ParseDocument(html);
        var table = page.QuerySelectorAll("table.tableFile")
            .FirstOrDefault(element =>
                string.Equals(
                    element.GetAttribute("summary"),
                    "Document Format Files",
                    StringComparison.OrdinalIgnoreCase
                )
            );
        if (table == null)
            return [];

        return table
            .QuerySelectorAll("tr")
            .Select(row => row.QuerySelectorAll("td"))
            .Where(cells => cells.Length >= 4)
            .Select(cells => new SecFilingIndexDocument(
                cells[0].TextContent.Trim(),
                cells[1].TextContent.Trim(),
                // An inline XBRL form links through the viewer (/ix?doc=/Archives/...); the file is the path's last segment.
                cells[2]
                    .QuerySelector("a")
                    ?.GetAttribute("href")
                    ?.Split('/')
                    .LastOrDefault()
                    ?.Trim(),
                cells[3].TextContent.Trim()
            ))
            .Where(document =>
                !string.IsNullOrEmpty(document.FileName) && !string.IsNullOrEmpty(document.Type)
            )
            .ToList();
    }
}
