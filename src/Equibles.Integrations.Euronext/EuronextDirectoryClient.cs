using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Equibles.Integrations.Euronext.Models;

namespace Equibles.Integrations.Euronext;

public class EuronextDirectoryClient(HttpClient httpClient)
{
    private const int PageSize = 100;
    private const int MaxResponseBytes = 2_000_000;
    private const int MaxSnapshotBytes = 10_000_000;

    public async Task<EuronextDirectorySnapshot> GetEquities(
        EuronextMarket market,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        var snapshot = new EuronextDirectorySnapshot
        {
            MarketSlug = market.Slug,
            SourceUrl = market.DirectoryUrl,
        };
        var list = await CaptureList(
            market.DirectoryUrl,
            html => EuronextDirectoryParser.ReadGateway(html, market),
            EuronextDirectoryParser.DataPoints,
            body =>
            {
                var page = EuronextDirectoryParser.ReadPage(body, market);
                return (
                    page.TotalRecords,
                    page.Listings.Select(listing =>
                            (listing.Isin, listing.MarketIdentifierCode, listing.Symbol)
                        )
                        .ToList(),
                    page.Listings
                );
            },
            snapshot.ResponseBodies,
            cancellationToken
        );
        snapshot.DirectoryHtml = list.Html;
        snapshot.Listings = list.Rows;
        snapshot.CapturedAt = list.CapturedAt;
        return snapshot;
    }

    // The market's exchange-traded product list. Pagination is checked over every row the list states; a row linked to a
    // venue another read market's own list covers is then left out, since that list states it, and a row on any other
    // venue (one of this market's share-only venues, or a market whose list is not read) is no list's line, so it is
    // counted apart rather than passed off as a sibling's.
    public async Task<EuronextProductSnapshot> GetExchangeTradedProducts(
        EuronextMarket market,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(market);
        if (!market.ListsProducts)
            throw new InvalidOperationException(
                $"Euronext {market.Slug} publishes no exchange-traded product list that is read."
            );
        Uri gateway = null;
        var list = await CaptureList(
            market.ProductDirectoryUrl,
            html => gateway = EuronextDirectoryParser.ReadProductGateway(html, market),
            EuronextDirectoryParser.ProductDataPoints,
            body =>
            {
                var page = EuronextDirectoryParser.ReadProductPage(body);
                return (
                    page.TotalRecords,
                    page.Listings.Select(listing =>
                            (listing.Isin, listing.MarketIdentifierCode, listing.Symbol)
                        )
                        .ToList(),
                    page.Listings
                );
            },
            [],
            cancellationToken
        );
        var own = list
            .Rows.Where(row =>
                market.ProductMarketIdentifierCodes.Contains(row.MarketIdentifierCode)
            )
            .ToList();
        var sibling = list.Rows.Count(row =>
            !market.ProductMarketIdentifierCodes.Contains(row.MarketIdentifierCode)
            && EuronextMarket.All.Any(other =>
                other != market
                && other.ListsProducts
                && other.ProductMarketIdentifierCodes.Contains(row.MarketIdentifierCode)
            )
        );
        return new EuronextProductSnapshot
        {
            MarketSlug = market.Slug,
            SourceUrl = market.ProductDirectoryUrl,
            GatewayUrl = gateway,
            CapturedAt = list.CapturedAt,
            TotalRecords = list.Rows.Count,
            Listings = own,
            SiblingMarketRows = sibling,
            UnclaimedRows = list.Rows.Count - own.Count - sibling,
        };
    }

    // Pages through one gateway until the stated total is read; every page must agree on the total, and a repeated
    // listing or venue symbol refuses the capture rather than shortening it.
    private async Task<(string Html, List<TRow> Rows, DateTime CapturedAt)> CaptureList<TRow>(
        Uri directoryUrl,
        Func<string, Uri> readGateway,
        string dataPoints,
        Func<
            string,
            (int Total, List<(string Isin, string Mic, string Symbol)> Keys, List<TRow> Rows)
        > readPage,
        List<string> responseBodies,
        CancellationToken cancellationToken
    )
    {
        using var directoryRequest = new HttpRequestMessage(HttpMethod.Get, directoryUrl);
        var directoryHtml = await ReadWithinBudget(directoryRequest, cancellationToken);
        var gateway = readGateway(directoryHtml);
        var rows = new List<TRow>();
        var identities = new HashSet<(string Isin, string Mic)>();
        var symbols = new HashSet<(string Mic, string Symbol)>();
        var capturedBytes = Encoding.UTF8.GetByteCount(directoryHtml);
        int? expectedTotal = null;
        for (var pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, gateway)
            {
                Content = new FormUrlEncodedContent(
                    new Dictionary<string, string>
                    {
                        ["iDisplayStart"] = rows.Count.ToString(CultureInfo.InvariantCulture),
                        ["iDisplayLength"] = PageSize.ToString(CultureInfo.InvariantCulture),
                        ["sSortDir_0"] = "asc",
                        ["sSortField"] = "name",
                        ["args[display_datapoints]"] = dataPoints,
                    }
                ),
            };
            var body = await ReadWithinBudget(request, cancellationToken);
            capturedBytes += Encoding.UTF8.GetByteCount(body);
            if (capturedBytes > MaxSnapshotBytes)
                throw new InvalidDataException(
                    "Euronext snapshot exceeds its aggregate capture limit."
                );
            var page = readPage(body);
            expectedTotal ??= page.Total;
            if (page.Total != expectedTotal || page.Rows.Count > PageSize)
                throw new InvalidDataException(
                    "Euronext directory changed size during pagination."
                );
            foreach (var (isin, mic, symbol) in page.Keys)
            {
                if (!identities.Add((isin, mic)))
                    throw new InvalidDataException(
                        "Euronext pagination repeated a listing; refusing an incomplete snapshot."
                    );
                if (!symbols.Add((mic, symbol)))
                    throw new InvalidDataException(
                        "Euronext directory gives one market symbol multiple security identities."
                    );
            }
            rows.AddRange(page.Rows);
            responseBodies.Add(body);
            if (rows.Count == expectedTotal)
                return (directoryHtml, rows, DateTime.UtcNow);
            if (rows.Count > expectedTotal)
                throw new InvalidDataException("Euronext directory exceeded its reported total.");
        }
        throw new InvalidDataException(
            "Euronext directory pagination did not complete within its bound."
        );
    }

    public async Task<EuronextInstrumentIdentity> GetInstrumentIdentity(
        EuronextEquityListing listing,
        CancellationToken cancellationToken = default
    )
    {
        var source = EuronextDirectoryParser.ValidateProductUrl(listing);
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        var html = await ReadWithinBudget(request, cancellationToken);
        return EuronextDirectoryParser.ReadInstrumentIdentity(listing, html);
    }

    // Each request has its own budget: a market's list runs from a handful of pages to dozens, so one budget for
    // the whole list would refuse the longest on a slow day.
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    private async Task<string> ReadWithinBudget(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestBudget);
        return await Read(request, timeout.Token);
    }

    private async Task<string> Read(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        response.EnsureSuccessStatusCode();
        // A redirected external source must never be accepted as Euronext listing evidence.
        if (
            response.RequestMessage?.RequestUri is { } actual
            && (
                actual.Scheme != "https"
                || actual.Host != "live.euronext.com"
                || !actual.IsDefaultPort
            )
        )
            throw new InvalidDataException("Euronext response left its official HTTPS origin.");
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("Euronext response exceeds the capture limit.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16_384];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > MaxResponseBytes)
                throw new InvalidDataException("Euronext response exceeds the capture limit.");
            output.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }
}
