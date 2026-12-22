namespace Equibles.Integrations.NasdaqNordic;

// One Nordic exchange the screener serves: the market code names the list and each category's exchange label
// is what the instrument reply must state for a line of that list.
public sealed record NasdaqNordicMarket(
    string Slug,
    string MarketCode,
    string MainMarketIdentifierCode,
    string MainMarketExchange,
    string FirstNorthIdentifierCode,
    string FirstNorthExchange
)
{
    private const string AuctionSuffix = " Auction";

    // The codes the FIRDS register files each board's lines under: its lit book, its Nordic@Mid and Auction on Demand
    // segments and, for First North, the SME growth-market code. A line that changes board changes set.
    public IReadOnlyList<string> MainMarketRegisterCodes { get; init; }
    public IReadOnlyList<string> FirstNorthRegisterCodes { get; init; }

    // How the exchange's notices write its First North board; they write the main market as MainMarketExchange.
    public string FirstNorthNoticeName { get; init; }

    // The label that marks a notice feed's item as this exchange's own. Stockholm's market label is shared with the
    // group's derivatives and clearing notices, so Stockholm is told by its publisher.
    public string NoticeOrigin { get; init; }

    public static readonly NasdaqNordicMarket Stockholm = new(
        "stockholm",
        "STO",
        "XSTO",
        "Nasdaq Stockholm",
        "FNSE",
        "First North GM Sweden"
    )
    {
        MainMarketRegisterCodes = ["XSTO", "DSTO", "MSTO"],
        FirstNorthRegisterCodes = ["FNSE", "DNSE", "MNSE", "SSME"],
        FirstNorthNoticeName = "Nasdaq First North Growth Market Sweden",
        NoticeOrigin = "Nasdaq Stockholm AB",
    };
    public static readonly NasdaqNordicMarket Helsinki = new(
        "helsinki",
        "HEL",
        "XHEL",
        "Nasdaq Helsinki",
        "FNFI",
        "First North GM Finland"
    )
    {
        MainMarketRegisterCodes = ["XHEL", "DHEL", "MHEL"],
        FirstNorthRegisterCodes = ["FNFI", "DNFI", "MNFI", "FSME"],
        FirstNorthNoticeName = "Nasdaq First North Growth Market Finland",
        NoticeOrigin = "NASDAQ OMX Helsinki Oy",
    };
    public static readonly NasdaqNordicMarket Copenhagen = new(
        "copenhagen",
        "CPH",
        "XCSE",
        "Nasdaq Copenhagen",
        "FNDK",
        "First North GM Denmark"
    )
    {
        MainMarketRegisterCodes = ["XCSE", "DCSE", "MCSE"],
        FirstNorthRegisterCodes = ["FNDK", "DNDK", "MNDK", "DSME"],
        FirstNorthNoticeName = "Nasdaq First North Growth Market Denmark",
        NoticeOrigin = "NASDAQ OMX Copenhagen A/S",
    };

    public static readonly IReadOnlyList<NasdaqNordicMarket> All =
    [
        Stockholm,
        Helsinki,
        Copenhagen,
    ];

    public static readonly IReadOnlyList<NasdaqNordicCategory> Categories =
    [
        NasdaqNordicCategory.MainMarket,
        NasdaqNordicCategory.FirstNorth,
    ];

    public static NasdaqNordicMarket FromSlug(string slug) =>
        All.FirstOrDefault(market => market.Slug == slug);

    public string MarketIdentifierCode(NasdaqNordicCategory category) =>
        category == NasdaqNordicCategory.MainMarket
            ? MainMarketIdentifierCode
            : FirstNorthIdentifierCode;

    public string ExchangeLabel(NasdaqNordicCategory category) =>
        category == NasdaqNordicCategory.MainMarket ? MainMarketExchange : FirstNorthExchange;

    // A line too illiquid for continuous trading is quoted in periodic auctions, and the instrument reply names
    // the trading model after the exchange: the venue is the same one, so both spellings confirm the same list.
    public IReadOnlyList<string> ExchangeLabels(NasdaqNordicCategory category) =>
        [ExchangeLabel(category), ExchangeLabel(category) + AuctionSuffix];

    public IReadOnlyList<string> RegisterCodes(NasdaqNordicCategory category) =>
        category == NasdaqNordicCategory.MainMarket
            ? MainMarketRegisterCodes
            : FirstNorthRegisterCodes;

    public string NoticeName(NasdaqNordicCategory category) =>
        category == NasdaqNordicCategory.MainMarket ? MainMarketExchange : FirstNorthNoticeName;

    public NasdaqNordicCategory? CategoryOf(string marketIdentifierCode) =>
        marketIdentifierCode == MainMarketIdentifierCode ? NasdaqNordicCategory.MainMarket
        : marketIdentifierCode == FirstNorthIdentifierCode ? NasdaqNordicCategory.FirstNorth
        : null;
}

public enum NasdaqNordicCategory
{
    MainMarket,
    FirstNorth,
}
