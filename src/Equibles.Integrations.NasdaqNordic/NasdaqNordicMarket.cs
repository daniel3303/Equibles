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

    // The market the exchange's notices are filed under in the publisher's search. Stockholm's is the whole group's, so a
    // notice is told to be the exchange's own by its publisher.
    public string NoticeMarket { get; init; }

    // The publisher's names for the exchange: the search and the page can spell it differently.
    public IReadOnlyList<string> NoticePublishers { get; init; }

    // The search's category of the main market's share notices; First North's is the same on every exchange.
    public string MainMarketNoticeCategory { get; init; }
    public const string FirstNorthNoticeCategory = "First North Growth Market - Equities";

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
        NoticeMarket = "NASDAQ OMX Nordic",
        NoticePublishers = ["Nasdaq Stockholm AB"],
        MainMarketNoticeCategory = "Equity Market information",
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
        NoticeMarket = "NASDAQ OMX Helsinki Oy",
        NoticePublishers = ["Nasdaq Helsinki Oy", "Nasdaq Helsinki Ltd"],
        MainMarketNoticeCategory = "Announcement from the exchange",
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
        NoticeMarket = "NASDAQ OMX Copenhagen A/S",
        NoticePublishers = ["Nasdaq Copenhagen A/S", "First North Denmark"],
        MainMarketNoticeCategory = "Equity Market information",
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

    public string NoticeCategory(NasdaqNordicCategory category) =>
        category == NasdaqNordicCategory.MainMarket
            ? MainMarketNoticeCategory
            : FirstNorthNoticeCategory;

    // The exchange and board a share notice is filed under; null when it is filed anywhere else.
    public static (NasdaqNordicMarket Market, NasdaqNordicCategory Board)? NoticeBoard(
        string publisher,
        string noticeCategory
    ) =>
        All.Where(market => market.NoticePublishers.Contains(publisher, StringComparer.Ordinal))
            .SelectMany(market => Categories.Select(board => (Market: market, Board: board)))
            .Where(filed => filed.Market.NoticeCategory(filed.Board) == noticeCategory)
            .Select(filed => ((NasdaqNordicMarket, NasdaqNordicCategory)?)filed)
            .FirstOrDefault();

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
