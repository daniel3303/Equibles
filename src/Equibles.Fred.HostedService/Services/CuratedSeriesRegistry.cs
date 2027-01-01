using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.HostedService.Services;

// The FRED series this deployment tracks. Every entry becomes a stored series with its full
// observation history, one public page, and one sitemap URL.
//
// Curated rather than swept: FRED publishes around 800,000 series and almost all of them are a
// county-level or vintage-specific slice nobody asks for. The list below is the set a reader
// (or a model answering about the US economy) actually names, chosen against FRED's own
// popularity score with a floor of 50, plus official series consumed by a product calculation.
// It fills out the families already here before opening new ones. Two series that cleared the
// floor are excluded on purpose: USSLIND stopped updating in April 2020, and FPCPITOTLZGUSA is an
// annual World Bank restatement of CPI that lags the series we already carry. A frozen series is
// worse than a missing one; it renders a current-looking page over a stale number, which is the
// same trap STLFSI2 sprang.
public static class CuratedSeriesRegistry
{
    public static readonly IReadOnlyList<CuratedSeries> Series = WithDollarRates([
        // Interest Rates
        new("FEDFUNDS", FredSeriesCategory.InterestRates),
        new("EFFR", FredSeriesCategory.InterestRates),
        new("DFEDTARU", FredSeriesCategory.InterestRates),
        new("DFEDTARL", FredSeriesCategory.InterestRates),
        new("DPRIME", FredSeriesCategory.InterestRates),
        new("SOFR", FredSeriesCategory.InterestRates),
        // Treasury constant-maturity yields — the most-watched rates on FRED, and the
        // inputs behind the T10Y2Y/T10Y3M spreads already curated below.
        new("DGS2", FredSeriesCategory.InterestRates),
        new("DGS10", FredSeriesCategory.InterestRates),
        new("DGS30", FredSeriesCategory.InterestRates),
        // Yield Spreads
        new("T10Y2Y", FredSeriesCategory.YieldSpreads),
        new("T10Y3M", FredSeriesCategory.YieldSpreads),
        // Corporate Bond Spreads
        new("BAMLH0A0HYM2", FredSeriesCategory.CorporateBondSpreads),
        new("BAMLC0A0CM", FredSeriesCategory.CorporateBondSpreads) { CheckEveryWeekday = true },
        new("AAA", FredSeriesCategory.CorporateBondSpreads),
        new("BAA", FredSeriesCategory.CorporateBondSpreads),
        // Inflation
        new("CPIAUCSL", FredSeriesCategory.Inflation),
        new("CPILFESL", FredSeriesCategory.Inflation),
        new("PPIFIS", FredSeriesCategory.Inflation),
        new("PPIFES", FredSeriesCategory.Inflation),
        new("PCEPILFE", FredSeriesCategory.Inflation),
        new("T10YIE", FredSeriesCategory.Inflation),
        new("T5YIFR", FredSeriesCategory.Inflation),
        // Employment
        new("UNRATE", FredSeriesCategory.Employment),
        new("PAYEMS", FredSeriesCategory.Employment),
        new("ICSA", FredSeriesCategory.Employment),
        new("JTSJOL", FredSeriesCategory.Employment),
        // GDP & Output
        new("GDP", FredSeriesCategory.GdpAndOutput),
        new("GDPC1", FredSeriesCategory.GdpAndOutput),
        new("INDPRO", FredSeriesCategory.GdpAndOutput),
        new("RSAFS", FredSeriesCategory.GdpAndOutput),
        // Money Supply
        new("M2SL", FredSeriesCategory.MoneySupply),
        new("WALCL", FredSeriesCategory.MoneySupply),
        // Sentiment
        new("UMCSENT", FredSeriesCategory.Sentiment),
        // Housing
        new("HOUST", FredSeriesCategory.Housing),
        new("CSUSHPINSA", FredSeriesCategory.Housing),
        new("MORTGAGE30US", FredSeriesCategory.Housing),
        // Exchange Rates
        new("DTWEXBGS", FredSeriesCategory.ExchangeRates),
        new("DEXUSEU", FredSeriesCategory.ExchangeRates),
        // Market
        new("SP500", FredSeriesCategory.Market),
        new("VIXCLS", FredSeriesCategory.Market) { CheckEveryWeekday = true },
        new("NFCI", FredSeriesCategory.Market)
        {
            CheckEveryWeekday = true,
            RefreshFullHistory = true,
        },
        new("NFCIRISK", FredSeriesCategory.Market)
        {
            CheckEveryWeekday = true,
            RefreshFullHistory = true,
        },
        new("NFCICREDIT", FredSeriesCategory.Market)
        {
            CheckEveryWeekday = true,
            RefreshFullHistory = true,
        },
        new("NFCILEVERAGE", FredSeriesCategory.Market)
        {
            CheckEveryWeekday = true,
            RefreshFullHistory = true,
        },
        // STLFSI4 supersedes the discontinued STLFSI2 (frozen at 2022-01-07), whose
        // stale value polluted the "current macro conditions" snapshot.
        new("STLFSI4", FredSeriesCategory.Market),
        // The rest of the Treasury constant-maturity curve plus the Fed's own administered
        // rates. A curve with only the 2s, 10s and 30s cannot answer a question about the front end.
        new("DGS5", FredSeriesCategory.InterestRates),
        new("DFF", FredSeriesCategory.InterestRates),
        new("DGS1", FredSeriesCategory.InterestRates),
        new("IORB", FredSeriesCategory.InterestRates),
        new("DGS3MO", FredSeriesCategory.InterestRates),
        new("DGS20", FredSeriesCategory.InterestRates),
        new("DGS1MO", FredSeriesCategory.InterestRates),
        new("TB3MS", FredSeriesCategory.InterestRates),
        new("DGS3", FredSeriesCategory.InterestRates),
        new("DGS6MO", FredSeriesCategory.InterestRates),
        new("DGS7", FredSeriesCategory.InterestRates),
        // The rating buckets under the aggregate high-yield and investment-grade spreads: BB, B
        // and CCC separate a risk-on rally from a genuine credit event, which BAMLH0A0HYM2 alone cannot.
        new("BAMLC0A4CBBB", FredSeriesCategory.CorporateBondSpreads) { CheckEveryWeekday = true },
        new("BAMLH0A3HYC", FredSeriesCategory.CorporateBondSpreads) { CheckEveryWeekday = true },
        new("DBAA", FredSeriesCategory.CorporateBondSpreads),
        new("BAMLH0A1HYBB", FredSeriesCategory.CorporateBondSpreads) { CheckEveryWeekday = true },
        new("DAAA", FredSeriesCategory.CorporateBondSpreads),
        new("BAMLH0A2HYB", FredSeriesCategory.CorporateBondSpreads) { CheckEveryWeekday = true },
        new("BAMLC0A1CAAAEY", FredSeriesCategory.CorporateBondSpreads),
        // The unadjusted CPI everyone quotes, the PCE price level, the market-implied and survey
        // expectation measures, and the three component indices (food, shelter, energy) that
        // explain a headline print the aggregate only reports.
        new("T5YIE", FredSeriesCategory.Inflation),
        new("PCEPI", FredSeriesCategory.Inflation),
        new("CPIAUCNS", FredSeriesCategory.Inflation),
        new("MICH", FredSeriesCategory.Inflation),
        new("CPIUFDSL", FredSeriesCategory.Inflation),
        new("CUSR0000SEHA", FredSeriesCategory.Inflation),
        new("CPIENGSL", FredSeriesCategory.Inflation),
        // The rest of the household survey. The headline unemployment rate is the one number whose
        // meaning changes once participation, U-6, hourly earnings and the demographic breakdowns
        // are next to it, and the JOLTS hires and quits behind the openings series already here.
        new("CIVPART", FredSeriesCategory.Employment),
        new("CES0500000003", FredSeriesCategory.Employment),
        new("U6RATE", FredSeriesCategory.Employment),
        new("CCSA", FredSeriesCategory.Employment),
        new("EMRATIO", FredSeriesCategory.Employment),
        new("UNEMPLOY", FredSeriesCategory.Employment),
        new("LNS14000006", FredSeriesCategory.Employment),
        new("AWHAETP", FredSeriesCategory.Employment),
        new("JTSHIL", FredSeriesCategory.Employment),
        // The demand and capacity side of the same accounts GDP already covers.
        new("PCE", FredSeriesCategory.GdpAndOutput),
        new("A191RL1Q225SBEA", FredSeriesCategory.GdpAndOutput),
        new("GDPPOT", FredSeriesCategory.GdpAndOutput),
        new("TCU", FredSeriesCategory.GdpAndOutput),
        new("DGORDER", FredSeriesCategory.GdpAndOutput),
        new("GPDI", FredSeriesCategory.GdpAndOutput),
        new("BUSINV", FredSeriesCategory.GdpAndOutput),
        new("NETEXP", FredSeriesCategory.GdpAndOutput),
        // Reserve-side plumbing. The overnight reverse repo facility is the most-watched of these
        // and was missing entirely.
        new("RRPONTSYD", FredSeriesCategory.MoneySupply),
        new("WRESBAL", FredSeriesCategory.MoneySupply),
        new("M2V", FredSeriesCategory.MoneySupply),
        new("M1SL", FredSeriesCategory.MoneySupply),
        new("BOGMBASE", FredSeriesCategory.MoneySupply),
        new("TOTRESNS", FredSeriesCategory.MoneySupply),
        // Prices, supply and the 15-year mortgage. Housing had starts and the 30-year rate and
        // nothing that says what a house costs.
        new("MSPUS", FredSeriesCategory.Housing),
        new("MORTGAGE15US", FredSeriesCategory.Housing),
        new("EXHOSLUSM495S", FredSeriesCategory.Housing),
        new("HSN1F", FredSeriesCategory.Housing),
        new("RHORUSQ156N", FredSeriesCategory.Housing),
        new("PERMIT", FredSeriesCategory.Housing),
        new("MSACSR", FredSeriesCategory.Housing),
        // The major bilateral pairs behind the trade-weighted dollar index we already carry.
        new("DEXJPUS", FredSeriesCategory.ExchangeRates),
        new("DEXCHUS", FredSeriesCategory.ExchangeRates),
        new("DEXUSUK", FredSeriesCategory.ExchangeRates),
        new("DEXCAUS", FredSeriesCategory.ExchangeRates),
        new("DEXKOUS", FredSeriesCategory.ExchangeRates),
        new("DEXINUS", FredSeriesCategory.ExchangeRates),
        new("DEXMXUS", FredSeriesCategory.ExchangeRates),
        new("DTWEXAFEGS", FredSeriesCategory.ExchangeRates),
        new("DEXSZUS", FredSeriesCategory.ExchangeRates),
        new("DEXBZUS", FredSeriesCategory.ExchangeRates),
        // Trading currencies of the European and Hong Kong venues, so their quotes convert to dollars.
        new("DEXHKUS", FredSeriesCategory.ExchangeRates),
        new("DEXDNUS", FredSeriesCategory.ExchangeRates),
        new("DEXSDUS", FredSeriesCategory.ExchangeRates),
        new("DEXNOUS", FredSeriesCategory.ExchangeRates),
        // The other two headline indices, both crude benchmarks, retail gasoline, and the
        // adjusted financial-conditions index that pairs with NFCI.
        new("DCOILWTICO", FredSeriesCategory.Market),
        new("DCOILBRENTEU", FredSeriesCategory.Market),
        new("GASREGW", FredSeriesCategory.Market),
        new("NASDAQCOM", FredSeriesCategory.Market),
        new("DJIA", FredSeriesCategory.Market),
        new("NASDAQ100", FredSeriesCategory.Market),
        new("ANFCI", FredSeriesCategory.Market),
        // Federal debt and deficits: the debt stock, its share of GDP, the part held outside the
        // government, and the deficit by year, as a share of GDP and by month.
        new("GFDEBTN", FredSeriesCategory.GovernmentFinance),
        new("GFDEGDQ188S", FredSeriesCategory.GovernmentFinance),
        new("FYGFDPUN", FredSeriesCategory.GovernmentFinance),
        new("FYFSD", FredSeriesCategory.GovernmentFinance),
        new("FYFSGDA188S", FredSeriesCategory.GovernmentFinance),
        new("MTSDS133FMS", FredSeriesCategory.GovernmentFinance),
        // Canada. FRED's own Canadian CPI and policy-rate series stopped updating (2025 and 2023),
        // so those come from Statistics Canada and the Bank of Canada; FRED keeps the two Canadian
        // series it still carries current.
        new("IR3TIB01CAM156N", FredSeriesCategory.InterestRates, "CA"),
        new("QCAR628BIS", FredSeriesCategory.Housing, "CA"),
        Canadian(
            "BOC-V39079",
            IndicatorSource.BankOfCanada,
            "V39079",
            "Bank of Canada Target for the Overnight Rate",
            FredSeriesCategory.InterestRates,
            "D",
            "Percent",
            "NSA",
            "https://www.bankofcanada.ca/core-functions/monetary-policy/key-interest-rate/"
        ),
        Canadian(
            "BOC-AVG.INTWO",
            IndicatorSource.BankOfCanada,
            "AVG.INTWO",
            "Canadian Overnight Repo Rate Average (CORRA)",
            FredSeriesCategory.InterestRates,
            "D",
            "Percent",
            "NSA",
            "https://www.bankofcanada.ca/rates/interest-rates/corra/"
        ),
        Canadian(
            "BOC-BD.CDN.2YR.DQ.YLD",
            IndicatorSource.BankOfCanada,
            "BD.CDN.2YR.DQ.YLD",
            "Government of Canada Benchmark Bond Yield, 2-Year",
            FredSeriesCategory.InterestRates,
            "D",
            "Percent",
            "NSA",
            "https://www.bankofcanada.ca/rates/interest-rates/canadian-bonds/"
        ),
        Canadian(
            "BOC-BD.CDN.10YR.DQ.YLD",
            IndicatorSource.BankOfCanada,
            "BD.CDN.10YR.DQ.YLD",
            "Government of Canada Benchmark Bond Yield, 10-Year",
            FredSeriesCategory.InterestRates,
            "D",
            "Percent",
            "NSA",
            "https://www.bankofcanada.ca/rates/interest-rates/canadian-bonds/"
        ),
        Canadian(
            "STATCAN-V41690973",
            IndicatorSource.StatisticsCanada,
            "41690973",
            "Consumer Price Index: All Items for Canada",
            FredSeriesCategory.Inflation,
            "M",
            "Index 2002=100",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1810000401"
        ),
        Canadian(
            "STATCAN-V41690914",
            IndicatorSource.StatisticsCanada,
            "41690914",
            "Consumer Price Index: All Items for Canada, Seasonally Adjusted",
            FredSeriesCategory.Inflation,
            "M",
            "Index 2002=100",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1810000601"
        ),
        Canadian(
            "STATCAN-V108785715",
            IndicatorSource.StatisticsCanada,
            "108785715",
            "Core Inflation for Canada: CPI-trim",
            FredSeriesCategory.Inflation,
            "M",
            "Percent Change from Year Ago",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1810025601"
        ),
        Canadian(
            "STATCAN-V108785714",
            IndicatorSource.StatisticsCanada,
            "108785714",
            "Core Inflation for Canada: CPI-median",
            FredSeriesCategory.Inflation,
            "M",
            "Percent Change from Year Ago",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1810025601"
        ),
        Canadian(
            "STATCAN-V2062815",
            IndicatorSource.StatisticsCanada,
            "2062815",
            "Unemployment Rate for Canada, 15 Years and Over",
            FredSeriesCategory.Employment,
            "M",
            "Percent",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1410028701"
        ),
        Canadian(
            "STATCAN-V2062811",
            IndicatorSource.StatisticsCanada,
            "2062811",
            "Employment for Canada, 15 Years and Over",
            FredSeriesCategory.Employment,
            "M",
            "Thousands of Persons",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1410028701"
        ),
        Canadian(
            "STATCAN-V65201210",
            IndicatorSource.StatisticsCanada,
            "65201210",
            "Real Gross Domestic Product for Canada, All Industries (Monthly)",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Millions of Chained 2017 Canadian Dollars",
            "SAAR",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610043401"
        ),
        Canadian(
            "STATCAN-V62305752",
            IndicatorSource.StatisticsCanada,
            "62305752",
            "Real Gross Domestic Product for Canada (Quarterly)",
            FredSeriesCategory.GdpAndOutput,
            "Q",
            "Millions of Chained 2017 Canadian Dollars",
            "SAAR",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610010401"
        ),
        // The figure each other scheduled Statistics Canada release leads with.
        Canadian(
            "STATCAN-V1446859483",
            IndicatorSource.StatisticsCanada,
            "1446859483",
            "Retail Sales for Canada",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Thousands of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=2010005601"
        ),
        Canadian(
            "STATCAN-V87008984",
            IndicatorSource.StatisticsCanada,
            "87008984",
            "Merchandise Trade Balance for Canada",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Millions of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1210001101"
        ),
        Canadian(
            "STATCAN-V1675119645",
            IndicatorSource.StatisticsCanada,
            "1675119645",
            "Value of Building Permits for Canada",
            FredSeriesCategory.Housing,
            "M",
            "Thousands of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3410029201"
        ),
        Canadian(
            "STATCAN-V800450",
            IndicatorSource.StatisticsCanada,
            "800450",
            "Manufacturing Sales for Canada",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Thousands of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1610004701"
        ),
        Canadian(
            "STATCAN-V1545665354",
            IndicatorSource.StatisticsCanada,
            "1545665354",
            "Wholesale Sales for Canada, Excluding Petroleum, Oilseed and Grain",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Thousands of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=2010007401"
        ),
        Canadian(
            "STATCAN-V1230995983",
            IndicatorSource.StatisticsCanada,
            "1230995983",
            "Industrial Product Price Index for Canada",
            FredSeriesCategory.Inflation,
            "M",
            "Index January 2020=100",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1810026501"
        ),
        Canadian(
            "STATCAN-V79310773",
            IndicatorSource.StatisticsCanada,
            "79310773",
            "Payroll Employment for Canada",
            FredSeriesCategory.Employment,
            "M",
            "Persons",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=1410022301"
        ),
        Canadian(
            "STATCAN-V1705315926",
            IndicatorSource.StatisticsCanada,
            "1705315926",
            "Investment in Building Construction for Canada",
            FredSeriesCategory.GdpAndOutput,
            "M",
            "Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3410029301"
        ),
        Canadian(
            "STATCAN-V61915649",
            IndicatorSource.StatisticsCanada,
            "61915649",
            "Net Foreign Investment in Canadian Securities",
            FredSeriesCategory.Market,
            "M",
            "Millions of Canadian Dollars",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610002801"
        ),
        Canadian(
            "STATCAN-V1409153",
            IndicatorSource.StatisticsCanada,
            "1409153",
            "Labour Productivity of Canadian Businesses",
            FredSeriesCategory.GdpAndOutput,
            "Q",
            "Index 2017=100",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610020601"
        ),
        Canadian(
            "STATCAN-V61915304",
            IndicatorSource.StatisticsCanada,
            "61915304",
            "Current Account Balance for Canada",
            FredSeriesCategory.GdpAndOutput,
            "Q",
            "Millions of Canadian Dollars",
            "SA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610001801"
        ),
        Canadian(
            "STATCAN-V61916596",
            IndicatorSource.StatisticsCanada,
            "61916596",
            "Net International Investment Position of Canada",
            FredSeriesCategory.GdpAndOutput,
            "Q",
            "Millions of Canadian Dollars",
            "NSA",
            "https://www150.statcan.gc.ca/t1/tbl1/en/tv.action?pid=3610048501"
        ),
    ]);

    private static CuratedSeries Canadian(
        string seriesId,
        IndicatorSource source,
        string sourceKey,
        string title,
        FredSeriesCategory category,
        string frequency,
        string units,
        string seasonalAdjustment,
        string sourceUrl
    ) =>
        new(seriesId, category, "CA", source)
        {
            SourceKey = sourceKey,
            Title = title,
            Frequency = frequency,
            Units = units,
            SeasonalAdjustment = seasonalAdjustment,
            SourceUrl = sourceUrl,
        };

    // Every rate UsdExchangeRates names is imported too, so a currency it converts never lacks observations.
    private static IReadOnlyList<CuratedSeries> WithDollarRates(
        IReadOnlyList<CuratedSeries> listed
    ) =>
        [
            .. listed,
            .. UsdExchangeRates
                .SeriesByCurrency.Values.Select(rate => rate.SeriesId)
                .Except(listed.Select(series => series.SeriesId))
                .Select(seriesId => new CuratedSeries(seriesId, FredSeriesCategory.ExchangeRates)),
        ];
}

// A series outside FRED states its own title, frequency, units and page, since its publisher's
// metadata does not follow FRED's vocabulary.
public record CuratedSeries(
    string SeriesId,
    FredSeriesCategory Category,
    string CountryCode = "US",
    IndicatorSource Source = IndicatorSource.Fred
)
{
    public bool CheckEveryWeekday { get; init; }
    public bool RefreshFullHistory { get; init; }
    public string SourceKey { get; init; }
    public string Title { get; init; }
    public string Frequency { get; init; }
    public string Units { get; init; }
    public string SeasonalAdjustment { get; init; }
    public string SourceUrl { get; init; }
}
