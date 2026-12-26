using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Sec.HostedService.Models;
using HtmlAgilityPack;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads the catalogue of SEC's Mutual Fund Prospectus Risk/Return Summary data sets: archives of a
/// month ("2026-11_rr1.zip"), a quarter ("2026q3_rr1.zip") or a year ("2024_rr1.zip"). SEC merges the
/// shorter ones into the longer ones over time.
/// </summary>
internal static partial class ProspectusDataSetCatalog
{
    internal const string PageUrl =
        "https://www.sec.gov/data-research/sec-markets-data/mutual-fund-prospectus-riskreturn-summary-data-sets";

    [GeneratedRegex(
        @"^/files/dera/data/mutual-fund-prospectus-risk/return-summary-data-sets/(?<year>\d{4})(?:q(?<quarter>[1-4])|-(?<month>0[1-9]|1[0-2]))?_rr1(?:_\d+)?\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ArchivePath();

    /// <summary>
    /// Every listed archive, by the last day it covers, a shorter period before the longer one that
    /// absorbs it.
    /// </summary>
    internal static List<ProspectusDataSetLink> Parse(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var byPeriod = new Dictionary<(DateOnly Start, DateOnly End), ProspectusDataSetLink>();
        foreach (
            var link in document.DocumentNode.SelectNodes("//a[@href]")
                ?? new HtmlNodeCollection(null)
        )
        {
            var href = HtmlEntity.DeEntitize(link.GetAttributeValue("href", ""));
            if (!Uri.TryCreate(new Uri(PageUrl), href, out var uri))
                continue;
            var match = ArchivePath().Match(uri.AbsolutePath);
            if (!match.Success)
                continue;
            if (
                uri.Scheme != "https"
                || uri.Host != "www.sec.gov"
                || !uri.IsDefaultPort
                || uri.UserInfo.Length != 0
            )
                throw new InvalidDataException(
                    "The SEC prospectus catalogue links outside its official file directory."
                );

            var (start, end) = Period(match);
            var dataSet = new ProspectusDataSetLink(
                uri.Segments[^1],
                uri.GetLeftPart(UriPartial.Path),
                start,
                end
            );
            if (byPeriod.TryGetValue((start, end), out var listed) && listed != dataSet)
                throw new InvalidDataException(
                    $"The SEC prospectus catalogue lists two archives for {start:yyyy-MM-dd} to {end:yyyy-MM-dd}."
                );
            byPeriod[(start, end)] = dataSet;
        }

        if (byPeriod.Count == 0)
            throw new InvalidDataException("The SEC prospectus catalogue lists no data sets.");
        return byPeriod
            .Values.OrderBy(dataSet => dataSet.PeriodEnd)
            .ThenByDescending(dataSet => dataSet.PeriodStart)
            .ToList();
    }

    private static (DateOnly Start, DateOnly End) Period(Match match)
    {
        var year = Number(match.Groups["year"]);
        var (firstMonth, months) =
            match.Groups["month"].Success ? (Number(match.Groups["month"]), 1)
            : match.Groups["quarter"].Success ? (Number(match.Groups["quarter"]) * 3 - 2, 3)
            : (1, 12);
        var start = new DateOnly(year, firstMonth, 1);
        return (start, start.AddMonths(months).AddDays(-1));
    }

    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);
}
