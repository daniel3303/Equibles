using System.Text.Json;
using Equibles.Core.Identity;
using Equibles.Integrations.Euronext.Models;
using HtmlAgilityPack;

namespace Equibles.Integrations.Euronext;

public static class EuronextDirectoryParser
{
    private static readonly Uri Origin = new("https://live.euronext.com");
    internal const string DataPoints =
        "name,isin,symbol,market,lastPrice,precentDayChange,lastTradeTime";

    // The product list names no venue column; the venue is read from each row's product link.
    internal const string ProductDataPoints =
        "fullInstrumentName,isin,symbol,ask,lastPrice,precentDayChange,lastTradeTime";

    public static Uri ReadGateway(string html, EuronextMarket market)
    {
        ArgumentNullException.ThrowIfNull(market);
        return ReadGateway(
            html,
            market.MarketIdentifierCodes,
            market.GatewayPath,
            DataPoints,
            "equities"
        );
    }

    public static Uri ReadProductGateway(string html, EuronextMarket market)
    {
        ArgumentNullException.ThrowIfNull(market);
        return ReadGateway(
            html,
            market.ProductMarketIdentifierCodes,
            market.ProductGatewayPath,
            ProductDataPoints,
            "exchange-traded products"
        );
    }

    private static Uri ReadGateway(
        string html,
        IReadOnlySet<string> venues,
        string path,
        string dataPoints,
        string kind
    )
    {
        var document = Html(html);
        var settings = document.DocumentNode.SelectNodes(
            "//script[@data-drupal-selector='drupal-settings-json']"
        );
        if (settings?.Count != 1)
            throw new InvalidDataException("Expected one Euronext directory settings document.");
        using var json = JsonDocument.Parse(settings[0].InnerHtml);
        var root = json.RootElement;
        if (
            !root.TryGetProperty("jsongateway", out var gateway)
            || gateway.ValueKind != JsonValueKind.String
        )
            throw new InvalidDataException("Euronext directory gateway is absent.");
        var uri = SameOrigin(gateway.GetString());
        var queryParts = uri.Query.TrimStart('?').Split('&');
        var marketArgument = queryParts.Length == 1 ? queryParts[0].Split('=', 2) : [];
        var markets =
            marketArgument.Length == 2 && marketArgument[0] == "mics"
                ? Uri.UnescapeDataString(marketArgument[1]).Split(',')
                : [];
        if (markets.Length != venues.Count || !venues.SetEquals(markets))
            throw new InvalidDataException(
                "Euronext directory must include all of the market's venues without additional filters."
            );
        if (uri.AbsolutePath != path)
            throw new InvalidDataException(
                $"Euronext directory gateway does not identify the requested market's {kind}."
            );
        if (
            !root.TryGetProperty("datapoints", out var points)
            || points.ValueKind != JsonValueKind.Array
            || string.Join(',', points.EnumerateArray().Select(point => point.GetString()))
                != dataPoints
        )
            throw new InvalidDataException("Euronext directory columns have changed.");
        return uri;
    }

    // Milan alone lists about 2,500 lines because its global equity segment quotes foreign shares; the bound guards
    // runaway paging, while the gateway's venue query is what proves the list unfiltered.
    private const int MaxTotalRecords = 5000;

    public static EuronextDirectoryPage ReadPage(string body, EuronextMarket market)
    {
        ArgumentNullException.ThrowIfNull(market);
        using var json = JsonDocument.Parse(body);
        var (total, rows) = ReadRows(json.RootElement);
        var page = new EuronextDirectoryPage { TotalRecords = total };
        var identities = new HashSet<(string Isin, string Mic)>();
        foreach (var row in rows)
        {
            var nameCell = Html(row[0].GetString());
            var links = nameCell.DocumentNode.SelectNodes("//a[@href]");
            var name = links?.Count == 1 ? Text(links[0]) : null;
            var isin = PlainCell(row[1].GetString());
            var symbol = PlainCell(row[2].GetString());
            // A cross-listed line names every Euronext venue quoting it ("XBRU, XPAR"); the one venue in this
            // market's set is the row's listing.
            var venues = PlainCell(row[3].GetString())
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var own = venues.Where(market.MarketIdentifierCodes.Contains).ToList();
            if (
                string.IsNullOrWhiteSpace(name)
                || name.Length > 500
                || !InternationalSecurityIdentifiers.IsValidIsin(isin)
                || string.IsNullOrWhiteSpace(symbol)
                || symbol.Length > 32
                || venues.Length == 0
                || venues.Distinct(StringComparer.Ordinal).Count() != venues.Length
                || venues.Any(venue => EuronextMarket.ByMarketIdentifierCode(venue) == null)
                || own.Count != 1
            )
                throw new InvalidDataException(
                    "Euronext directory row lacks valid stated listing identity."
                );
            var mic = own[0];
            var source = SameOrigin(links[0].GetAttributeValue("href", null));
            // The link is the product page of the venue Euronext homes the instrument on, which for a cross-listed
            // line is a sibling market's.
            var primary = venues.FirstOrDefault(venue =>
                source.AbsolutePath == $"/en/product/equities/{isin}-{venue}"
            );
            if (primary == null || source.Query.Length != 0 || source.Fragment.Length != 0)
                throw new InvalidDataException(
                    "Euronext product link conflicts with its stated ISIN and market."
                );
            if (!identities.Add((isin, mic)))
                throw new InvalidDataException("Euronext directory repeats a listing identity.");
            var currency = LastPriceCurrency(row[4].GetString());
            page.Listings.Add(
                new EuronextEquityListing
                {
                    Name = name,
                    Isin = isin,
                    Symbol = symbol,
                    MarketIdentifierCode = mic,
                    PrimaryMarketIdentifierCode = primary,
                    ReportedCurrency = currency,
                    SourceUrl = source,
                }
            );
        }
        return page;
    }

    // A product row states its venue only through its product link, so the link must name exactly the row's ISIN and a
    // venue some Euronext directory covers; a venue outside every one is a change of shape, never a row to skip.
    public static EuronextProductPage ReadProductPage(string body)
    {
        using var json = JsonDocument.Parse(body);
        var (total, rows) = ReadRows(json.RootElement);
        var page = new EuronextProductPage { TotalRecords = total };
        var identities = new HashSet<(string Isin, string Mic)>();
        foreach (var row in rows)
        {
            var links = Html(row[0].GetString()).DocumentNode.SelectNodes("//a[@href]");
            var name = links?.Count == 1 ? Text(links[0]) : null;
            var isin = PlainCell(row[1].GetString());
            var symbol = PlainCell(row[2].GetString());
            if (
                string.IsNullOrWhiteSpace(name)
                || name.Length > 500
                || !InternationalSecurityIdentifiers.IsValidIsin(isin)
                || string.IsNullOrWhiteSpace(symbol)
                || symbol.Length > 32
            )
                throw new InvalidDataException(
                    "Euronext product row lacks valid stated listing identity."
                );
            var source = SameOrigin(links[0].GetAttributeValue("href", null));
            const string prefix = "/en/product/etfs/";
            var key = source.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)
                ? source.AbsolutePath[prefix.Length..]
                : "";
            var mic = key.Length == isin.Length + 5 && key[isin.Length] == '-' ? key[^4..] : null;
            if (
                mic == null
                || key[..isin.Length] != isin
                || EuronextMarket.ByVenue(mic) == null
                || source.Query.Length != 0
                || source.Fragment.Length != 0
            )
                throw new InvalidDataException(
                    "Euronext product link does not name the row's ISIN on a Euronext venue."
                );
            if (!identities.Add((isin, mic)))
                throw new InvalidDataException("Euronext product list repeats a listing identity.");
            page.Listings.Add(
                new EuronextProductListing
                {
                    Name = name,
                    Isin = isin,
                    Symbol = symbol,
                    MarketIdentifierCode = mic,
                    ReportedCurrency = LastPriceCurrency(row[4].GetString()),
                    SourceUrl = source,
                }
            );
        }
        return page;
    }

    // Both lists share the DataTables envelope and seven string cells a row; an empty or filtered total is refused,
    // since a short list would withdraw live listings.
    private static (int Total, List<JsonElement> Rows) ReadRows(JsonElement root)
    {
        if (
            !root.TryGetProperty("iTotalRecords", out var totalValue)
            || !totalValue.TryGetInt32(out var total)
            || !root.TryGetProperty("iTotalDisplayRecords", out var displayedValue)
            || !displayedValue.TryGetInt32(out var displayed)
            || total <= 0
            || total != displayed
            || total > MaxTotalRecords
        )
            throw new InvalidDataException(
                "Euronext directory must report a non-empty, unfiltered bounded total."
            );
        if (
            !root.TryGetProperty("aaData", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0
            || data.GetArrayLength() > total
        )
            throw new InvalidDataException(
                "Euronext directory rows are incomplete or inconsistent."
            );
        var rows = data.EnumerateArray().ToList();
        if (
            rows.Any(row =>
                row.ValueKind != JsonValueKind.Array
                || row.GetArrayLength() != 7
                || row.EnumerateArray().Any(cell => cell.ValueKind != JsonValueKind.String)
            )
        )
            throw new InvalidDataException("Euronext directory row has an unexpected shape.");
        return (total, rows);
    }

    // The trading currency is the token before the last price, verbatim (case carries the unit); a line that has not
    // traded shows "-" and states none.
    private static string LastPriceCurrency(string cell)
    {
        var node = Html(cell)
            .DocumentNode.SelectSingleNode(
                "//*[contains(concat(' ', normalize-space(@class), ' '), ' pd_currency_es ')]"
            );
        var currency =
            node == null
                ? null
                : string.Concat(
                        node.ChildNodes.Where(child => child.NodeType == HtmlNodeType.Text)
                            .Select(Text)
                    )
                    .Trim();
        return currency is "" or "-" ? null : currency;
    }

    public static Uri ValidateProductUrl(EuronextEquityListing listing)
    {
        if (
            listing == null
            || !InternationalSecurityIdentifiers.IsValidIsin(listing.Isin)
            || EuronextMarket.ByMarketIdentifierCode(listing.MarketIdentifierCode) == null
            || string.IsNullOrWhiteSpace(listing.Symbol)
            || listing.Symbol.Length > 32
        )
            throw new InvalidDataException("A stated Euronext listing identity is required.");
        if (listing.SourceUrl is not { IsAbsoluteUri: true })
            throw new InvalidDataException("An absolute source product URL is required.");
        var source = SameOrigin(listing.SourceUrl.AbsoluteUri);
        if (
            source.AbsolutePath
                != $"/en/product/equities/{listing.Isin}-{listing.MarketIdentifierCode}"
            || source.Query.Length != 0
            || source.Fragment.Length != 0
        )
            throw new InvalidDataException(
                "Euronext product link conflicts with its stated listing."
            );
        return source;
    }

    public static EuronextInstrumentIdentity ReadInstrumentIdentity(
        EuronextEquityListing listing,
        string html
    )
    {
        var sourceUrl = ValidateProductUrl(listing);
        var document = Html(html);
        var settings = document.DocumentNode.SelectNodes(
            "//script[@data-drupal-selector='drupal-settings-json']"
        );
        if (settings?.Count != 1)
            throw new InvalidDataException("Expected one Euronext product settings document.");
        using var json = JsonDocument.Parse(settings[0].InnerHtml);
        // Other global settings may contain unrelated example instruments; only this node names the product.
        if (
            !json.RootElement.TryGetProperty("custom", out var custom)
            || custom.ValueKind != JsonValueKind.Object
            || !custom.TryGetProperty("instrument", out var instrument)
            || instrument.ValueKind != JsonValueKind.Object
        )
            throw new InvalidDataException("Euronext product identity is absent.");
        var isin = RequiredString(instrument, "isin", 12);
        var mic = RequiredString(instrument, "mic", 4);
        var symbol = RequiredString(instrument, "symbol", 32);
        var type = RequiredString(instrument, "type", 32);
        if (
            isin != listing.Isin
            || mic != listing.MarketIdentifierCode
            || symbol != listing.Symbol
            || type != "STOCK"
            || RequiredString(instrument, "product_data", 32) != $"{isin}-{mic}"
            || RequiredString(instrument, "url_type", 32) != "equities"
        )
            throw new InvalidDataException(
                "Euronext product identity conflicts with the directory record."
            );
        return new EuronextInstrumentIdentity
        {
            Isin = isin,
            MarketIdentifierCode = mic,
            Symbol = symbol,
            Name = RequiredString(instrument, "name", 500),
            IssuerCode = RequiredString(instrument, "issuer_code", 128),
            SourceInstrumentType = type,
            SourceUrl = sourceUrl,
            RawInstrumentJson = instrument.GetRawText(),
        };
    }

    private static string RequiredString(JsonElement node, string key, int maxLength)
    {
        if (
            !node.TryGetProperty(key, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString())
            || value.GetString().Length > maxLength
        )
            throw new InvalidDataException($"Euronext product identity is missing {key}.");
        return value.GetString();
    }

    private static Uri SameOrigin(string value)
    {
        if (
            string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(Origin, value, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host != Origin.Host
            || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0
        )
            throw new InvalidDataException(
                "Euronext source URL must remain on its official HTTPS origin."
            );
        return uri;
    }

    private static HtmlDocument Html(string value)
    {
        var document = new HtmlDocument();
        document.LoadHtml(value ?? "");
        return document;
    }

    private static string PlainCell(string value) => Text(Html(value).DocumentNode);

    private static string Text(HtmlNode node) => HtmlEntity.DeEntitize(node.InnerText).Trim();
}
