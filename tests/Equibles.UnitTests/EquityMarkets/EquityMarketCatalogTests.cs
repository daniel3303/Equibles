using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Euronext;
using Equibles.Integrations.Euronext.DelayedTrades;
using Equibles.Integrations.NasdaqNordic;

namespace Equibles.UnitTests.EquityMarkets;

public class EquityMarketCatalogTests
{
    [Fact]
    public void EveryMarket_HasUniqueCodeDisjointVenuesAndPairedPriceIdentity()
    {
        EquityMarketCatalog.All.Select(market => market.Code).Should().OnlyHaveUniqueItems();
        EquityMarketCatalog
            .All.SelectMany(market => market.MarketIdentifierCodes)
            .Should()
            .OnlyHaveUniqueItems();
        foreach (var market in EquityMarketCatalog.All)
        {
            market.Code.Should().MatchRegex("^[a-z]+(-[a-z]+)*$");
            market.CountryCode.Should().MatchRegex("^[A-Z]{2}$");
            market.Currency.Should().MatchRegex("^[A-Z]{3}$");
            market.MarketIdentifierCodes.Should().NotBeEmpty();
            market
                .MarketIdentifierCodes.Should()
                .AllSatisfy(mic => mic.Should().MatchRegex("^[A-Z0-9]{4}$"));
            if (market.SymbolSuffix != null)
                market.SymbolSuffix.Should().StartWith(".");
            TimeZoneInfo.FindSystemTimeZoneById(market.TimeZoneId).Should().NotBeNull();
            if (
                (!market.AwaitsPrices && !market.UseRegularWeekOutsideCalendar)
                || market.SessionOpen != default
                || market.SessionClose != default
            )
                market.SessionOpen.Should().BeBefore(market.SessionClose);
            market.SessionClose.Should().BeOnOrBefore(market.ClosingAuctionEnd);
            (market.MiddayBreakStart == null)
                .Should()
                .Be(market.MiddayBreakEnd == null, "a break states both of its ends");
            if (market.MiddayBreakStart is { } breakStart && market.MiddayBreakEnd is { } breakEnd)
            {
                breakStart.Should().BeAfter(market.SessionOpen);
                breakEnd.Should().BeAfter(breakStart);
                breakEnd.Should().BeBefore(market.SessionClose);
            }
            if (market.MiddayBreakOverrides.Count > 0)
                market
                    .MiddayBreakStart.Should()
                    .NotBeNull("only a market with a usual break has another on some weekday");
            foreach (var (day, (start, end)) in market.MiddayBreakOverrides)
            {
                day.Should().NotBe(DayOfWeek.Saturday).And.NotBe(DayOfWeek.Sunday);
                start.Should().BeAfter(market.SessionOpen);
                end.Should().BeAfter(start);
                end.Should().BeBefore(market.SessionClose);
            }
            EquityQuotationUnits.TryResolve(market.Currency, out _, out _).Should().BeTrue();
        }
    }

    [Fact]
    public void OpenCatalogMarkets_RemainEligibleForDailySettlement()
    {
        var markets = EquityMarketCatalog.All.Where(market => !market.AwaitsPrices);
        foreach (var market in markets)
        {
            if (!market.UseRegularWeekOutsideCalendar)
                market.HasSessionTimes.Should().BeTrue(market.Code);
            market.CanSettleDailyPrices.Should().BeTrue(market.Code);
        }
    }

    [Theory]
    [InlineData("XJSE", false)]
    [InlineData("XBKK", false)]
    [InlineData("XMEX", false)]
    [InlineData("XNZE", false)]
    [InlineData("XSAU", true)]
    [InlineData("DSMD", true)]
    [InlineData("XKUW", true)]
    [InlineData("XIST", false)]
    [InlineData("XSGO", false)]
    [InlineData("XDFM", null)]
    public void StagedMarket_StaysOutOfPriceAndRegisterReaders(string mic, bool? tradesSunday)
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode(mic);
        market.Should().NotBeNull();
        EquityMarketCatalog.CodesAwaitingPrices.Should().Contain(mic);
        var issuingCountriesHomedOutsideFirds =
            EquityMarketCatalog.IssuingCountriesHomedOutsideFirds;
        issuingCountriesHomedOutsideFirds.Should().NotContain(market.CountryCode);
        market.UseRegularWeekOutsideCalendar.Should().BeFalse();
        market.CanSettleDailyPrices.Should().BeFalse();
        market.SymbolSuffix.Should().BeNull();
        if (tradesSunday is { } sunday)
        {
            market.IsRegularTradingDay(new DateOnly(2026, 8, 2)).Should().Be(sunday);
            market.IsRegularTradingDay(new DateOnly(2026, 7, 31)).Should().Be(!sunday);
        }
    }

    [Fact]
    public void BursaMalaysia_IsOpenOnItsRegularWeekAndStatesNoHours()
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode("XKLS");

        market.AwaitsPrices.Should().BeFalse();
        EquityMarketCatalog.CodesAwaitingPrices.Should().NotContain("XKLS");
        EquityMarketCatalog.IssuingCountriesHomedOutsideFirds.Should().NotContain("MY");
        EquityMarketCatalog
            .All.Where(other => other.SymbolSuffix == ".KL")
            .Should()
            .Equal([market], "a suffix two markets share would name neither");
        market.HasSessionTimes.Should().BeFalse();
        market.UseRegularWeekOutsideCalendar.Should().BeTrue();
        market.IsRegularTradingDay(new DateOnly(2026, 7, 31)).Should().BeTrue();
        market.IsRegularTradingDay(new DateOnly(2026, 8, 1)).Should().BeFalse();
        market.IsRegularTradingDay(new DateOnly(2026, 8, 2)).Should().BeFalse();
        // Friday ends in Kuala Lumpur at midnight, whatever time the caller allows after a stated close.
        market
            .LocalDailySettlement(new DateOnly(2026, 7, 31), TimeSpan.FromMinutes(30))
            .Should()
            .Be(new DateTime(2026, 8, 1));
    }

    [Fact]
    public void LocalDailySettlement_UnprovenHoursRequireAnOptInAndACompletedLocalDay()
    {
        var date = new DateOnly(2026, 12, 21);
        var deliveryDelay = TimeSpan.FromMinutes(30);
        var staged = EquityMarketCatalog.ByMarketIdentifierCode("XJSE");
        var optedIn = staged with { UseRegularWeekOutsideCalendar = true };

        staged.LocalDailySettlement(date, deliveryDelay).Should().BeNull();
        optedIn.CanSettleDailyPrices.Should().BeTrue();
        optedIn.HasSessionTimes.Should().BeFalse();
        optedIn.LocalDailySettlement(date, deliveryDelay).Should().Be(new DateTime(2026, 12, 22));

        var established = EquityMarketCatalog.ByMarketIdentifierCode("XLON");
        established
            .LocalDailySettlement(date, deliveryDelay)
            .Should()
            .Be(date.ToDateTime(established.CloseOn(date).ClosingAuctionEnd).Add(deliveryDelay));
    }

    [Theory]
    [InlineData(7, 30, true, true)]
    [InlineData(7, 31, true, false)]
    [InlineData(8, 1, false, false)]
    [InlineData(8, 2, false, true)]
    [InlineData(8, 3, true, true)]
    public void IsRegularTradingDay_FollowsTheMarketWeek(
        int month,
        int day,
        bool mondayToFriday,
        bool sundayToThursday
    )
    {
        var current = EquityMarketCatalog.ByMarketIdentifierCode("XLON");
        var sundayMarket = current with { RegularTradingWeek = EquityTradingWeek.SundayToThursday };
        var date = new DateOnly(2026, month, day);

        current.IsRegularTradingDay(date).Should().Be(mondayToFriday);
        sundayMarket.IsRegularTradingDay(date).Should().Be(sundayToThursday);
    }

    [Theory]
    [InlineData("2021-12-26", true)]
    [InlineData("2021-12-31", false)]
    [InlineData("2022-01-02", false)]
    [InlineData("2022-01-07", true)]
    public void IsRegularTradingDay_UsesTheWeekThatAppliedOnTheDate(string date, bool expected)
    {
        var staged = EquityMarketCatalog.ByMarketIdentifierCode("XDFM");
        var market = staged with
        {
            RegularTradingWeek = EquityTradingWeek.SundayToThursday,
            RegularTradingWeekChanges =
            [
                new EquityTradingWeekChange(
                    new DateOnly(2022, 1, 1),
                    EquityTradingWeek.MondayToFriday
                ),
            ],
        };

        market.IsRegularTradingDay(DateOnly.Parse(date)).Should().Be(expected);
    }

    [Fact]
    public void VenueCodes_PlaceEveryHomeVenueInExactlyOneMarketAndFileXetraBySegment()
    {
        EquityMarketCatalog
            .All.SelectMany(market => market.HomeVenueCodes)
            .Should()
            .OnlyHaveUniqueItems("a venue cannot be the home of two markets");
        EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .Select(market => market.CountryCode)
            .Should()
            .OnlyHaveUniqueItems(
                "the gate's competent-authority escape assumes one catalog market per country"
            );
        foreach (var market in EquityMarketCatalog.All)
        {
            // Jakarta is already catalogued with session hours. Only the entries that have neither a
            // register authority nor hours, open or not, carry an empty register-code list.
            var catalogOnly = market is { FirdsAuthority: null, HasSessionTimes: false };
            if (catalogOnly)
                market.FirdsVenueCodes.Should().BeEmpty();
            else
                market.FirdsVenueCodes.Should().NotBeEmpty();
            market
                .FirdsVenueCodes.Should()
                .AllSatisfy(mic => mic.Should().MatchRegex("^[A-Z0-9]{4}$"));
            market.HomeVenueCodes.Should().Contain(market.MarketIdentifierCodes);
            foreach (var mic in market.FirdsVenueCodes)
                market.HomeVenueCodes.Should().Contain(mic);
            if (!SegmentFiledMarkets.Contains(market.Code))
            {
                if (!catalogOnly)
                    market.FirdsVenueCodes.Should().Equal(market.MarketIdentifierCodes);
                // SGX alone adds boards of its own that no listing stores: Catalist and the Global Listing board.
                string[] unstoredBoards = market.Code == "sgx" ? ["XSCA", "XSGL"] : [];
                market
                    .HomeVenueCodes.Should()
                    .Equal([.. market.MarketIdentifierCodes, .. unstoredBoards]);
            }
        }
        foreach (
            var market in EquityMarketCatalog.All.Where(market => market.FirdsAuthority != null)
        )
            market
                .FirdsAuthority.Should()
                .Be(
                    market.CountryCode == "GB"
                        ? FcaFirdsClient.AuthorityCode
                        : EsmaFirdsClient.AuthorityCode,
                    "a UK venue's universe is the FCA's register, every EEA venue's is ESMA's"
                );
        var xetra = EquityMarketCatalog.TryGet("xetra");
        xetra.FirdsVenueCodes.Should().Equal("XETA", "XETB", "XETS");
        xetra.HomeVenueCodes.Should().Contain(["XETR", "XFRA", "FRAA", "FRAB"]);
        // Xetra's file states a regional primary market for some German issuers: Volkswagen Hannover, Mercedes-Benz
        // Stuttgart, Henkel Düsseldorf.
        xetra
            .HomeVenueCodes.Should()
            .Contain([
                "XHAN",
                "HANA",
                "XSTU",
                "STUB",
                "XDUS",
                "XMUN",
                "MUNB",
                "XHAM",
                "XGAT",
                "TGAT",
            ]);
        xetra.HomeVenueCodes.Should().NotContain(["WBAH", "XWBO", "TGSI"]);
        xetra
            .IsFirdsVenue("XETR")
            .Should()
            .BeFalse("FIRDS never files a line under the operating MIC");
        xetra.IsHomeVenue("FRAA").Should().BeTrue();
        xetra.IsHomeVenue(null).Should().BeFalse();
    }

    // The markets FIRDS files under segment codes rather than the operating MIC alone.
    private static readonly string[] SegmentFiledMarkets =
    [
        "xetra",
        "nasdaq-stockholm",
        "nasdaq-helsinki",
        "nasdaq-copenhagen",
        "bme",
        "reykjavik",
    ];

    // A Nordic main-market line is filed on the lit book and its Nordic@Mid and Auction on Demand segments, a
    // First North line on the latter two and the SME growth-market code; Madrid adds its dark midpoint book.
    [Theory]
    [InlineData("nasdaq-stockholm", "XSTO,FNSE", "XSTO,DSTO,MSTO,FNSE,DNSE,MNSE,SSME")]
    [InlineData("nasdaq-helsinki", "XHEL,FNFI", "XHEL,DHEL,MHEL,FNFI,DNFI,MNFI,FSME")]
    [InlineData("nasdaq-copenhagen", "XCSE,FNDK", "XCSE,DCSE,MCSE,FNDK,DNDK,MNDK,DSME")]
    [InlineData("bme", "XMAD", "XMAD,DMAD")]
    [InlineData("gpw", "XWAR", "XWAR")]
    [InlineData("reykjavik", "XICE,FNIS", "XICE,FNIS,DICE,MICE")]
    public void SegmentFiledMarkets_HomeEveryVenueCodeTheRegisterFilesThemUnder(
        string code,
        string mics,
        string venues
    )
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.MarketIdentifierCodes.Should().Equal(mics.Split(','));
        market.FirdsVenueCodes.Should().Equal(venues.Split(','));
        market.HomeVenueCodes.Should().Equal(venues.Split(','));
        market.DirectorySource.Should().NotBeNull();
        market.FirdsAuthority.Should().Be(EsmaFirdsClient.AuthorityCode);
    }

    [Fact]
    public void DirectorySources_ServeEveryFirdsMarketAndLondonRunsLast()
    {
        EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .Should()
            .AllSatisfy(market => market.DirectorySource.Should().NotBeNull());
        EquityMarketCatalog
            .All.Last()
            .Code.Should()
            .Be(
                "lse",
                "the EEA directories hold an issuer's presentation before its London line arrives"
            );
        EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .Select(market => market.DirectorySource)
            .Distinct()
            .Should()
            .BeEquivalentTo([
                "euronext",
                "xetra",
                "nasdaq-nordic",
                "bme",
                "gpw",
                "lse",
                EquityMarketCatalog.RegisterDirectorySource,
            ]);
    }

    [Fact]
    public void London_IsTheOneMarketTheUnitedKingdomAuthorityRecords()
    {
        var london = EquityMarketCatalog.TryGet("lse");
        london.FirdsAuthority.Should().Be("FCA");
        london.MarketIdentifierCodes.Should().Equal("XLON", "AIMX");
        london.FirdsVenueCodes.Should().Equal("XLON", "AIMX");
        london.HomeVenueCodes.Should().Equal("XLON", "AIMX");
        london.Currency.Should().Be("GBP");
        EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null && market.FirdsAuthority != "ESMA")
            .Select(market => market.Code)
            .Should()
            .Equal("lse");
    }

    [Theory]
    [InlineData("beijing", "BJSE", "CN", "CNY", null, "Asia/Shanghai")]
    [InlineData("shanghai", "XSHG", "CN", "CNY", ".SS", "Asia/Shanghai")]
    [InlineData("shenzhen", "XSHE", "CN", "CNY", ".SZ", "Asia/Shanghai")]
    [InlineData("hong-kong", "XHKG", "HK", "HKD", ".HK", "Asia/Hong_Kong")]
    [InlineData("tokyo", "XTKS", "JP", "JPY", ".T", "Asia/Tokyo")]
    [InlineData("tsx", "XTSE", "CA", "CAD", ".TO", "America/Toronto")]
    [InlineData("tsx-venture", "XTSX", "CA", "CAD", ".V", "America/Toronto")]
    [InlineData("cse", "XCNQ", "CA", "CAD", ".CN", "America/Toronto")]
    [InlineData("cboe-canada", "NEOE", "CA", "CAD", ".NE", "America/Toronto")]
    [InlineData("nse", "XNSE", "IN", "INR", ".NS", "Asia/Kolkata")]
    [InlineData("bse", "XBOM", "IN", "INR", ".BO", "Asia/Kolkata")]
    [InlineData("sao-paulo", "BVMF", "BR", "BRL", ".SA", "America/Sao_Paulo")]
    [InlineData("kospi", "XKRX", "KR", "KRW", ".KS", "Asia/Seoul")]
    [InlineData("kosdaq", "XKOS", "KR", "KRW", ".KQ", "Asia/Seoul")]
    [InlineData("konex", "XKON", "KR", "KRW", null, "Asia/Seoul")]
    [InlineData("asx", "XASX", "AU", "AUD", ".AX", "Australia/Sydney")]
    [InlineData("six", "XSWX", "CH", "CHF", ".SW", "Europe/Zurich")]
    [InlineData("sgx", "XSES", "SG", "SGD", ".SI", "Asia/Singapore")]
    [InlineData("twse", "XTAI", "TW", "TWD", ".TW", "Asia/Taipei")]
    [InlineData("tpex", "ROCO", "TW", "TWD", ".TWO", "Asia/Taipei")]
    [InlineData("idx", "XIDX", "ID", "IDR", null, "Asia/Jakarta")]
    [InlineData("hose", "XSTC", "VN", "VND", ".VN", "Asia/Ho_Chi_Minh")]
    public void NativeMarketsRequireHostDirectoryEvidenceWithoutFirds(
        string code,
        string mic,
        string country,
        string currency,
        string suffix,
        string timeZone
    )
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.MarketIdentifierCodes.Should().Equal(mic);
        market.CountryCode.Should().Be(country);
        market.Currency.Should().Be(currency);
        market.SymbolSuffix.Should().Be(suffix);
        market.TimeZoneId.Should().Be(timeZone);
        market.FirdsAuthority.Should().BeNull();
        market.DirectorySource.Should().BeNull();
    }

    [Fact]
    public void NasdaqMarkets_AgreeWithTheNasdaqNordicDefinitions()
    {
        var catalogued = EquityMarketCatalog
            .All.Where(market => market.DirectorySource == "nasdaq-nordic")
            .ToList();
        catalogued.Should().HaveCount(NasdaqNordicMarket.All.Count);
        foreach (var market in catalogued)
        {
            var nasdaq = NasdaqNordicMarket.FromSlug(market.Code["nasdaq-".Length..]);
            nasdaq.Should().NotBeNull(market.Code);
            market
                .MarketIdentifierCodes.Should()
                .Equal(nasdaq.MainMarketIdentifierCode, nasdaq.FirstNorthIdentifierCode);
            market.DelayedTradeSource.Should().BeNull();
        }
    }

    [Fact]
    public void Xetra_ReadsDeutscheBoersesDelayedPostTradeParts()
    {
        var xetra = EquityMarketCatalog.TryGet("xetra");

        xetra.DelayedTradeSource.Should().Be("xetra");
        xetra.DelayedTradeLocationCode.Should().Be("DETR");
        xetra.DelayedTradeUnprintedKinds.Should().BeEmpty();
    }

    [Fact]
    public void EuronextMarkets_AgreeWithTheEuronextDirectoryDefinitions()
    {
        var catalogued = EquityMarketCatalog
            .All.Where(market => market.DirectorySource == "euronext")
            .ToList();
        catalogued.Should().HaveCount(EuronextMarket.All.Count);
        foreach (var market in catalogued)
        {
            var euronext = EuronextMarket.FromSlug(market.Code["euronext-".Length..]);
            euronext.Should().NotBeNull(market.Code);
            // A market stores its equities directory's venues plus any venue only its product list covers (Milan's
            // ETFplus); a stored code no Euronext list names would hold lines no capture can state.
            euronext.MarketIdentifierCodes.Should().BeSubsetOf(market.MarketIdentifierCodes);
            market
                .MarketIdentifierCodes.Except(euronext.MarketIdentifierCodes)
                .Should()
                .BeSubsetOf(euronext.ProductMarketIdentifierCodes, market.Code);
            market.DelayedTradeSource.Should().Be("euronext");
            market.DelayedTradeLocationCode.Should().Be(euronext.TradesLocationCode);
            // A market's funds and notes print exactly where the source reads the location's funds file.
            var readsFunds = EuronextDelayedTradeSource.ReadsFunds(market.DelayedTradeLocationCode);
            market
                .PrintsDelayedTrades(EquitySecurityKind.ExchangeTradedFund)
                .Should()
                .Be(readsFunds, market.Code);
            market
                .PrintsDelayedTrades(EquitySecurityKind.ExchangeTradedNote)
                .Should()
                .Be(readsFunds, market.Code);
        }
    }

    [Theory]
    [InlineData("XLIS", "euronext-lisbon", "PT", ".LS", "Europe/Lisbon")]
    [InlineData("ALXP", "euronext-paris", "FR", ".PA", "Europe/Paris")]
    [InlineData("XETR", "xetra", "DE", ".DE", "Europe/Berlin")]
    [InlineData("XLON", "lse", "GB", ".L", "Europe/London")]
    [InlineData("FNSE", "nasdaq-stockholm", "SE", ".ST", "Europe/Stockholm")]
    [InlineData("XCSE", "nasdaq-copenhagen", "DK", ".CO", "Europe/Copenhagen")]
    [InlineData("XMAD", "bme", "ES", ".MC", "Europe/Madrid")]
    [InlineData("XWAR", "gpw", "PL", ".WA", "Europe/Warsaw")]
    public void ByMarketIdentifierCode_ReturnsTheVerifiedMarket(
        string mic,
        string code,
        string country,
        string suffix,
        string timeZone
    )
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode(mic);
        market.Code.Should().Be(code);
        market.CountryCode.Should().Be(country);
        market.SymbolSuffix.Should().Be(suffix);
        market.TimeZoneId.Should().Be(timeZone);
        EquityMarketCatalog.TryGet(code).Should().BeSameAs(market);
    }

    // "US" on a stored listing means SEC's directory, so the over-the-counter market stores a user-assigned code, shows the
    // US, and never keeps a European regulator's market from admitting the same company's requested line.
    [Fact]
    public void UsOverTheCounter_StoresItsOwnCountryCodeAndShowsTheUs()
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode("OTCM");

        market.CountryCode.Should().Be("QY");
        market.ShownCountryCode.Should().Be("US");
        EquityMarketCatalog.BareTickerCodes.Should().Equal("OTCM");
        EquityMarketCatalog.UsOverTheCounterCodes.Should().Equal("OTCM");
        EquityMarketCatalog.NeverPresentingCodes.Should().Equal("OTCM");
        EquityMarketCatalog.IssuingCountriesHomedOutsideFirds.Should().NotContain("QY");
        EquityMarketCatalog.CodesAllowingRequestedLinesElsewhere.Should().Contain("OTCM");
        EquityMarketCatalog.TryGet("xetra").ShownCountryCode.Should().Be("DE");
    }

    [Fact]
    public void UnknownVenuesAndCodes_ResolveToNothing()
    {
        EquityMarketCatalog.ByMarketIdentifierCode("XNYS").Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode(null).Should().BeNull();
        EquityMarketCatalog.TryGet("nyse").Should().BeNull();
        EquityMarketCatalog.TryGet(null).Should().BeNull();
    }

    // Pinned to the first and last continuous prints and the closing-auction cluster of each market's
    // delayed-trades file for 2026-09-15, read in the market's own time zone.
    [Theory]
    [InlineData("euronext-paris", 9, 0, 17, 30, 17, 35)]
    [InlineData("euronext-amsterdam", 9, 0, 17, 30, 17, 35)]
    [InlineData("euronext-brussels", 9, 0, 17, 30, 17, 35)]
    [InlineData("euronext-milan", 9, 0, 17, 30, 17, 35)]
    [InlineData("euronext-dublin", 8, 0, 16, 28, 16, 30)]
    [InlineData("euronext-lisbon", 8, 0, 16, 30, 16, 35)]
    [InlineData("euronext-oslo", 9, 0, 16, 20, 16, 25)]
    public void EuronextSessions_MatchTheVenuesOwnPrints(
        string code,
        int openHour,
        int openMinute,
        int closeHour,
        int closeMinute,
        int auctionHour,
        int auctionMinute
    )
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.SessionOpen.Should().Be(new TimeOnly(openHour, openMinute));
        market.SessionClose.Should().Be(new TimeOnly(closeHour, closeMinute));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(auctionHour, auctionMinute));
    }

    // Pinned to a price chart's regular trading period for 7203.T, 6758.T and 9984.T on 2026-10-20 (09:00 to 15:30
    // Tokyo time) and their last continuous one-minute print at 15:24; the closing auction uncrosses at 15:30.
    [Fact]
    public void TokyoSession_MatchesTheVenuesOwnPrints()
    {
        var market = EquityMarketCatalog.TryGet("tokyo");
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.SessionClose.Should().Be(new TimeOnly(15, 25));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(15, 30));
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode("XTKS").Should().BeSameAs(market);
    }

    [Fact]
    public void Tokyo_PrecedesLondonSoATokyoLineHoldsThePresentation()
    {
        var codes = EquityMarketCatalog.All.Select(market => market.Code).ToList();
        codes.IndexOf("tokyo").Should().BeLessThan(codes.IndexOf("lse"));
    }

    // Pinned to the first and last one-minute prints of 2026-10-16 in Toronto time: every venue trades
    // continuously until 15:59, and TSX's closing call prints at 16:00.
    [Theory]
    [InlineData("tsx")]
    [InlineData("tsx-venture")]
    [InlineData("cse")]
    [InlineData("cboe-canada")]
    public void CanadianSessions_MatchTheVenuesOwnPrints(string code)
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.SessionOpen.Should().Be(new TimeOnly(9, 30));
        market.SessionClose.Should().Be(new TimeOnly(16, 0));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(16, 0));
        market.DelayedTradeSource.Should().BeNull();
    }

    // Both exchanges' normal market runs 09:15 to 15:30 India time with no closing auction: the close is the last
    // half hour's volume-weighted price, so the session ends with the last continuous print.
    [Theory]
    [InlineData("nse", "XNSE")]
    [InlineData("bse", "XBOM")]
    public void IndianSessions_MatchTheVenuesOwnPrints(string code, string mic)
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.SessionOpen.Should().Be(new TimeOnly(9, 15));
        market.SessionClose.Should().Be(new TimeOnly(15, 30));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(15, 30));
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode(mic).Should().BeSameAs(market);
    }

    // B3 opens at 10:00 in São Paulo and closes at 15:55 in New York with the closing call at 16:00 there, so the
    // São Paulo close is 17:55 while the US keeps standard time and 16:55 under US daylight saving.
    [Theory]
    [InlineData(2026, 12, 1, 17, 55, 18, 0)]
    [InlineData(2027, 7, 1, 16, 55, 17, 0)]
    public void B3Close_FollowsNewYorksClock(
        int year,
        int month,
        int day,
        int closeHour,
        int closeMinute,
        int auctionHour,
        int auctionMinute
    )
    {
        var market = EquityMarketCatalog.TryGet("sao-paulo");
        market.SessionOpen.Should().Be(new TimeOnly(10, 0));
        market
            .CloseOn(new DateOnly(year, month, day))
            .Should()
            .Be((new TimeOnly(closeHour, closeMinute), new TimeOnly(auctionHour, auctionMinute)));
        EquityMarketCatalog.ByMarketIdentifierCode("BVMF").Should().BeSameAs(market);
    }

    [Fact]
    public void AMarketOnItsOwnClock_ClosesAtTheSameTimeAllYear()
    {
        var market = EquityMarketCatalog.TryGet("euronext-paris");
        market
            .CloseOn(new DateOnly(2027, 7, 1))
            .Should()
            .Be(market.CloseOn(new DateOnly(2026, 12, 1)));
        market
            .CloseOn(new DateOnly(2027, 7, 1))
            .Should()
            .Be((market.SessionClose, market.ClosingAuctionEnd));
    }

    // Euronext prints funds and notes in a funds file read beside the equities file where the market's product list
    // is read; Deutsche Börse's Xetra parts print shares, funds and notes alike, and a market reading no file prints none.
    [Theory]
    [InlineData("euronext-paris", EquitySecurityKind.OrdinaryShare, true)]
    [InlineData("euronext-paris", null, true)]
    [InlineData("euronext-paris", EquitySecurityKind.ExchangeTradedFund, true)]
    [InlineData("euronext-amsterdam", EquitySecurityKind.ExchangeTradedNote, true)]
    [InlineData("euronext-oslo", EquitySecurityKind.ExchangeTradedNote, true)]
    [InlineData("euronext-lisbon", EquitySecurityKind.OrdinaryShare, true)]
    [InlineData("euronext-lisbon", EquitySecurityKind.ExchangeTradedFund, false)]
    [InlineData("euronext-milan", EquitySecurityKind.ExchangeTradedNote, true)]
    [InlineData("xetra", EquitySecurityKind.OrdinaryShare, true)]
    [InlineData("xetra", EquitySecurityKind.ExchangeTradedFund, true)]
    [InlineData("xetra", EquitySecurityKind.ExchangeTradedNote, true)]
    [InlineData("lse", EquitySecurityKind.OrdinaryShare, false)]
    public void DelayedTrades_PrintOnlyTheKindsTheMarketsFileCarries(
        string code,
        EquitySecurityKind? kind,
        bool prints
    ) => EquityMarketCatalog.TryGet(code).PrintsDelayedTrades(kind).Should().Be(prints);

    // Korea Exchange's regular session runs 09:00 to 15:30 Seoul time with no midday break across KOSPI,
    // KOSDAQ and KONEX: continuous trading ends at 15:20 and the closing call uncrosses at 15:30.
    [Theory]
    [InlineData("kospi", "XKRX")]
    [InlineData("kosdaq", "XKOS")]
    [InlineData("konex", "XKON")]
    public void KoreanSessions_MatchTheVenuesOwnPrints(string code, string mic)
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.SessionClose.Should().Be(new TimeOnly(15, 20));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(15, 30));
        market.MiddayBreakStart.Should().BeNull();
        market.MiddayBreakEnd.Should().BeNull();
        market.NumericTickerWidth.Should().Be(6);
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode(mic).Should().BeSameAs(market);
    }

    [Fact]
    public void Nse_PrecedesBseAndLondonSoAnNseLineHoldsThePresentation()
    {
        var codes = EquityMarketCatalog.All.Select(market => market.Code).ToList();
        codes.IndexOf("nse").Should().BeLessThan(codes.IndexOf("bse"));
        codes.IndexOf("bse").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("sao-paulo").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("kospi").Should().BeLessThan(codes.IndexOf("kosdaq"));
        codes.IndexOf("kosdaq").Should().BeLessThan(codes.IndexOf("konex"));
        codes.IndexOf("konex").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("asx").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("six").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("sgx").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("twse").Should().BeLessThan(codes.IndexOf("tpex"));
        codes.IndexOf("tpex").Should().BeLessThan(codes.IndexOf("lse"));
        codes.IndexOf("hose").Should().BeLessThan(codes.IndexOf("lse"));
    }

    // ASX normal trading runs 10:00 to 16:00 Sydney time with no midday break, and the closing single price auction
    // uncrosses by 16:11; tickers are letters, so no numeric padding applies.
    [Fact]
    public void AsxSession_MatchesThePublishedTradingHours()
    {
        var market = EquityMarketCatalog.TryGet("asx");
        market.SessionOpen.Should().Be(new TimeOnly(10, 0));
        market.SessionClose.Should().Be(new TimeOnly(16, 0));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(16, 11));
        market.MiddayBreakStart.Should().BeNull();
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode("XASX").Should().BeSameAs(market);
        EquityMarketCatalog.IssuingCountriesHomedOutsideFirds.Should().Contain("AU");
    }

    // SIX trades continuously from 09:00 to 17:20 Zurich time and its closing auction ends at 17:30; trading at last to
    // 17:40 repeats the closing price and moves nothing.
    [Fact]
    public void SixSession_MatchesThePublishedTradingHours()
    {
        var market = EquityMarketCatalog.TryGet("six");
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.SessionClose.Should().Be(new TimeOnly(17, 20));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(17, 30));
        market.MiddayBreakStart.Should().BeNull();
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode("XSWX").Should().BeSameAs(market);
    }

    // SGX trades continuously from 09:00 to 12:00 and 13:00 to 17:00 Singapore time and its closing routine ends at
    // 17:06; trade at close to 17:16 repeats the closing price and moves nothing.
    [Fact]
    public void SgxSession_MatchesThePublishedTradingHours()
    {
        var market = EquityMarketCatalog.TryGet("sgx");
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.MiddayBreakStart.Should().Be(new TimeOnly(12, 0));
        market.MiddayBreakEnd.Should().Be(new TimeOnly(13, 0));
        market.SessionClose.Should().Be(new TimeOnly(17, 0));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(17, 6));
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode("XSES").Should().BeSameAs(market);
    }

    // ISO 10383 gives Catalist and the Global Listing board segment codes of their own. A share homed on one is homed on
    // SGX, whose listings are stored under the operating code alone.
    [Theory]
    [InlineData("XSCA")]
    [InlineData("XSGL")]
    public void SgxBoards_AreHomeVenuesNoListingStores(string mic)
    {
        EquityMarketCatalog.TryGet("sgx").IsHomeVenue(mic).Should().BeTrue();
        EquityMarketCatalog.ByMarketIdentifierCode(mic).Should().BeNull();
    }

    // Both exchanges trade continuously from 09:00 to 13:25 Taipei time with no midday break, and the closing call
    // uncrosses at 13:30.
    [Theory]
    [InlineData("twse", "XTAI")]
    [InlineData("tpex", "ROCO")]
    public void TaiwaneseSessions_MatchThePublishedTradingHours(string code, string mic)
    {
        var market = EquityMarketCatalog.TryGet(code);
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.SessionClose.Should().Be(new TimeOnly(13, 25));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(13, 30));
        market.MiddayBreakStart.Should().BeNull();
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode(mic).Should().BeSameAs(market);
    }

    // The regular board trades continuously from 09:00 to 15:50 Jakarta time with a break from 12:00 to 13:30, longer on
    // Fridays, and the pre-closing match ends by 16:02.
    [Fact]
    public void IdxSession_MatchesThePublishedTradingHours()
    {
        var market = EquityMarketCatalog.TryGet("idx");
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.SessionClose.Should().Be(new TimeOnly(15, 50));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(16, 2));
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        market.AwaitsPrices.Should().BeTrue();
        EquityMarketCatalog.ByMarketIdentifierCode("XIDX").Should().BeSameAs(market);
    }

    // Thursday 17 and Friday 18 December 2026: Jakarta's Friday break starts earlier and ends later.
    [Theory]
    [InlineData(2026, 12, 14, 12, 0, 13, 30)]
    [InlineData(2026, 12, 17, 12, 0, 13, 30)]
    [InlineData(2026, 12, 18, 11, 30, 14, 0)]
    [InlineData(2026, 12, 19, 12, 0, 13, 30)]
    public void IdxBreak_IsLongerOnFridays(
        int year,
        int month,
        int day,
        int startHour,
        int startMinute,
        int endHour,
        int endMinute
    )
    {
        EquityMarketCatalog
            .TryGet("idx")
            .MiddayBreakOn(new DateOnly(year, month, day))
            .Should()
            .Be((new TimeOnly(startHour, startMinute), new TimeOnly(endHour, endMinute)));
    }

    // Every other market keeps one break, or none, on every weekday.
    [Fact]
    public void MiddayBreakOn_IsTheUsualBreakOnEveryDayOfAMarketWithoutOverrides()
    {
        var week = Enumerable.Range(14, 7).Select(day => new DateOnly(2026, 12, day)).ToList();
        foreach (
            var market in EquityMarketCatalog.All.Where(market =>
                market.MiddayBreakOverrides.Count == 0
            )
        )
        {
            (TimeOnly, TimeOnly)? usual =
                market.MiddayBreakStart is { } start && market.MiddayBreakEnd is { } end
                    ? (start, end)
                    : null;
            week.Select(market.MiddayBreakOn).Should().AllBeEquivalentTo(usual, market.Code);
        }
        EquityMarketCatalog
            .TryGet("euronext-paris")
            .MiddayBreakOn(new DateOnly(2026, 12, 18))
            .Should()
            .BeNull();
        EquityMarketCatalog
            .TryGet("sgx")
            .MiddayBreakOn(new DateOnly(2026, 12, 18))
            .Should()
            .Be((new TimeOnly(12, 0), new TimeOnly(13, 0)));
        EquityMarketCatalog
            .All.Where(market => market.MiddayBreakOverrides.Count > 0)
            .Select(market => market.Code)
            .Should()
            .Equal("idx");
    }

    // HOSE opens with a call from 09:00, trades continuously to 11:30 and from 13:00 to 14:30 Ho Chi Minh City time, and its
    // closing call uncrosses at 14:45. Hanoi's two codes name other venues and stay uncatalogued.
    [Fact]
    public void HoseSession_MatchesThePublishedTradingHours()
    {
        var market = EquityMarketCatalog.TryGet("hose");
        market.SessionOpen.Should().Be(new TimeOnly(9, 0));
        market.MiddayBreakStart.Should().Be(new TimeOnly(11, 30));
        market.MiddayBreakEnd.Should().Be(new TimeOnly(13, 0));
        market.SessionClose.Should().Be(new TimeOnly(14, 30));
        market.ClosingAuctionEnd.Should().Be(new TimeOnly(14, 45));
        market.NumericTickerWidth.Should().BeNull();
        market.DelayedTradeSource.Should().BeNull();
        EquityMarketCatalog.CodesAwaitingPrices.Should().Contain("XIDX").And.NotContain("XSTC");
        EquityMarketCatalog.ByMarketIdentifierCode("XSTC").Should().BeSameAs(market);
        EquityMarketCatalog.ByMarketIdentifierCode("HSTC").Should().BeNull();
        EquityMarketCatalog.ByMarketIdentifierCode("XHNX").Should().BeNull();
    }

    [Theory]
    [InlineData("vienna", "WBDM", ".VI", "EUR", "09:00", "17:30", "17:35", false)]
    [InlineData("athens", "ENAX", ".AT", "EUR", "10:30", "17:00", "17:09")]
    [InlineData("bucharest", "XBSE", ".RO", "RON", "10:00", "17:45", "17:50")]
    [InlineData("prague", "XPRM", ".PR", "CZK", "09:00", "16:45", "16:55")]
    [InlineData("vilnius", "FNLT", ".VS", "EUR", "10:00", "15:55", "16:00")]
    [InlineData("tallinn", "FNEE", ".TL", "EUR", "10:00", "15:55", "16:00")]
    [InlineData("riga", "FNLV", ".RG", "EUR", "10:00", "15:55", "16:00")]
    [InlineData("reykjavik", "FNIS", ".IC", "ISK", "09:30", "15:25", "15:30")]
    [InlineData("budapest", "XBUD", ".BD", "HUF", "09:00", "17:00", "17:15")]
    public void RegisterMarkets_StateTheirHoursAndStayClosedUntilTheirEntryOpensThem(
        string code,
        string segment,
        string suffix,
        string currency,
        string open,
        string close,
        string auctionEnd,
        bool awaitsPrices = true
    )
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode(segment);
        market.Code.Should().Be(code);
        market.IsFirdsVenue(segment).Should().BeTrue();
        market.IsHomeVenue(segment).Should().BeTrue();
        market.SymbolSuffix.Should().Be(suffix);
        EquityQuotationUnits.Matches(currency, market.Currency, 1m).Should().BeTrue();
        market.SessionOpen.Should().Be(TimeOnly.Parse(open, CultureInfo.InvariantCulture));
        market.SessionClose.Should().Be(TimeOnly.Parse(close, CultureInfo.InvariantCulture));
        market
            .ClosingAuctionEnd.Should()
            .Be(TimeOnly.Parse(auctionEnd, CultureInfo.InvariantCulture));
        market.AwaitsPrices.Should().Be(awaitsPrices, "stated hours never open a market");
        market
            .MarketIdentifierCodes.Should()
            .OnlyContain(mic =>
                EquityMarketCatalog.CodesAwaitingPrices.Contains(mic) == awaitsPrices
            );
    }

    [Fact]
    public void Prague_UsesTheClosingHoursForTheSessionDate()
    {
        var market = EquityMarketCatalog.TryGet("prague");
        market.CloseOn(new(2026, 12, 30)).Should().Be((new TimeOnly(16, 10), new TimeOnly(16, 15)));
        market.CloseOn(new(2027, 1, 4)).Should().Be((new TimeOnly(16, 45), new TimeOnly(16, 55)));
    }

    // The registered markets already admit the lines that companies of these countries requested on them (a Zurich
    // company on Xetra, Oslo or Amsterdam), so cataloguing a market whose directory states ISINs must leave the
    // countries and venues their admission reads as they were.
    [Fact]
    public void MarketsWhoseDirectoryStatesIsins_ChangeNoAdmissionInputOfARegisteredMarket()
    {
        string[] statingIsins = ["XSWX", "XSES", "XTAI", "ROCO", "XIDX", "XSTC"];
        EquityMarketCatalog
            .IssuingCountriesHomedOutsideFirds.Should()
            .BeEquivalentTo("US", "CA", "JP", "CN", "HK", "IN", "BR", "KR", "AU");
        // The over-the-counter market states ISINs too, and a receipt never stands for the company's own requested line.
        EquityMarketCatalog
            .CodesAllowingRequestedLinesElsewhere.Should()
            .Contain([.. statingIsins, "OTCM"]);
        EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .Should()
            .NotContain(market =>
                statingIsins.Any(mic => market.IsFirdsVenue(mic) || market.IsHomeVenue(mic))
            );
    }
}
