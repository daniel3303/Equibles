using Equibles.CommonStocks.Data.Models;

namespace Equibles.EquityMarkets.Data.Catalog;

// Code-owned like the index catalog: a market exists here before any row can name it, and every
// suffix and time zone below was verified against the venue before being written.
public static class EquityMarketCatalog
{
    // What Euronext and Nasdaq Nordic list as a company's only equity line, read from their FIRDS rows: the equity
    // certificates of Norwegian savings banks, French cooperative banks' certificates and Finnish cooperatives' shares
    // (EM), Dutch certificates of shares and the Norwegian and Swedish receipts of companies registered abroad (ED),
    // and a share the register classes as convertible (EC). London and the German venues quote thousands of receipts
    // of companies listed outside FIRDS, which the register cannot tell from these, so they name none.
    // Declared before All, which reads it while the markets are built.
    private static readonly string[] OnlyLineEquityClasses = ["EC", "ED", "EM"];

    public const string RegisterDirectorySource = "register-led";

    public static readonly IReadOnlyList<EquityMarket> All =
    [
        Euronext(
            "euronext-paris",
            "Euronext Paris",
            "FR",
            ["XPAR", "ALXP", "XMLI", "XPMC"],
            ".PA",
            "Europe/Paris",
            "PAR",
            printsProducts: true
        ),
        Euronext(
            "euronext-amsterdam",
            "Euronext Amsterdam",
            "NL",
            ["XAMS", "TNLA", "XAMC"],
            ".AS",
            "Europe/Amsterdam",
            "AMS",
            printsProducts: true
        ),
        Euronext(
            "euronext-brussels",
            "Euronext Brussels",
            "BE",
            ["XBRU", "ALXB", "ENXB", "MLXB", "TNLB"],
            ".BR",
            "Europe/Brussels",
            "BRU",
            printsProducts: true
        ),
        Euronext(
            "euronext-dublin",
            "Euronext Dublin",
            "IE",
            ["XMSM", "XESM", "XACD", "XATL"],
            ".IR",
            "Europe/Dublin",
            "DUB",
            open: new(8, 0),
            close: new(16, 28),
            auction: new(16, 30)
        ),
        Euronext(
            "euronext-oslo",
            "Euronext Oslo",
            "NO",
            ["XOSL", "XOAS", "MERK"],
            ".OL",
            "Europe/Oslo",
            "OSL",
            "NOK",
            close: new(16, 20),
            auction: new(16, 25),
            printsProducts: true
        ),
        // ETFplus (ETFP) is the segment Milan's exchange-traded funds, commodities and notes trade on, and FIRDS files
        // their lines under that code; no share trades there, so it adds product lines only. Milan's funds file prints
        // those lines on ETFP.
        Euronext(
            "euronext-milan",
            "Euronext Milan",
            "IT",
            ["MTAA", "MTAH", "EXGM", "ETLX", "BGEM", "MIVX", "ETFP"],
            ".MI",
            "Europe/Rome",
            "MIL",
            printsProducts: true
        ) with
        {
            ExtendedSessionCodes = ["MTAH"],
            // ETLX lines carry no price history of their own and repeat BGEM's, so only BGEM admits second lines.
            SecondLineCodes = ["BGEM"],
            OperatingCode = "XMIL",
        },
        Euronext(
            "euronext-lisbon",
            "Euronext Lisbon",
            "PT",
            ["XLIS", "ENXL", "ALXL"],
            ".LS",
            "Europe/Lisbon",
            "LIS",
            open: new(8, 0),
            close: new(16, 30),
            auction: new(16, 35)
        ),
        // Xetra's file and FIRDS place a German share's home on any German exchange (Volkswagen's is Hannover), so home is
        // each exchange's operating MIC plus its regulated and MTF segments, never SI, DLT or non-financial codes.
        // Deutsche Börse's delayed post-trade parts (location DETR) print shares, funds and exchange-traded notes alike.
        // Trading runs 09:00 to the closing auction's end at 17:35, trade-at-close to 17:40:
        // https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Xetra/continuous-trading-with-auctions
        new(
            "xetra",
            "Xetra",
            "DE",
            ["XETR"],
            "EUR",
            ".DE",
            "Europe/Berlin",
            new(9, 0),
            new(17, 30),
            new(17, 35),
            DirectorySource: "xetra",
            DelayedTradeSource: "xetra",
            DelayedTradeLocationCode: "DETR",
            FirdsVenueCodes: ["XETA", "XETB", "XETS"],
            HomeVenueCodes:
            [
                "XETR",
                "XETA",
                "XETB",
                "XETS",
                "XETU",
                "XETV",
                "XETW",
                "XEMA",
                "XEMB",
                "XEMI",
                "XFRA",
                "FRAA",
                "FRAB",
                "FRAS",
                "FRAU",
                "FRAV",
                "FRAW",
                "XSTU",
                "STUA",
                "STUB",
                "STUC",
                "STUD",
                "STUE",
                "STUF",
                "STUH",
                "XCTS",
                "XMUN",
                "MUNA",
                "MUNB",
                "MUNC",
                "MUND",
                "XDUS",
                "DUSA",
                "DUSB",
                "DUSC",
                "DUSD",
                "XHAM",
                "HAMA",
                "HAMB",
                "HAMM",
                "HAMN",
                "HAMP",
                "HAMQ",
                "HAMY",
                "HAMZ",
                "XHAN",
                "HANA",
                "HANB",
                "HANC",
                "HAND",
                "XBER",
                "BERA",
                "BERB",
                "BERC",
                "EQTA",
                "EQTB",
                "EQTC",
                "XEQU",
                "TGAT",
                "XGAT",
                "XGRM",
            ],
            HomeRequiresIssuerRequest: true
        )
        {
            SecondLineCodes = ["XETR"],
        },
        // FIRDS files a Nasdaq main-market share under the lit book and its Nordic@Mid and Auction on Demand
        // segments, and a First North share under those two segments and the SME growth-market code; the home is any.
        Nasdaq(
            "nasdaq-stockholm",
            "Nasdaq Stockholm",
            "SE",
            ["XSTO", "FNSE"],
            ["XSTO", "DSTO", "MSTO", "FNSE", "DNSE", "MNSE", "SSME"],
            "SEK",
            ".ST",
            "Europe/Stockholm",
            new(9, 0),
            new(17, 25),
            new(17, 30)
        ),
        Nasdaq(
            "nasdaq-helsinki",
            "Nasdaq Helsinki",
            "FI",
            ["XHEL", "FNFI"],
            ["XHEL", "DHEL", "MHEL", "FNFI", "DNFI", "MNFI", "FSME"],
            "EUR",
            ".HE",
            "Europe/Helsinki",
            new(10, 0),
            new(18, 25),
            new(18, 30)
        ),
        Nasdaq(
            "nasdaq-copenhagen",
            "Nasdaq Copenhagen",
            "DK",
            ["XCSE", "FNDK"],
            ["XCSE", "DCSE", "MCSE", "FNDK", "DNDK", "MNDK", "DSME"],
            "DKK",
            ".CO",
            "Europe/Copenhagen",
            new(9, 0),
            new(16, 55),
            new(17, 0)
        ),
        // FIRDS also files a Madrid share on DMAD, the continuous market's dark midpoint book. The continuous market runs
        // 09:00 to 17:30, the closing auction to 17:35 and trading at last to 17:45:
        // https://www.bolsasymercados.es/es/bme-exchange/horario-del-mercado.html
        new(
            "bme",
            "Bolsas y Mercados Españoles",
            "ES",
            ["XMAD"],
            "EUR",
            ".MC",
            "Europe/Madrid",
            new(9, 0),
            new(17, 30),
            new(17, 35),
            DirectorySource: "bme",
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsVenueCodes: ["XMAD", "DMAD"],
            HomeVenueCodes: ["XMAD", "DMAD"]
        ),
        // Session schedule per segment: https://www.gpw.pl/szczegoly-sesji
        // The main market's session archive (https://www.gpw.pl/archiwum-notowan) repairs its daily bars, and its
        // per-instrument archive holds the history of the lines the register records as terminated since 2020.
        new(
            "gpw",
            "Warsaw Stock Exchange",
            "PL",
            ["XWAR"],
            "PLN",
            ".WA",
            "Europe/Warsaw",
            new(9, 0),
            new(17, 0),
            new(17, 5),
            DirectorySource: "gpw",
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null
        )
        {
            SessionResultsSource = "gpw",
            RetiredLineSource = "gpw",
            RetiredLinesSince = new DateOnly(2020, 1, 1),
        },
        // These markets use official instrument identifiers, independently of the European FIRDS universe. The three
        // Chinese exchanges each trade 09:30 to 11:30 and 13:00 to 14:57, then run a closing call to 15:00.
        // Shanghai: https://english.sse.com.cn/start/trading/schedule/
        new(
            "shanghai",
            "Shanghai Stock Exchange",
            "CN",
            ["XSHG"],
            "CNY",
            ".SS",
            "Asia/Shanghai",
            new(9, 30),
            new(14, 57),
            new(15, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(11, 30),
            MiddayBreakEnd = new(13, 0),
        },
        // Shenzhen: https://www.szse.cn/English/services/trading/tradOverview/index.html
        new(
            "shenzhen",
            "Shenzhen Stock Exchange",
            "CN",
            ["XSHE"],
            "CNY",
            ".SZ",
            "Asia/Shanghai",
            new(9, 30),
            new(14, 57),
            new(15, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(11, 30),
            MiddayBreakEnd = new(13, 0),
        },
        // Beijing, trading rules 2.3.2: https://www.bse.cn/jygl_list/200028217.html
        new(
            "beijing",
            "Beijing Stock Exchange",
            "CN",
            ["BJSE"],
            "CNY",
            SymbolSuffix: null,
            "Asia/Shanghai",
            new(9, 30),
            new(14, 57),
            new(15, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(11, 30),
            MiddayBreakEnd = new(13, 0),
        },
        // A morning session 09:30 to 12:00 and an afternoon session 13:00 to 16:00, then the closing auction session
        // to a random close between 16:08 and 16:10; a half day trades only the morning session:
        // https://www.hkex.com.hk/Services/Trading-hours-and-Severe-Weather-Arrangements/Trading-Hours/Securities-Market
        new(
            "hong-kong",
            "Hong Kong Stock Exchange",
            "HK",
            ["XHKG"],
            "HKD",
            ".HK",
            "Asia/Hong_Kong",
            new(9, 30),
            new(16, 0),
            new(16, 10),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null,
            NumericTickerWidth: 5
        )
        {
            MiddayBreakStart = new(12, 0),
            MiddayBreakEnd = new(13, 0),
        },
        // Japan has no FIRDS register either; the JPX list of TSE-listed issues states every listing. The regular
        // period runs 09:00 to 15:30 Tokyo time with a lunch break from 11:30 to 12:30, continuous trading prints
        // until 15:24 and the closing auction uncrosses at 15:30, as JPX publishes at
        // https://www.jpx.co.jp/english/equities/trading/domestic/01.html (typed here: JPX pages are never fetched).
        // Ahead of London, so a Tokyo line holds the presentation over a London line of its share.
        new(
            "tokyo",
            "Tokyo Stock Exchange",
            "JP",
            ["XTKS"],
            "JPY",
            ".T",
            "Asia/Tokyo",
            new(9, 0),
            new(15, 25),
            new(15, 30),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(11, 30),
            MiddayBreakEnd = new(12, 30),
        },
        // Canada has no FIRDS register, so a host-owned venue directory states every listing. Continuous trading
        // prints from 09:30 to 15:59 on each venue; only TSX runs a closing call, which prints at 16:00. Hours:
        // https://www.tsx.com/en/trading/calendars-and-trading-hours/trading-hours (TSX and TSX Venture),
        // https://www.thecse.com/trading/trading-resources/ and https://www.cboe.com/about/hours/canadian-equities
        Canadian("tsx", "Toronto Stock Exchange", "XTSE", ".TO"),
        Canadian("tsx-venture", "TSX Venture Exchange", "XTSX", ".V"),
        Canadian("cse", "Canadian Securities Exchange", "XCNQ", ".CN"),
        Canadian("cboe-canada", "Cboe Canada", "NEOE", ".NE"),
        // India has no FIRDS register either; each exchange's own list states its listings, and one ISIN names a
        // share on both venues. Continuous trading runs 09:15 to 15:30 India time with no closing auction: the
        // close is the last half hour's volume-weighted price. NSE precedes BSE, so an NSE line holds the
        // presentation when a share trades on both.
        Indian("nse", "National Stock Exchange of India", "XNSE", ".NS"),
        Indian("bse", "BSE", "XBOM", ".BO"),
        // Brazil has no FIRDS register either; a host-owned directory states B3's listings. Continuous trading
        // opens at 10:00 in São Paulo and ends at 15:55 in New York, with the closing call uncrossing five
        // minutes later, so the São Paulo close moves an hour with US daylight saving. ".SA" is the suffix
        // people write after a B3 ticker. Hours of the cash market:
        // https://www.b3.com.br/en_us/solutions/platforms/puma-trading-system/for-members-and-traders/trading-hours/equities/
        new(
            "sao-paulo",
            "B3",
            "BR",
            ["BVMF"],
            "BRL",
            ".SA",
            "America/Sao_Paulo",
            new(10, 0),
            new(17, 55),
            new(18, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            CloseTimeZoneId = "America/New_York",
        },
        // South Korea has no FIRDS register either; each Korea Exchange board is catalogued under its ISO 10383
        // MIC (KOSPI on XKRX, KOSDAQ on XKOS, KONEX on XKON) with no midday break: continuous trading runs 09:00
        // to 15:20 Seoul time and the closing call uncrosses at 15:30. KONEX carries no caller suffix. KOSPI
        // precedes KOSDAQ, KONEX and London so a main-board line holds the presentation over a London receipt.
        Korean("kospi", "KOSPI", "XKRX", ".KS"),
        Korean("kosdaq", "KOSDAQ", "XKOS", ".KQ"),
        Korean("konex", "KONEX", "XKON", suffix: null),
        // Australia has no FIRDS register either; a host-owned directory states the ASX's listings. Normal trading
        // opens at 10:00 Sydney time (groups of codes open in turn over the first ten minutes) and runs to 16:00, then
        // the closing single price auction uncrosses at a random moment between 16:10 and 16:11, written here as the
        // window's end like Hong Kong's random close. Typed from ASX's published trading hours, not read from its
        // prints: https://www.asx.com.au/markets/market-resources/trading-hours-calendar/cash-market-trading-hours
        // ASX lines precede London, so a Sydney line holds the presentation over a London line of its share.
        new(
            "asx",
            "Australian Securities Exchange",
            "AU",
            ["XASX"],
            "AUD",
            ".AX",
            "Australia/Sydney",
            new(10, 0),
            new(16, 0),
            new(16, 11),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        ),
        // Switzerland has no FIRDS register either; a host-owned directory states the SIX Swiss Exchange's listings with
        // their ISINs, in francs, dollars or euros. Continuous trading runs 09:00 to 17:20 Zurich time, the closing
        // auction runs to 17:30, and trading at last follows to 17:40 at the closing price. Typed from SIX's published
        // trading hours, not read from its prints:
        // https://www.six-group.com/en/products-services/the-swiss-stock-exchange/trading/trading-provisions/trading-hours.html
        // SIX lines precede London, so a Zurich line holds the presentation over a London line of its share.
        new(
            "six",
            "SIX Swiss Exchange",
            "CH",
            ["XSWX"],
            "CHF",
            ".SW",
            "Europe/Zurich",
            new(9, 0),
            new(17, 20),
            new(17, 30),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            AllowsRequestedLinesElsewhere = true,
        },
        // Singapore has no FIRDS register either; a host-owned directory states SGX's listings with their ISINs, each in
        // the currency its line trades in. Continuous trading runs 09:00 to 12:00 and 13:00 to 17:00 Singapore time, the
        // closing routine ends at 17:06, and trade at close follows to 17:16 at the closing price. Typed from SGX-ST
        // Regulatory Notice 8.2.1, not read from its prints, so provisional until they confirm it:
        // https://rulebook.sgx.com/rulebook/regulatory-notice-821-trading-hours-market-phases-application-market-phases-and-principles
        // Every line is stored under the operating code XSES; ISO 10383 also gives Catalist (XSCA) and the Global
        // Listing board (XSGL) segment codes, and a share homed on either is homed here.
        // SGX lines precede London, so a Singapore line holds the presentation over a London line of its share.
        new(
            "sgx",
            "Singapore Exchange",
            "SG",
            ["XSES"],
            "SGD",
            ".SI",
            "Asia/Singapore",
            new(9, 0),
            new(17, 0),
            new(17, 6),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            HomeVenueCodes: ["XSES", "XSCA", "XSGL"],
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(12, 0),
            MiddayBreakEnd = new(13, 0),
            AllowsRequestedLinesElsewhere = true,
        },
        // Taiwan has no FIRDS register either; a host-owned directory states each exchange's listings with their ISINs.
        // ISO 10383 gives neither exchange a segment code, so the Taiwan Innovation Board trades under XTAI. Continuous
        // trading runs 09:00 to 13:25 Taipei time with no midday break and the closing call uncrosses at 13:30, or at
        // 13:33 for a stock whose indicative price moved more than 3.5% in the last minute. Typed from each exchange's
        // published trading mechanism, not read from its prints, so provisional until they confirm it:
        // https://www.twse.com.tw/en/products/system/trading.html
        // https://www.tpex.org.tw/en-us/mainboard/trading/rules/system.html
        // Both precede London, so a Taipei line holds the presentation over a London line of its share.
        Taiwanese("twse", "Taiwan Stock Exchange", "XTAI", ".TW"),
        Taiwanese("tpex", "Taipei Exchange", "ROCO", ".TWO"),
        // Indonesia has no FIRDS register either; a host-owned directory states the Indonesia Stock Exchange's shares, and
        // their ISINs come from the central depository's register. Continuous trading on the regular board runs 09:00 to
        // 15:50 Jakarta time with a break from 12:00 to 13:30, or from 11:30 to 14:00 on Fridays; pre-closing order entry
        // ends by 15:59:59 and its matching by 16:01:59, so the closing auction ends at 16:02. Trading at the closing price
        // follows to 16:15 and moves nothing. Typed from the exchange's published trading hours (rule Kep-00158/BEI/10-2026),
        // not read from its prints, so provisional until they confirm it:
        // https://www.idx.co.id/id/produk-layanan/jam-dan-mekanisme-perdagangan/
        // No suffix: no source read so far states the one people write after an Indonesian ticker.
        // IDX lines precede London, so a Jakarta line holds the presentation over a London line of its share.
        new(
            "idx",
            "Indonesia Stock Exchange",
            "ID",
            ["XIDX"],
            "IDR",
            SymbolSuffix: null,
            "Asia/Jakarta",
            new(9, 0),
            new(15, 50),
            new(16, 2),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(12, 0),
            MiddayBreakEnd = new(13, 30),
            MiddayBreakOverrides = new Dictionary<DayOfWeek, (TimeOnly Start, TimeOnly End)>
            {
                [DayOfWeek.Friday] = (new(11, 30), new(14, 0)),
            },
            AllowsRequestedLinesElsewhere = true,
            AwaitsPrices = true,
        },
        // Vietnam has no FIRDS register either; a host-owned directory states the Ho Chi Minh Stock Exchange's listings with
        // their ISINs. Only its own code XSTC is catalogued: the Hanoi exchange (HSTC) and its UPCoM market (XHNX) are other
        // venues. Continuous trading runs 09:15 to 11:30 and 13:00 to 14:30 Ho Chi Minh City time after an opening call from
        // 09:00, and the closing call uncrosses at 14:45; put-through trades to 15:00 set no closing price. Typed from the
        // exchange's investor guide of February 2026. Recorded trades confirm the closing auction and midday break:
        // https://staticfile.hsx.vn/Uploads/UploadDocuments/2453338/HTGD_Quy%20dinh%20can%20biet%20khi%20GDCK%20tren%20HOSE_T2.2026.pdf
        // HOSE lines precede London, so a Ho Chi Minh City line holds the presentation over a London line of its share.
        new(
            "hose",
            "Ho Chi Minh Stock Exchange",
            "VN",
            ["XSTC"],
            "VND",
            ".VN",
            "Asia/Ho_Chi_Minh",
            new(9, 0),
            new(14, 30),
            new(14, 45),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            MiddayBreakStart = new(11, 30),
            MiddayBreakEnd = new(13, 0),
            AllowsRequestedLinesElsewhere = true,
        },
        // The lines US dealers trade over the counter in companies whose home line another market here holds, under OTC
        // Markets' operating code (ISO 10383), never a tier's, since a line changes tier without ending. "US" on a stored
        // listing means SEC's own directory, and its readers take the line's company for an SEC filer, so these lines store
        // QY, a code ISO 3166 leaves to its users.
        new(
            "us-otc",
            "US over-the-counter",
            "QY",
            ["OTCM"],
            "USD",
            SymbolSuffix: null,
            "America/New_York",
            new(9, 30),
            new(16, 0),
            new(16, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            ShownCountryCode = "US",
            NeverPresents = true,
            AnswersBareTickers = true,
            AllowsRequestedLinesElsewhere = true,
        },
        RegisterMarket(
            "vienna",
            "Vienna Stock Exchange",
            "AT",
            ["WBAH", "WBDM"],
            "EUR",
            ".VI",
            "Europe/Vienna",
            "XWBO"
        ) with
        {
            AwaitsPrices = false,
            SessionOpen = new(9, 0),
            SessionClose = new(17, 30),
            ClosingAuctionEnd = new(17, 35),
        },
        RegisterMarket(
            "athens",
            "Athens Exchange",
            "GR",
            ["XATH", "ENAX"],
            "EUR",
            ".AT",
            "Europe/Athens"
        ) with
        {
            SessionOpen = new(10, 30),
            SessionClose = new(17, 0),
            ClosingAuctionEnd = new(17, 9),
        },
        RegisterMarket(
            "bucharest",
            "Bucharest Stock Exchange",
            "RO",
            ["XBSE"],
            "RON",
            ".RO",
            "Europe/Bucharest"
        ) with
        {
            SessionOpen = new(10, 0),
            SessionClose = new(17, 45),
            ClosingAuctionEnd = new(17, 50),
        },
        RegisterMarket(
            "prague",
            "Prague Stock Exchange",
            "CZ",
            ["XPRA", "XPRM"],
            "CZK",
            ".PR",
            "Europe/Prague"
        ) with
        {
            SessionOpen = new(9, 0),
            SessionClose = new(16, 45),
            ClosingAuctionEnd = new(16, 55),
            PreviousClosingHours = (new(2026, 12, 31), new(16, 10), new(16, 15)),
        },
        RegisterMarket(
            "vilnius",
            "Nasdaq Vilnius",
            "LT",
            ["XLIT", "FNLT"],
            "EUR",
            ".VS",
            "Europe/Vilnius"
        ) with
        {
            SessionOpen = new(10, 0),
            SessionClose = new(15, 55),
            ClosingAuctionEnd = new(16, 0),
        },
        RegisterMarket(
            "tallinn",
            "Nasdaq Tallinn",
            "EE",
            ["XTAL", "FNEE"],
            "EUR",
            ".TL",
            "Europe/Tallinn"
        ) with
        {
            SessionOpen = new(10, 0),
            SessionClose = new(15, 55),
            ClosingAuctionEnd = new(16, 0),
        },
        RegisterMarket(
            "riga",
            "Nasdaq Riga",
            "LV",
            ["XRIS", "FNLV"],
            "EUR",
            ".RG",
            "Europe/Riga"
        ) with
        {
            SessionOpen = new(10, 0),
            SessionClose = new(15, 55),
            ClosingAuctionEnd = new(16, 0),
        },
        RegisterMarket(
            "reykjavik",
            "Nasdaq Iceland",
            "IS",
            ["XICE", "FNIS"],
            "ISK",
            ".IC",
            "Atlantic/Reykjavik"
        ) with
        {
            SessionOpen = new(9, 30),
            SessionClose = new(15, 25),
            ClosingAuctionEnd = new(15, 30),
            FirdsVenueCodes = ["XICE", "FNIS", "DICE", "MICE"],
            HomeVenueCodes = ["XICE", "FNIS", "DICE", "MICE"],
        },
        RegisterMarket(
            "budapest",
            "Budapest Stock Exchange",
            "HU",
            ["XBUD"],
            "HUF",
            ".BD",
            "Europe/Budapest"
        ) with
        {
            SessionOpen = new(9, 0),
            SessionClose = new(17, 0),
            ClosingAuctionEnd = new(17, 15),
        },
        // ISO 10383 venue identifiers and IANA market-city time zones.
        // A market opens with its session times, or on its regular week without them.
        // https://www.iso20022.org/market-identifier-codes
        StagedMarket(
            "jse",
            "Johannesburg Stock Exchange",
            "ZA",
            "XJSE",
            "ZAR",
            "Africa/Johannesburg"
        ),
        // No session times are stated: a day settles once its whole Kuala Lumpur day has ended.
        StagedMarket(
            "bursa",
            "Bursa Malaysia",
            "MY",
            "XKLS",
            "MYR",
            "Asia/Kuala_Lumpur",
            suffix: ".KL"
        ) with
        {
            AwaitsPrices = false,
            UseRegularWeekOutsideCalendar = true,
        },
        StagedMarket("set", "Stock Exchange of Thailand", "TH", "XBKK", "THB", "Asia/Bangkok"),
        StagedMarket(
            "bmv",
            "Bolsa Mexicana de Valores",
            "MX",
            "XMEX",
            "MXN",
            "America/Mexico_City"
        ),
        StagedMarket("nzx", "NZX", "NZ", "XNZE", "NZD", "Pacific/Auckland"),
        StagedMarket(
            "tadawul",
            "Saudi Exchange",
            "SA",
            "XSAU",
            "SAR",
            "Asia/Riyadh",
            EquityTradingWeek.SundayToThursday
        ),
        StagedMarket(
            "qse",
            "Qatar Stock Exchange",
            "QA",
            "DSMD",
            "QAR",
            "Asia/Qatar",
            EquityTradingWeek.SundayToThursday
        ),
        StagedMarket(
            "kuwait",
            "Boursa Kuwait",
            "KW",
            "XKUW",
            "KWD",
            "Asia/Kuwait",
            EquityTradingWeek.SundayToThursday
        ),
        StagedMarket("bist", "Borsa Istanbul", "TR", "XIST", "TRY", "Europe/Istanbul"),
        StagedMarket(
            "santiago",
            "Santiago Stock Exchange",
            "CL",
            "XSGO",
            "CLP",
            "America/Santiago"
        ),
        StagedMarket("dfm", "Dubai Financial Market", "AE", "XDFM", "AED", "Asia/Dubai"),
        // Last on purpose: the FCA register homes the EEA issuers' London lines too, so their EEA directories
        // run first and hold the presentation before a London listing of the same share arrives. AIM is its own
        // venue code, so the growth market is a market identifier here rather than a segment of XLON. Trading runs
        // 08:00 to 16:30 (https://www.londonstockexchange.com/en/resources/faqs/personal-investing); half days and
        // closures: https://www.londonstockexchange.com/equities-trading/business-days
        new(
            "lse",
            "London Stock Exchange",
            "GB",
            ["XLON", "AIMX"],
            "GBP",
            ".L",
            "Europe/London",
            new(8, 0),
            new(16, 30),
            new(16, 35),
            DirectorySource: "lse",
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: "FCA"
        ),
    ];

    // Every market built here stays closed until its own entry sets AwaitsPrices to false. The hours an entry states
    // were compared with recorded trading. While the market awaits prices, no reader can use them to admit or display
    // a daily bar.
    private static EquityMarket RegisterMarket(
        string code,
        string name,
        string country,
        IReadOnlyList<string> venues,
        string currency,
        string suffix,
        string timeZone,
        string operatingCode = null
    ) =>
        new(
            code,
            name,
            country,
            venues,
            currency,
            suffix,
            timeZone,
            SessionOpen: default,
            SessionClose: default,
            ClosingAuctionEnd: default,
            DirectorySource: RegisterDirectorySource,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null
        )
        {
            AwaitsPrices = true,
            OperatingCode = operatingCode,
            AllowsRequestedLinesElsewhere = true,
        };

    private static EquityMarket StagedMarket(
        string code,
        string name,
        string country,
        string mic,
        string currency,
        string timeZone,
        EquityTradingWeek week = EquityTradingWeek.MondayToFriday,
        string suffix = null
    ) =>
        new(
            code,
            name,
            country,
            [mic],
            currency,
            suffix,
            timeZone,
            SessionOpen: default,
            SessionClose: default,
            ClosingAuctionEnd: default,
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsVenueCodes: [],
            FirdsAuthority: null
        )
        {
            AwaitsPrices = true,
            AllowsRequestedLinesElsewhere = true,
            RegularTradingWeek = week,
        };

    private static readonly IReadOnlyDictionary<string, EquityMarket> ByCode = All.ToDictionary(
        market => market.Code,
        StringComparer.Ordinal
    );

    private static readonly IReadOnlyDictionary<string, EquityMarket> ByMic = All.SelectMany(
            market => market.MarketIdentifierCodes.Select(mic => (mic, market))
        )
        .ToDictionary(pair => pair.mic, pair => pair.market, StringComparer.Ordinal);

    // ISIN issuing countries (ISO 6166 prefix) whose shares may be homed where no FIRDS register reports: US exchanges
    // and this catalog's markets without a register, whose listings carry neither ISIN nor LEI to compare. A market
    // whose listings carry the ISIN is left out (AllowsRequestedLinesElsewhere).
    public static readonly IReadOnlyList<string> IssuingCountriesHomedOutsideFirds =
    [
        "US",
        .. All.Where(market =>
                market.FirdsAuthority == null && !market.AllowsRequestedLinesElsewhere
            )
            .Select(market => market.CountryCode)
            .Distinct(StringComparer.Ordinal),
    ];

    // The venue codes of the markets whose own listing of a company never refuses the company's requested line elsewhere.
    public static readonly IReadOnlyList<string> CodesAllowingRequestedLinesElsewhere =
    [
        .. All.Where(market => market.AllowsRequestedLinesElsewhere)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // The venue codes hidden from customer directories and price readers while their price source is being proven.
    public static readonly IReadOnlyList<string> CodesAwaitingPrices =
    [
        .. All.Where(market => market.AwaitsPrices)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // Every market's extended-session codes: a company's presentation may sit on any market, so the presentation rule
    // reads them all.
    public static readonly IReadOnlyList<string> ExtendedSessionCodes =
    [
        .. All.SelectMany(market => market.ExtendedSessionCodes).Distinct(StringComparer.Ordinal),
    ];

    // The venue codes of the markets where a company's ordinary share presents it ahead of its preferred share.
    public static readonly IReadOnlyList<string> OrdinaryPresentedCodes =
    [
        .. All.Where(market => market.OrdinarySharePresents)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // The venue codes of the markets where a preferred share never presents its company.
    public static readonly IReadOnlyList<string> PreferredNeverPresentsCodes =
    [
        .. All.Where(market => market.PreferredShareNeverPresents)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // The venue codes of the markets whose lines are never a company's main one.
    public static readonly IReadOnlyList<string> NeverPresentingCodes =
    [
        .. All.Where(market => market.NeverPresents)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // The venue codes of the markets that trade in the US under a stored country of their own: FINRA reports their lines,
    // while every read of the SEC directory's "US" listings leaves them out.
    public static readonly IReadOnlyList<string> UsOverTheCounterCodes =
    [
        .. All.Where(market => market.ShownCountryCode == "US" && market.CountryCode != "US")
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // The venue codes of the markets a bare ticker names after the US.
    public static readonly IReadOnlyList<string> BareTickerCodes =
    [
        .. All.Where(market => market.AnswersBareTickers)
            .SelectMany(market => market.MarketIdentifierCodes),
    ];

    // Every venue code's market currency, for the presentation rule: a company quoted outside its market's currency is
    // presented by its share's line in it, on whichever market that is.
    public static readonly IReadOnlyDictionary<string, string> MarketCurrencies =
        ByMic.ToDictionary(pair => pair.Key, pair => pair.Value.Currency, StringComparer.Ordinal);

    public static EquityMarket TryGet(string code) =>
        code != null && ByCode.TryGetValue(code, out var market) ? market : null;

    public static EquityMarket ByMarketIdentifierCode(string marketIdentifierCode) =>
        marketIdentifierCode != null && ByMic.TryGetValue(marketIdentifierCode, out var market)
            ? market
            : null;

    // The market a caller-typed venue code names: one of its stored codes, or its operating code.
    public static EquityMarket ByCallerVenueCode(string venueCode) =>
        ByMarketIdentifierCode(venueCode)
        ?? All.FirstOrDefault(market =>
            venueCode != null
            && string.Equals(market.OperatingCode, venueCode, StringComparison.Ordinal)
        );

    // Session times are the venue's own prints: continuous trading opens at SessionOpen, the last continuous print
    // lands before SessionClose and the closing auction uncrosses at ClosingAuctionEnd (trade-at-last follows it).
    // Euronext's hours and holidays: https://www.euronext.com/en/trading/trading-hours-holidays
    private static EquityMarket Euronext(
        string code,
        string name,
        string country,
        string[] mics,
        string suffix,
        string timeZone,
        string location,
        string currency = "EUR",
        TimeOnly? open = null,
        TimeOnly? close = null,
        TimeOnly? auction = null,
        bool printsProducts = false
    ) =>
        new(
            code,
            name,
            country,
            mics,
            currency,
            suffix,
            timeZone,
            open ?? new(9, 0),
            close ?? new(17, 30),
            auction ?? new(17, 35),
            DirectorySource: "euronext",
            DelayedTradeSource: "euronext",
            DelayedTradeLocationCode: location
        )
        {
            OtherEquityClasses = OnlyLineEquityClasses,
            // Euronext prints funds, commodities and notes in a funds file beside its equities file, read only where
            // the market's product list is (EuronextDelayedTradeSource.ReadsFunds); elsewhere they have no print.
            DelayedTradeUnprintedKinds = printsProducts
                ? []
                : [EquitySecurityKind.ExchangeTradedFund, EquitySecurityKind.ExchangeTradedNote],
        };

    private static EquityMarket Canadian(string code, string name, string mic, string suffix) =>
        new(
            code,
            name,
            "CA",
            [mic],
            "CAD",
            suffix,
            "America/Toronto",
            new(9, 30),
            new(16, 0),
            new(16, 0),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            PreferredShareNeverPresents = true,
        };

    private static EquityMarket Indian(string code, string name, string mic, string suffix) =>
        new(
            code,
            name,
            "IN",
            [mic],
            "INR",
            suffix,
            "Asia/Kolkata",
            new(9, 15),
            new(15, 30),
            new(15, 30),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        );

    private static EquityMarket Korean(string code, string name, string mic, string suffix) =>
        new(
            code,
            name,
            "KR",
            [mic],
            "KRW",
            suffix,
            "Asia/Seoul",
            new(9, 0),
            new(15, 20),
            new(15, 30),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null,
            NumericTickerWidth: 6
        )
        {
            OrdinarySharePresents = true,
        };

    private static EquityMarket Taiwanese(string code, string name, string mic, string suffix) =>
        new(
            code,
            name,
            "TW",
            [mic],
            "TWD",
            suffix,
            "Asia/Taipei",
            new(9, 0),
            new(13, 25),
            new(13, 30),
            DirectorySource: null,
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsAuthority: null
        )
        {
            AllowsRequestedLinesElsewhere = true,
        };

    // The directory names a main-market or First North line by its exchange; the lit MIC of each is what the
    // adapter states and the segment codes are where FIRDS files the same line.
    private static EquityMarket Nasdaq(
        string code,
        string name,
        string country,
        string[] mics,
        string[] venues,
        string currency,
        string suffix,
        string timeZone,
        TimeOnly open,
        TimeOnly close,
        TimeOnly auction
    ) =>
        new(
            code,
            name,
            country,
            mics,
            currency,
            suffix,
            timeZone,
            open,
            close,
            auction,
            DirectorySource: "nasdaq-nordic",
            DelayedTradeSource: null,
            DelayedTradeLocationCode: null,
            FirdsVenueCodes: venues,
            HomeVenueCodes: venues
        )
        {
            OtherEquityClasses = OnlyLineEquityClasses,
        };
}
