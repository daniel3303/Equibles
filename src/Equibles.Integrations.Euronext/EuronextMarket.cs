namespace Equibles.Integrations.Euronext;

// Euronext publishes one directory per location; the slug is the URL segment and the MIC set is what
// the gateway must cover exactly, or the snapshot is filtered and cannot withdraw absent listings.
// Its exchange-traded product list is a second directory whose gateway covers its own venue set, which differs from
// the equities set (Amsterdam's adds ALXA, Milan's ETFs trade on ETFP), so each set is a market definition apart.
public sealed record EuronextMarket(
    string Slug,
    IReadOnlySet<string> MarketIdentifierCodes,
    string TradesLocationCode,
    IReadOnlySet<string> ProductMarketIdentifierCodes,
    bool ListsProducts
)
{
    private static readonly Uri Origin = new("https://live.euronext.com");

    public static readonly EuronextMarket Paris = new(
        "paris",
        Set("ALXP", "XMLI", "XPAR", "XPMC"),
        "PAR",
        Set("ALXP", "XMLI", "XPAR", "XPMC"),
        ListsProducts: true
    );
    public static readonly EuronextMarket Amsterdam = new(
        "amsterdam",
        Set("TNLA", "XAMC", "XAMS"),
        "AMS",
        Set("ALXA", "XAMC", "XAMS"),
        ListsProducts: true
    );
    public static readonly EuronextMarket Brussels = new(
        "brussels",
        Set("ALXB", "ENXB", "MLXB", "TNLB", "XBRU"),
        "BRU",
        Set("ALXB", "ENXB", "XBRU"),
        ListsProducts: true
    );

    // Dublin's and Lisbon's product lists name their venues but held no line when this was written (2026-12-08: total
    // 0 on both gateways), and a capture refuses an empty list, so they are not read; the sets still let another
    // market's row linked to one of their venues be read as a Euronext line, which no read list claims.
    public static readonly EuronextMarket Dublin = new(
        "dublin",
        Set("XACD", "XATL", "XESM", "XMSM"),
        "DUB",
        Set("XDUB", "XMSM"),
        ListsProducts: false
    );
    public static readonly EuronextMarket Oslo = new(
        "oslo",
        Set("MERK", "XOAS", "XOSL"),
        "OSL",
        Set("XOAM", "XOAS", "XOBD", "XOSL"),
        ListsProducts: true
    );

    // Milan's funds trade on ETFplus (ETFP), a venue the catalog's Milan market does not store, so its list is not
    // read; the set still lets another market's row linked to ETFP be read as a Euronext line, which no read list claims.
    public static readonly EuronextMarket Milan = new(
        "milan",
        Set("BGEM", "ETLX", "EXGM", "MIVX", "MTAA", "MTAH"),
        "MIL",
        Set("ETFP", "MTAA"),
        ListsProducts: false
    );
    public static readonly EuronextMarket Lisbon = new(
        "lisbon",
        Set("ALXL", "ENXL", "XLIS"),
        "LIS",
        Set("XLIS"),
        ListsProducts: false
    );

    public static readonly IReadOnlyList<EuronextMarket> All =
    [
        Paris,
        Amsterdam,
        Brussels,
        Dublin,
        Oslo,
        Milan,
        Lisbon,
    ];

    public static EuronextMarket FromSlug(string slug) =>
        All.FirstOrDefault(market => market.Slug == slug);

    public static EuronextMarket ByTradesLocation(string locationCode) =>
        All.FirstOrDefault(market => market.TradesLocationCode == locationCode);

    public static EuronextMarket ByMarketIdentifierCode(string mic) =>
        mic == null
            ? null
            : All.FirstOrDefault(market => market.MarketIdentifierCodes.Contains(mic));

    // The market whose share or product directory covers the venue; null for a venue no Euronext directory names.
    public static EuronextMarket ByVenue(string mic) =>
        mic == null
            ? null
            : All.FirstOrDefault(market =>
                market.MarketIdentifierCodes.Contains(mic)
                || market.ProductMarketIdentifierCodes.Contains(mic)
            );

    public Uri DirectoryUrl => new(Origin, $"/en/markets/{Slug}/equities/list");
    public string GatewayPath => $"/en/product_directory/data/stocks-{Slug}";
    public Uri ProductDirectoryUrl => new(Origin, $"/en/markets/{Slug}/etfs/list");
    public string ProductGatewayPath => $"/en/product_directory/data/etfs-{Slug}";

    private static IReadOnlySet<string> Set(params string[] mics) =>
        new HashSet<string>(mics, StringComparer.Ordinal);
}
