using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsTests : ParadeDbMcpTestBase
{
    private StockPriceTools Sut(IVenueSessionCalendarSource calendar = null) =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            venueCalendars: calendar == null ? [] : [calendar]
        );

    public StockPriceToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static EquityIssuer AaplStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193"
        );

    private static EquityIssuer MsftStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Name: "Microsoft Corporation",
            Cik: "0000789019"
        );

    private EquityDailyStockPrice PriceFor(
        EquityIssuer stock,
        DateOnly date,
        decimal close = 150.00m,
        long volume = 50_000_000
    ) =>
        new()
        {
            Listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, null),
            EquityListingId = Equibles
                .TestSupport.NativeListingSeed.ForStock(DbContext, stock, null)
                .Id,
            Date = date,
            Open = close - 1m,
            High = close + 1m,
            Low = close - 2m,
            Close = close,
            AdjustedClose = close,
            Volume = volume,
        };

    // ── GetStockPrices ───────────────────────────────────────────────────

    // A bare ticker stays the US listing; MIC:TICKER reads the venue's own series, in the unit
    // the exchange quotes (London trades in pence).
    [Fact]
    public async Task VenueSymbol_ReadsThatListingsOwnSeriesInItsQuoteUnit()
    {
        EquityIssuer adr = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BP",
            Name: "BP ADR",
            Cik: "0000313807"
        );
        EquityIssuer london = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BP",
            Name: "BP p.l.c.",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "GBP",
            QuoteUnitMultiplier: 0.01m
        );
        london.Presentation.Listing.IdentitySourceUrl = "https://example.test/fca-register";
        DbContext.AddRange(adr, london);
        DbContext.Add(PriceFor(adr, new DateOnly(2026, 4, 1), close: 35.10m));
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Listing = london.Presentation.Listing,
                EquityListingId = london.Presentation.Listing.Id,
                Date = new DateOnly(2026, 4, 1),
                Open = 450m,
                High = 455m,
                Low = 449m,
                Close = 452.35m,
                AdjustedClose = 452.35m,
                Volume = 1_000_000,
            }
        );
        await DbContext.SaveChangesAsync();

        var venue = await Sut().GetStockPrices("XLON:BP", "2026-03-01", "2026-04-30");
        venue.Should().Contain("XLON:BP (BP p.l.c.), quoted in GBX (pence; 100 GBX = 1 GBP)");
        venue.Should().Contain("452.35").And.NotContain("35.10");

        var us = await Sut().GetStockPrices("BP", "2026-03-01", "2026-04-30");
        us.Should().Contain("35.10").And.NotContain("452.35");

        var latest = await Sut().GetLatestClosingPrices(["XLON:BP", "BP"]);
        latest.Should().Contain("| XLON:BP | 2026-04-01 | 452.35 |");
        latest.Should().Contain("| BP | 2026-04-01 | 35.10 |");
        latest.Should().Contain("XLON:BP in GBX (pence; 100 GBX = 1 GBP)");

        // A provider suffix keeps its dot for the lookup and the row shows the venue symbol.
        (await Sut().GetLatestClosingPrices(["BP.L"]))
            .Should()
            .Contain("| XLON:BP | 2026-04-01 | 452.35 |");

        // Two spellings of that listing in one batch answer one row, not the same row twice.
        var twice = await Sut().GetLatestClosingPrices(["BP.L", "XLON:BP"]);
        twice.Split("| XLON:BP | 2026-04-01 |").Should().HaveCount(2);
    }

    // London quotes one fund in several currencies, each line its own listing: every line reads its own series in the
    // unit it trades in, and a line spelling a US fund's ticker leaves the bare symbol on the US fund. The closes are
    // the 2026-12-08 prints of IE00B4L5Y983's dollar (IWDA) and pence (SWDA) lines.
    [Fact]
    public async Task VenueSymbol_OneFundsCurrencyLines_EachReadsInItsOwnQuoteUnit()
    {
        EquityIssuer usFund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GDX",
            Name: "VanEck Gold Miners ETF",
            Cik: "0001137360"
        );
        EquityIssuer fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "IWDA",
            Name: "iShares Core MSCI World UCITS ETF",
            Isin: "IE00B4L5Y983",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "USD",
            QuoteUnitMultiplier: 1m
        );
        var dollars = fund.Presentation.Listing;
        dollars.IdentitySourceUrl = "https://example.test/lse#IE00B4L5Y983-XLON-USD";
        var pence = new EquityListing
        {
            Security = dollars.Security,
            Ticker = "SWDA",
            MarketIdentifierCode = "XLON",
            MarketCountryCode = "GB",
            Active = true,
            TradingCurrency = "GBP",
            QuoteUnitMultiplier = 0.01m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.test/lse#IE00B4L5Y983-XLON-GBX",
        };
        EquityIssuer londonGold = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GDX",
            Name: "VanEck Gold Miners UCITS ETF",
            Isin: "IE00BQQP9F84",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "USD",
            QuoteUnitMultiplier: 1m
        );
        londonGold.Presentation.Listing.IdentitySourceUrl =
            "https://example.test/lse#IE00BQQP9F84-XLON-USD";
        DbContext.AddRange(usFund, fund, pence, londonGold);
        DbContext.Add(PriceFor(usFund, new DateOnly(2026, 12, 8), close: 71.20m));
        foreach (
            var (listing, close) in new[]
            {
                (dollars, 138.70m),
                (pence, 10665m),
                (londonGold.Presentation.Listing, 88.15m),
            }
        )
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = listing,
                    EquityListingId = listing.Id,
                    Date = new DateOnly(2026, 12, 8),
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = close,
                    Volume = 19_848,
                }
            );
        await DbContext.SaveChangesAsync();

        var inPence = await Sut().GetStockPrices("XLON:SWDA", "2026-12-01", "2026-12-08");
        inPence.Should().Contain("quoted in GBX (pence; 100 GBX = 1 GBP)");
        inPence.Should().Contain("10665").And.NotContain("138.70");

        var inDollars = await Sut().GetStockPrices("XLON:IWDA", "2026-12-01", "2026-12-08");
        inDollars.Should().Contain("quoted in USD");
        inDollars.Should().Contain("138.70").And.NotContain("10665");

        var latest = await Sut().GetLatestClosingPrices(["XLON:IWDA", "XLON:SWDA", "GDX"]);
        latest.Should().Contain("| XLON:IWDA | 2026-12-08 | 138.70 |");
        latest.Should().Contain("| XLON:SWDA | 2026-12-08 | 10665.00 |");
        latest.Should().Contain("XLON:SWDA in GBX (pence; 100 GBX = 1 GBP)");
        latest.Should().Contain("| GDX | 2026-12-08 | 71.20 |").And.NotContain("88.15");
    }

    private async Task<EquityIssuer> SeedLondon(
        params (DateOnly Date, decimal Close, long Volume)[] bars
    )
    {
        EquityIssuer london = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BP",
            Name: "BP p.l.c.",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "GBP",
            QuoteUnitMultiplier: 0.01m
        );
        london.Presentation.Listing.IdentitySourceUrl = "https://example.test/fca-register";
        DbContext.Add(london);
        foreach (var bar in bars)
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = london.Presentation.Listing,
                    EquityListingId = london.Presentation.Listing.Id,
                    Date = bar.Date,
                    Open = bar.Close,
                    High = bar.Close,
                    Low = bar.Close,
                    Close = bar.Close,
                    AdjustedClose = bar.Close,
                    Volume = bar.Volume,
                }
            );
        await DbContext.SaveChangesAsync();
        return london;
    }

    // A split whose listing is unknown is a boundary for the venue series too, so no change is stated across it.
    [Fact]
    public async Task VenueSymbol_UnattributedSplit_WithholdsTheChangeAcrossIt()
    {
        EquityIssuer london = await SeedLondon(
            (new DateOnly(2026, 3, 2), 400m, 1_000),
            (new DateOnly(2026, 3, 3), 452.35m, 1_000)
        );
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = london.Id,
                PriceSeriesTicker = "BP",
                EffectiveDate = new DateOnly(2026, 3, 3),
                Numerator = 1m,
                Denominator = 5m,
                Source = StockSplitSource.ChartFeed,
            }
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetLatestClosingPrices(["XLON:BP"]))
            .Should()
            .Contain("| XLON:BP | 2026-03-03 | 452.35 | — | — |");
    }

    // Tokyo's judged closes carry the 52-week range over a split, never the day change. London's judgments were not
    // checked against another source, so the same verdict changes nothing there.
    [Theory]
    [InlineData("6758", "XTKS", "JP", "JPY", "| 315.00 | 300.00 |", false)]
    [InlineData("BP", "XLON", "GB", "GBP", "| 305.00\\* | 305.00\\* |", true)]
    public async Task VenueSymbol_ClosesJudgedToRunThroughASplit_WidenTheRangeInACheckedMarketOnly(
        string ticker,
        string mic,
        string country,
        string currency,
        string rangeCells,
        bool splitLimited
    )
    {
        var splitDate = new DateOnly(2026, 8, 4);
        var issuer = SeedVenue(
            ticker,
            mic,
            country,
            "Venue company",
            currency,
            (new DateOnly(2025, 8, 12), 300m),
            (splitDate.AddDays(-1), 315m),
            (splitDate, 305m)
        );
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = issuer.Presentation.Listing.Id,
                PriceSeriesTicker = ticker,
                EffectiveDate = splitDate,
                Numerator = 5m,
                Denominator = 1m,
                Source = StockSplitSource.ChartFeed,
                PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous,
                PriceHistoryEvidenceFrom = new DateOnly(1900, 1, 1),
                PriceHistoryEvidenceTo = splitDate,
                PriceHistoryEvidenceTime = DateTime.UtcNow,
            }
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices([$"{mic}:{ticker}"]);

        result
            .Should()
            .Contain($"| {mic}:{ticker} | 2026-08-04 | 305.00 | — | — | 1,000 {rangeCells}")
            .And.Contain("previous session falls before a recorded split");
        result.Contains("latest recorded split").Should().Be(splitLimited);
    }

    // A venue change spans one session only: an untraded session or a long gap leaves it blank.
    [Fact]
    public async Task VenueSymbol_ChangeNeverSpansAnUntradedSessionOrALongGap()
    {
        await SeedLondon(
            (new DateOnly(2026, 3, 2), 400m, 1_000),
            (new DateOnly(2026, 3, 3), 410m, 0),
            (new DateOnly(2026, 3, 4), 452.35m, 1_000)
        );

        (await Sut().GetLatestClosingPrices(["XLON:BP"]))
            .Should()
            .Contain("| XLON:BP | 2026-03-04 | 452.35 | — | — |");
    }

    [Fact]
    public async Task VenueSymbol_LongGapWithoutClosureEvidence_OmitsTheMove()
    {
        await SeedLondon(
            (new DateOnly(2026, 3, 2), 400m, 1_000),
            (new DateOnly(2026, 3, 15), 452.35m, 1_000)
        );

        (await Sut().GetLatestClosingPrices(["XLON:BP"]))
            .Should()
            .Contain("| XLON:BP | 2026-03-15 | 452.35 | — | — |");
    }

    [Fact]
    public async Task VenueSymbol_MissingWednesday_KeepsTheDatedCloseWithoutAChange()
    {
        SeedVenue(
            "RGS",
            "XASX",
            "AU",
            "Australian company",
            "AUD",
            (new DateOnly(2026, 12, 22), 3.78m),
            (new DateOnly(2026, 12, 24), 4.00m)
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetLatestClosingPrices(["XASX:RGS"]))
            .Should()
            .Contain("| XASX:RGS | 2026-12-24 | 4.00 | — | — |");
    }

    [Theory]
    [InlineData(440, "+12.35")]
    [InlineData(441, "—")]
    public async Task VenueSymbol_OnlyAnUnchangedFillerCanSpanAConfirmedHoliday(
        decimal filler,
        string expected
    )
    {
        var thursday = new DateOnly(2026, 4, 2);
        var tuesday = new DateOnly(2026, 4, 7);
        var stock = await SeedLondon(
            (thursday, 440m, 1_000),
            (thursday.AddDays(1), filler, 0),
            (tuesday, 452.35m, 1_000)
        );
        var pair = new LatestCloseSessions(
            stock.Presentation.Listing.Id,
            "XLON",
            tuesday,
            thursday
        );

        (await Sut().GetLatestClosingPrices(["XLON:BP"]))
            .Should()
            .Contain("| XLON:BP | 2026-04-07 | 452.35 | — | — |");
        (await Sut(new Easter(pair)).GetLatestClosingPrices(["XLON:BP"]))
            .Should()
            .Contain($"| XLON:BP | 2026-04-07 | 452.35 | {expected} |");
    }

    private sealed class Easter(LatestCloseSessions pair) : IVenueSessionCalendarSource
    {
        public Task<IReadOnlyDictionary<LatestCloseSessions, VenueSessionCalendar>> GetCalendars(
            IReadOnlyCollection<LatestCloseSessions> pairs,
            CancellationToken cancellationToken = default
        )
        {
            pairs.Should().Equal(pair);
            return Task.FromResult<IReadOnlyDictionary<LatestCloseSessions, VenueSessionCalendar>>(
                new Dictionary<LatestCloseSessions, VenueSessionCalendar>
                {
                    [pair] = new(
                        day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                        day => day.Day is 3 or 6 ? false : null
                    ),
                }
            );
        }
    }

    [Fact]
    public async Task VenueSymbol_UnknownListing_ExplainsTheSymbolForm()
    {
        var result = await Sut().GetStockPrices("XPAR:ZZZZ");

        result.Should().Contain("Listing 'XPAR:ZZZZ' not found").And.Contain("MIC:TICKER");
    }

    private EquityIssuer SeedVenue(
        string ticker,
        string mic,
        string country,
        string name,
        string currency,
        params (DateOnly Date, decimal Close)[] bars
    )
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: currency,
            QuoteUnitMultiplier: 1m
        );
        issuer.Presentation.Listing.IdentitySourceUrl = "https://example.test/venue-directory";
        DbContext.Add(issuer);
        foreach (var bar in bars)
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = issuer.Presentation.Listing,
                    EquityListingId = issuer.Presentation.Listing.Id,
                    Date = bar.Date,
                    Open = bar.Close,
                    High = bar.Close,
                    Low = bar.Close,
                    Close = bar.Close,
                    AdjustedClose = bar.Close,
                    Volume = 1_000,
                }
            );
        return issuer;
    }

    // A line its exchange directory withdrew keeps its stored bars; price history reads them under a notice that
    // opens the answer, and a current-close reader refuses it but names where the history is.
    private async Task<EquityIssuer> SeedWithdrawnLondonLine(DateOnly? delistedOn = null)
    {
        var issuer = SeedVenue(
            "ABCD",
            "XLON",
            "GB",
            "Withdrawn plc",
            "GBP",
            (new DateOnly(2025, 3, 3), 120m),
            (new DateOnly(2025, 3, 4), 121.5m)
        );
        issuer.Presentation.Listing.Active = false;
        issuer.Presentation.Listing.IsDirectoryListed = false;
        issuer.Presentation.Listing.DelistedOn = delistedOn;
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    [Fact]
    public async Task WithdrawnVenueLine_PriceHistoryReadsItsStoredBarsUnderADelistedNotice()
    {
        await SeedWithdrawnLondonLine();
        const string notice =
            "_Note: XLON:ABCD is no longer listed on London Stock Exchange (XLON); its last stored session is 2025-03-04._";

        var prices = await Sut().GetStockPrices("XLON:ABCD", "2025-03-01", "2025-03-31");
        prices.Should().StartWith(notice);
        prices.Should().Contain("Daily prices for XLON:ABCD (Withdrawn plc), quoted in GBP:");
        prices.Should().Contain("| 2025-03-04 | 121.50 |");

        (await Sut().GetStockPrices("XLON:ABCD", "2025-03-01", "2025-03-31", interval: "weekly"))
            .Should()
            .StartWith(notice);
        (await Sut().GetTechnicalIndicators("XLON:ABCD", "sma(2)", "2025-03-01", "2025-03-31"))
            .Should()
            .StartWith(notice);
    }

    [Fact]
    public async Task WithdrawnVenueLine_WithADelistingDate_NamesIt()
    {
        await SeedWithdrawnLondonLine(new DateOnly(2025, 3, 10));

        (await Sut().GetStockPrices("XLON:ABCD", "2025-03-01", "2025-03-31"))
            .Should()
            .StartWith(
                "_Note: XLON:ABCD is no longer listed on London Stock Exchange (XLON): it was delisted on 2025-03-10, and its last stored session is 2025-03-04._"
            );
    }

    [Fact]
    public async Task WithdrawnVenueLine_LatestCloseRefusesItAndPointsToPriceHistory()
    {
        await SeedWithdrawnLondonLine();

        var latest = await Sut().GetLatestClosingPrices(["XLON:ABCD"]);
        latest.Should().Contain("| XLON:ABCD | — | Not found |");
        latest
            .Should()
            .Contain(
                "Note: XLON:ABCD is no longer listed on London Stock Exchange (XLON); its stored daily history is available from GetStockPrices."
            );
        latest.Should().NotContain("121.50");
    }

    // Called as a client calls it, the old symbol of a renumbered line reads the line that trades on and says so. The old
    // line's bars are never joined to it, a range from before the replacement is not answered with the new line's gap, and
    // the new symbol answers as it did before.
    [Fact]
    public async Task ReplacedVenueLine_ReadsTheSuccessorsOwnBarsAndSaysSo()
    {
        var issuer = SeedVenue(
            "NEWS",
            "XETR",
            "DE",
            "Renumbered AG",
            "EUR",
            (new DateOnly(2025, 3, 5), 131.25m)
        );
        var successor = issuer.Presentation.Listing;
        successor.Security.Isin = "DE000A41YHG1";
        var replaced = new EquityListing
        {
            Security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id },
            Ticker = "OLDS",
            MarketCountryCode = "DE",
            MarketIdentifierCode = "XETR",
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.org/OLDS",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            Active = false,
        };
        replaced.EquitySecurityId = replaced.Security.Id;
        DbContext.Add(replaced);
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Listing = replaced,
                EquityListingId = replaced.Id,
                Date = new DateOnly(2025, 3, 4),
                Open = 121.5m,
                High = 121.5m,
                Low = 121.5m,
                Close = 121.5m,
                AdjustedClose = 121.5m,
                Volume = 1_000,
            }
        );
        await DbContext.SaveChangesAsync();
        var before = await Call("XETR:NEWS", "2025-03-31");
        (await Call("XETR:OLDS", "2025-03-31")).Should().Contain("not found");

        DbContext.Add(
            new EquityListingSuccession
            {
                MarketIdentifierCode = "XETR",
                ReplacedIsin = "DE000A2YNT30",
                Ticker = "OLDS",
                EquityListingId = successor.Id,
                SuccessorIsin = successor.Security.Isin,
                EquityIssuerId = issuer.Id,
                Evidence = EquityListingSuccessionEvidence.InstrumentRegister,
                EvidenceSource = "test",
                EffectiveOn = new DateOnly(2025, 3, 5),
            }
        );
        await DbContext.SaveChangesAsync();

        (await Call("XETR:NEWS", "2025-03-31")).Should().Be(before);
        foreach (var symbol in new[] { "XETR:OLDS", "olds.de" })
        {
            var old = await Call(symbol, "2025-03-31");
            old.Should()
                .StartWith(
                    $"{symbol.ToUpperInvariant()} was replaced by XETR:NEWS on 2025-03-05, when its exchange gave the share a new ISIN."
                );
            old.Should().EndWith(before).And.Contain("131.25").And.NotContain("121.50");
            (await Call(symbol, "2025-03-04"))
                .Should()
                .Contain("not found")
                .And.Contain("XETR:NEWS on 2025-03-05")
                .And.NotContain("131.25");
        }
        // A tool that writes is never moved to another symbol than the one it was given.
        foreach (var (readOnly, reads) in new[] { (true, "XETR:NEWS"), (false, "XETR:OLDS") })
        {
            var echo = McpServerTool.Create(
                (string ticker) => $"asked {ticker}",
                new McpServerToolCreateOptions { ReadOnly = readOnly }
            );
            (await Call("XETR:OLDS", "2025-03-31", echo)).Should().EndWith($"asked {reads}");
        }
    }

    // The tool with the decorator every registered tool gets.
    private async Task<string> Call(string ticker, string endDate, McpServerTool inner = null)
    {
        var tool = new ReplacedListingTool(
            inner
                ?? McpServerTool.Create(
                    typeof(StockPriceTools).GetMethod(nameof(StockPriceTools.GetStockPrices)),
                    Sut()
                ),
            NullLogger<ReplacedListingTool>()
        );
        var arguments = new Dictionary<string, JsonElement>
        {
            ["ticker"] = JsonSerializer.SerializeToElement(ticker),
            ["startDate"] = JsonSerializer.SerializeToElement("2025-03-01"),
            ["endDate"] = JsonSerializer.SerializeToElement(endDate),
        };
        var request = new RequestContext<CallToolRequestParams>(
            Substitute.For<McpServer>(),
            new JsonRpcRequest { Method = RequestMethods.ToolsCall },
            new CallToolRequestParams { Name = "GetStockPrices", Arguments = arguments }
        )
        {
            Services = new ServiceCollection()
                .AddSingleton(new EquityIssuerRepository(DbContext))
                .BuildServiceProvider(),
        };
        var result = await tool.InvokeAsync(request);
        arguments["ticker"]
            .GetString()
            .Should()
            .Be(ticker, "what the caller sent is what is recorded");
        return result.Content.OfType<TextContentBlock>().Single().Text;
    }

    // A bare ticker only one listing abroad uses (Xetra's SXR8) reads that listing, says so, and is not unknown.
    [Fact]
    public async Task BareTickerListedOnlyAbroad_ReadsItsSoleListingAndSaysSo()
    {
        SeedVenue(
            "SXR8",
            "XETR",
            "DE",
            "iShares Core S&P 500",
            "EUR",
            (new DateOnly(2026, 4, 1), 612.40m)
        );
        await DbContext.SaveChangesAsync();

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var prices = await Sut().GetStockPrices("SXR8", "2026-03-01", "2026-04-30");
        prices
            .Should()
            .Contain("Daily prices for XETR:SXR8 (iShares Core S&P 500), quoted in EUR:");
        prices.Should().Contain("612.40");
        prices
            .Should()
            .Contain(
                "_Note: 'SXR8' has no US listing; resolved to XETR:SXR8 (iShares Core S&P 500), quoted in EUR. Pass XETR:SXR8 directly to target this exchange._"
            );
        outcome.Read().Should().Be(((string)null, (string)null));

        var batch = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var latest = await Sut().GetLatestClosingPrices(["SXR8", "ZZZZ", "XETR:SXR8"]);
        latest.Split("| XETR:SXR8 | 2026-04-01 | 612.40 |").Should().HaveCount(2);
        latest.Should().Contain("| ZZZZ | — | Not found |").And.NotContain("| SXR8 |");
        latest.Should().Contain("XETR:SXR8 in EUR");
        latest
            .Should()
            .Contain(
                "Note: bare ticker(s) with no US listing resolved to their sole covered listing outside the US: SXR8 → XETR:SXR8 (iShares Core S&P 500)."
            );
        batch.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.UnknownIdentifier, "ZZZZ"));
    }

    // Hong Kong pads its codes to five digits, so a bare 700 reads XHKG:00700.
    [Fact]
    public async Task BareNumericTicker_ReadsThePaddedHongKongListing()
    {
        SeedVenue(
            "00700",
            "XHKG",
            "HK",
            "Tencent Holdings",
            "HKD",
            (new DateOnly(2026, 4, 1), 512.50m)
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("700", "2026-03-01", "2026-04-30"))
            .Should()
            .Contain("Daily prices for XHKG:00700 (Tencent Holdings), quoted in HKD:")
            .And.Contain("512.50");
    }

    // A bare ticker several listings abroad use is refused, naming each MIC:TICKER spelling.
    [Fact]
    public async Task BareTickerListedOnSeveralExchangesAbroad_NamesEachSpelling()
    {
        SeedVenue("BCP", "XLIS", "PT", "Banco Comercial Portugues", "EUR");
        SeedVenue("BCP", "XBOM", "IN", "B.C. Power Controls", "INR");
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("BCP"))
            .Should()
            .Be(
                "Stock 'BCP' not found. A bare ticker reads US listings; outside the US 'BCP' is listed as "
                    + "XBOM:BCP (B.C. Power Controls), XLIS:BCP (Banco Comercial Portugues). "
                    + "Pass the MIC:TICKER spelling of the one you mean."
            );

        var latest = await Sut().GetLatestClosingPrices(["BCP"]);
        latest.Should().Contain("| BCP | — | Not found |");
        latest
            .Should()
            .Contain("BCP → XBOM:BCP (B.C. Power Controls), XLIS:BCP (Banco Comercial Portugues)");
    }

    // A ticker a delisted US company held never reads a listing abroad: Foot Locker's FL is not Frontier Lithium.
    [Fact]
    public async Task BareTickerOfADelistedUsCompany_NeverReadsTheListingAbroad()
    {
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "FL",
                Name: "Foot Locker, Inc.",
                Cik: "0000850209",
                Active: false,
                DelistedOn: new DateOnly(2025, 9, 8)
            )
        );
        SeedVenue(
            "FL",
            "XTSX",
            "CA",
            "Frontier Lithium Inc.",
            "CAD",
            (new DateOnly(2026, 4, 1), 0.82m)
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("FL", "2026-03-01", "2026-04-30"))
            .Should()
            .Be(
                "Stock 'FL' not found. US listing 'FL' (Foot Locker, Inc.) was delisted on 2025-09-08. "
                    + "Outside the US 'FL' is listed as XTSX:FL (Frontier Lithium Inc.); pass MIC:TICKER if you meant that listing. "
                    + "No daily price history is stored for the delisted US listing 'FL'."
            );

        var latest = await Sut().GetLatestClosingPrices(["FL"]);
        latest.Should().Contain("| FL | — | Not found |").And.NotContain("| XTSX:FL |");
        latest
            .Should()
            .Contain("FL → US listing 'FL' (Foot Locker, Inc.) was delisted on 2025-09-08");
        latest.Should().Contain("FL → XTSX:FL (Frontier Lithium Inc.)");
    }

    [Fact]
    public async Task GetStockPrices_DelistedUsTickerWithStoredBars_DoesNotSayNoneAreStored()
    {
        var delisted = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "FL",
            Name: "Foot Locker, Inc.",
            Cik: "0000850209",
            Active: false,
            DelistedOn: new DateOnly(2025, 9, 8)
        );
        DbContext.Add(delisted);
        DbContext.Add(PriceFor(delisted, new DateOnly(2025, 9, 5), close: 24m));
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("FL"))
            .Should()
            .Be(
                "Stock 'FL' not found. US listing 'FL' (Foot Locker, Inc.) was delisted on 2025-09-08. "
                    + "Daily price history is stored for the delisted US listing 'FL', but this server reads prices for current US tickers only."
            );
    }

    // LO trades for a fund now, so a note about Lorillard's line names it by the symbol that reads it, never as LO.
    [Fact]
    public async Task GetStockPrices_DatedSymbolOfAReusedTicker_NamesTheDepartedLineByItsDatedSymbol()
    {
        var departed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Cik: "0001424847",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Fund trust",
            Cik: "0001722388"
        );
        DbContext.AddRange(departed, fund);
        DbContext.Add(PriceFor(departed, new DateOnly(2015, 6, 12), close: 72m));
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("LO@2015-06-15"))
            .Should()
            .Be(
                "Stock 'LO@2015-06-15' not found. US listing 'LO@2015-06-15' (Lorillard, Inc.) was delisted on 2015-06-15. "
                    + "Daily price history is stored for the delisted US listing 'LO@2015-06-15', but this server reads prices for current US tickers only."
            );
    }

    // A range after a retired line's end is not a session still settling, and one before the end is missing data.
    [Theory]
    [InlineData("2025-04-01", "2025-04-30", false)]
    [InlineData("2025-03-06", "2025-03-07", true)]
    public async Task GetStockPrices_RangeAfterARetiredLinesHistory_NamesTheHistory(
        string start,
        string end,
        bool missing
    )
    {
        await SeedWithdrawnLondonLine(new DateOnly(2025, 3, 10));

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        (await Sut().GetStockPrices("XLON:ABCD", start, end))
            .Should()
            .EndWith(
                $"No price data found for XLON:ABCD from {start} to {end}. This listing is retired, and its stored daily history runs from 2025-03-03 to 2025-03-04."
            );
        (outcome.Read().Item1 != null).Should().Be(missing);
    }

    [Fact]
    public async Task GetStockPrices_RetiredLineWithoutAnyBar_SaysNoRangeHasPrices()
    {
        await SeedWithdrawnLondonLine(new DateOnly(2025, 3, 10));
        DbContext.RemoveRange(DbContext.Set<EquityDailyStockPrice>());
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("XLON:ABCD", "2025-03-01", "2025-03-31"))
            .Should()
            .EndWith(
                "No daily price history is stored for XLON:ABCD, for this date range or any other."
            );
    }

    // A former ticker of a company that still trades names its new ticker.
    [Fact]
    public async Task BareTickerARenamedUsCompanyLeft_NamesItsNewTicker()
    {
        var meta = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "META",
            Name: "Meta Platforms, Inc.",
            Cik: "0001326801"
        );
        meta.Presentation.Listing.Security.Listings.Add(
            new EquityListing
            {
                Security = meta.Presentation.Listing.Security,
                EquitySecurityId = meta.Presentation.Listing.Security.Id,
                Ticker = "FB",
                MarketCountryCode = "US",
                Active = false,
            }
        );
        DbContext.Add(meta);
        await DbContext.SaveChangesAsync();

        (await Sut().GetStockPrices("FB"))
            .Should()
            .Be(
                "Stock 'FB' not found. US listing 'FB' is now listed as 'META' (Meta Platforms, Inc.)."
            );
    }

    // An empty range after the newest settled bar is not missing data; one before the stored history is, and
    // names that history; a weekend inside it says weekends have no bars.
    [Fact]
    public async Task GetStockPrices_EmptyRange_SaysWhereTheStoredHistoryLies()
    {
        var aapl = AaplStock();
        DbContext.Add(aapl);
        DbContext.Add(PriceFor(aapl, new DateOnly(2026, 4, 2), close: 150m));
        DbContext.Add(PriceFor(aapl, new DateOnly(2026, 4, 6), close: 152m));
        await DbContext.SaveChangesAsync();

        var unsettled = Equibles.Core.Contracts.AnswerOutcome.Begin();
        (await Sut().GetStockPrices("AAPL", "2026-04-07", "2026-04-07"))
            .Should()
            .StartWith(
                "No settled daily bar found for AAPL from 2026-04-07 to 2026-04-07 — the latest settled close is 2026-04-06."
            );
        unsettled.Read().Should().Be(((string)null, (string)null));

        var before = Equibles.Core.Contracts.AnswerOutcome.Begin();
        (await Sut().GetStockPrices("AAPL", "2025-01-01", "2025-02-01"))
            .Should()
            .Be(
                "No price data found for AAPL from 2025-01-01 to 2025-02-01 — stored daily history runs from 2026-04-02 to 2026-04-06."
            );
        before.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "AAPL"));

        var weekend = Equibles.Core.Contracts.AnswerOutcome.Begin();
        (await Sut().GetStockPrices("AAPL", "2026-04-04", "2026-04-05", interval: "weekly"))
            .Should()
            .Be(
                "No traded price data found for AAPL from 2026-04-04 to 2026-04-05 (stored daily history runs 2026-04-02 to 2026-04-06; weekends and market holidays have no bars)."
            );
        weekend.Read().Should().Be(((string)null, (string)null));
    }

    [Fact]
    public async Task GetStockPrices_UnknownTicker_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetStockPrices("ZZZZ");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetStockPrices_StockWithoutPrices_ReturnsEmptyRangeMessage()
    {
        DbContext.Set<EquityIssuer>().Add(AaplStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices("AAPL", startDate: "2026-04-01", endDate: "2026-04-30");

        result.Should().Contain("No price data found for AAPL");
    }

    [Fact]
    public async Task GetStockPrices_RendersOhlcvTableAscending()
    {
        EquityIssuer stock = AaplStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, new DateOnly(2026, 4, 1), close: 175.50m, volume: 50_000_000),
                PriceFor(stock, new DateOnly(2026, 4, 2), close: 176.25m, volume: 45_000_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices("AAPL", startDate: "2026-03-01", endDate: "2026-04-30");

        result.Should().Contain("Daily prices for AAPL (Apple Inc)");
        result.Should().Contain("2026-04-01");
        result.Should().Contain("175.50");
        result.Should().Contain("176.25");
        result.Should().Contain("50,000,000");
        result.IndexOf("2026-04-01").Should().BeLessThan(result.IndexOf("2026-04-02"));
    }

    [Fact]
    public async Task GetStockPrices_ExcludesZeroVolumeCarryForwardRows()
    {
        EquityIssuer stock = AaplStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, new DateOnly(2026, 4, 1), close: 175.50m),
                PriceFor(stock, new DateOnly(2026, 4, 2), close: 175.50m, volume: 0)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices("AAPL", startDate: "2026-04-01", endDate: "2026-04-30");

        result.Should().Contain("2026-04-01");
        result.Should().NotContain("2026-04-02");
    }

    [Fact]
    public async Task GetStockPrices_MaxResultsLimitsRows()
    {
        EquityIssuer stock = AaplStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        var prices = Enumerable
            .Range(1, 5)
            .Select(i => PriceFor(stock, new DateOnly(2026, 4, i), close: 100m + i));
        DbContext.Set<EquityDailyStockPrice>().AddRange(prices);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices("AAPL", startDate: "2026-04-01", endDate: "2026-04-30", maxResults: 2);

        // Newest 2 retained, then re-ordered ascending → 4 and 5.
        result.Should().Contain("2026-04-04");
        result.Should().Contain("2026-04-05");
        result.Should().NotContain("2026-04-03");
    }

    [Fact]
    public async Task GetStockPrices_TrimsAndUppercasesTicker()
    {
        DbContext.Set<EquityIssuer>().Add(AaplStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetStockPrices("  aapl  ");

        result.Should().NotContain("not found");
    }

    // ── GetLatestClosingPrices ──────────────────────────────────────────────────

    [Fact]
    public async Task GetLatestClosingPrices_OverMaxTickers_ReadsTheFirst25AndSaysSo()
    {
        // GetLatestClosingPrices runs one DB lookup per ticker — without an upper bound an agent
        // could trigger amplification by passing a long ticker list. The cap still bounds the
        // lookups at 25, but the batch is answered for those instead of refused outright.
        var tickers = string.Join(",", Enumerable.Range(1, 26).Select(i => $"T{i:D3}"));

        var result = await Sut().GetLatestClosingPrices(tickers);

        result.Should().Contain("| T025 | — | Not found |");
        result.Should().NotContain("T026");
        result
            .Should()
            .Contain("only the first 25 tickers were read; ask for the other 1 in another call");
    }

    [Fact]
    public async Task GetLatestClosingPrices_OneUnreadableSymbol_StillAnswersTheRest()
    {
        EquityIssuer aapl = AaplStock();
        DbContext.Set<EquityIssuer>().Add(aapl);
        DbContext
            .Set<EquityDailyStockPrice>()
            .Add(PriceFor(aapl, new DateOnly(2026, 4, 5), close: 175.50m, volume: 50_000_000));
        await DbContext.SaveChangesAsync();

        // A blank member (a stray comma) is skipped, not treated as a symbol.
        var result = await Sut().GetLatestClosingPrices(["AAPL", "", "^GSPC"]);

        result.Should().Contain("| AAPL | 2026-04-05 | 175.50 |");
        result.Should().Contain("| ^GSPC | — | Invalid ticker |");
        result.Should().Contain("Index symbols such as ^GSPC are not listings");
    }

    [Fact]
    public async Task GetLatestClosingPrices_OnlyCommasAndWhitespace_ReturnsNoTickersMessage()
    {
        // GetLatestClosingPrices splits the comma-separated input with RemoveEmptyEntries
        // and TrimEntries, so a string of bare separators (",, , ,") collapses to
        // an empty list. The guard that catches this returns "No tickers provided."
        // — without it, the next branch would try to enforce the 25-ticker cap on
        // an empty list (passes silently) and then emit a header-only Markdown
        // table back to the MCP client, masking the input bug.
        var result = await Sut().GetLatestClosingPrices(",, , ,");

        result.Should().Be("No tickers provided.");
    }

    [Theory]
    [InlineData("ſPY")]
    [InlineData("AAPL/../../x")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ1234567")]
    public async Task GetLatestClosingPrices_InvalidBatchFailsBeforeRepositoryAccess(string tickers)
    {
        var sut = new StockPriceTools(
            new EquityDailyStockPriceRepository(null),
            new EquityIssuerRepository(null),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(null),
            new Equibles.Errors.BusinessLogic.ErrorManager(null),
            NullLogger<StockPriceTools>()
        );

        var result = await sut.GetLatestClosingPrices(tickers);

        result.Should().Contain("Invalid ticker");
    }

    [Fact]
    public async Task GetLatestClosingPrices_KnownTickers_ReturnsLatestRow()
    {
        EquityIssuer aapl = AaplStock();
        EquityIssuer msft = MsftStock();
        DbContext.Set<EquityIssuer>().AddRange(aapl, msft);
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(aapl, new DateOnly(2026, 4, 1), close: 100m),
                // Latest AAPL price — should win.
                PriceFor(aapl, new DateOnly(2026, 4, 5), close: 175.50m, volume: 50_000_000),
                PriceFor(msft, new DateOnly(2026, 4, 5), close: 425.75m, volume: 22_000_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL,MSFT");

        // The older 100.00 close must never surface as a ROW price — it legitimately appears
        // as AAPL's 52-week low. The full-row pins keep the two placements apart, and the
        // date-scoped negative proves the older bar never becomes its own row.
        result
            .Should()
            .Contain(
                "| AAPL | 2026-04-05 | 175.50 | — | — | 50,000,000 | 175.50\\* | 100.00\\* | 0.00% | +75.50% |"
            );
        result
            .Should()
            .Contain(
                "| MSFT | 2026-04-05 | 425.75 | — | — | 22,000,000 | 425.75\\* | 425.75\\* | 0.00% | 0.00% |"
            );
        result.Should().NotContain("| AAPL | 2026-04-01");
    }

    [Fact]
    public async Task GetLatestClosingPrices_ExcludesZeroVolumeCarryForwardFromLatestAndRange()
    {
        EquityIssuer stock = AaplStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, new DateOnly(2026, 4, 1), close: 175.50m),
                PriceFor(stock, new DateOnly(2026, 4, 2), close: 999.00m, volume: 0)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL");

        result.Should().Contain("| AAPL | 2026-04-01 | 175.50 |");
        result.Should().NotContain("999.00");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AAPL")]
    public async Task GetLatestClosingPrices_PrimarySplitInsideYear_UsesOnlyPostSplitCloses(
        string priceSeriesTicker
    )
    {
        EquityIssuer stock = AaplStock();
        var splitDate = new DateOnly(2026, 8, 4);
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    PriceSeriesTicker = priceSeriesTicker,
                    EffectiveDate = splitDate,
                    Numerator = 1m,
                    Denominator = 5m,
                    Source = StockSplitSource.ChartFeed,
                }
            );
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, splitDate.AddDays(-1), close: 120m),
                PriceFor(stock, splitDate, close: 20m),
                PriceFor(stock, new DateOnly(2026, 8, 10), close: 25m)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL");

        result.Should().Contain("| 25.00\\* | 20.00\\* |");
        result.Should().NotContain("| 120.00\\*");
        result.Should().Contain("latest recorded split");
        result.Should().Contain("compare only the post-split interval");
    }

    // SOXX read at its 52-week high after a split although its restated bars put it 27% below:
    // a split the split history confirms restated no longer shortens the range. A 3-for-2 is
    // stamped without the boundary check, so it still does until its closes are judged.
    [Theory]
    [InlineData(1, 5, false, "| 30.00 | 20.00 |", false)]
    [InlineData(3, 2, false, "| 25.00\\* | 20.00\\* |", true)]
    [InlineData(3, 2, true, "| 30.00 | 20.00 |", false)]
    public async Task GetLatestClosingPrices_SplitStampedRestatedForTheListing_CrossesAMaterialRatioOrJudgedCloses(
        int numerator,
        int denominator,
        bool judgedContinuous,
        string rangeCells,
        bool splitLimited
    )
    {
        EquityIssuer stock = AaplStock();
        var splitDate = new DateOnly(2026, 8, 4);
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.Listing.Id,
                    PriceSeriesTicker = "AAPL",
                    EffectiveDate = splitDate,
                    Numerator = numerator,
                    Denominator = denominator,
                    Source = StockSplitSource.ChartFeed,
                    PriceAdjustmentAppliedTime = new DateTime(
                        2026,
                        8,
                        6,
                        0,
                        0,
                        0,
                        DateTimeKind.Utc
                    ),
                    PriceHistoryEvidence = judgedContinuous
                        ? StockSplitPriceHistoryEvidence.Continuous
                        : null,
                    PriceHistoryEvidenceFrom = judgedContinuous ? new DateOnly(2025, 8, 1) : null,
                    PriceHistoryEvidenceTo = judgedContinuous ? new DateOnly(2026, 8, 7) : null,
                    PriceHistoryEvidenceTime = judgedContinuous
                        ? new DateTime(2026, 8, 8, 0, 0, 0, DateTimeKind.Utc)
                        : null,
                }
            );
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, new DateOnly(2025, 8, 12), close: 22m),
                PriceFor(stock, splitDate.AddDays(-1), close: 30m),
                PriceFor(stock, splitDate, close: 20m),
                PriceFor(stock, new DateOnly(2026, 8, 10), close: 25m)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL");

        result.Should().Contain(rangeCells);
        result.Contains("latest recorded split").Should().Be(splitLimited);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AAPL")]
    public async Task GetLatestClosingPrices_LatestBarOnSplitDate_OmitsCrossBoundaryDayChange(
        string priceSeriesTicker
    )
    {
        EquityIssuer stock = AaplStock();
        var splitDate = new DateOnly(2026, 8, 4);
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    PriceSeriesTicker = priceSeriesTicker,
                    EffectiveDate = splitDate,
                    Numerator = 1m,
                    Denominator = 5m,
                    Source = StockSplitSource.ChartFeed,
                }
            );
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                PriceFor(stock, new DateOnly(2026, 8, 3), close: 100m),
                PriceFor(stock, splitDate, close: 20m)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL");

        result.Should().Contain("| AAPL | 2026-08-04 | 20.00 | — | — |");
        result.Should().Contain("previous session falls before a recorded split");
    }

    [Fact]
    public async Task GetLatestClosingPrices_UnknownTickerInList_RendersNotFoundRow()
    {
        EquityIssuer aapl = AaplStock();
        DbContext.Set<EquityIssuer>().Add(aapl);
        DbContext.Set<EquityDailyStockPrice>().Add(PriceFor(aapl, new DateOnly(2026, 4, 1)));
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL,ZZZZ");

        result.Should().Contain("| ZZZZ | — | Not found | — |");
    }

    [Fact]
    public async Task GetLatestClosingPrices_StockWithoutPrices_RendersNoDataRow()
    {
        DbContext.Set<EquityIssuer>().Add(AaplStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL");

        result.Should().Contain("| AAPL | — | No data | — |");
    }

    [Fact]
    public async Task GetLatestClosingPrices_DeduplicatesTickers()
    {
        EquityIssuer aapl = AaplStock();
        DbContext.Set<EquityIssuer>().Add(aapl);
        DbContext
            .Set<EquityDailyStockPrice>()
            .Add(PriceFor(aapl, new DateOnly(2026, 4, 5), close: 175.50m));
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("AAPL,aapl,AAPL");

        // Exactly one AAPL data row — not three duplicates. Counting rows, not the "175.50"
        // substring, because the close legitimately repeats as the 52-week high/low of a
        // single-bar series.
        var rows = result.Split('\n').Count(line => line.StartsWith("| AAPL |"));
        rows.Should().Be(1);
    }

    [Fact]
    public async Task GetStockPrices_DefaultWindowWithFullTradingYear_ReturnsEveryRow()
    {
        // A year holds ~251 trading sessions, so the old default maxResults of 250 silently
        // dropped the oldest day(s) of the tool's own default 1-year window. The default cap
        // must cover a full trading year: seed 251 rows inside the window and expect all back.
        EquityIssuer aapl = AaplStock();
        DbContext.Set<EquityIssuer>().Add(aapl);
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        var seeded = 0;
        while (seeded < 251)
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                DbContext.Set<EquityDailyStockPrice>().Add(PriceFor(aapl, date));
                seeded++;
            }
            date = date.AddDays(-1);
        }
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetStockPrices("AAPL");

        var rows = result.Split('\n').Count(line => line.StartsWith("| 2"));
        rows.Should().Be(251, "the default cap must not truncate the default 1-year window");
        result.Should().NotContain("Showing the");
    }

    [Fact]
    public async Task GetLatestClosingPrices_SplitsCommaPackedElementsAndAcceptsCallerVenueSpellings()
    {
        var aapl = AaplStock();
        DbContext.Add(aapl);
        DbContext.Add(PriceFor(aapl, new DateOnly(2026, 4, 1), close: 210.00m));
        SeedVenue("SAP", "XETR", "DE", "SAP SE", "EUR", (new DateOnly(2026, 4, 1), 195.20m));
        SeedVenue(
            "CARL-B",
            "XCSE",
            "DK",
            "Carlsberg B",
            "DKK",
            (new DateOnly(2026, 4, 1), 850.00m)
        );
        SeedVenue("TOU", "XTSE", "CA", "Tourmaline Oil", "CAD", (new DateOnly(2026, 4, 1), 65.10m));
        await DbContext.SaveChangesAsync();

        var latest = await Sut()
            .GetLatestClosingPrices(["AAPL,XETRA:SAP", "XCSE:CARL B", "XTSE:TOU.TO"]);

        latest.Should().Contain("| AAPL | 2026-04-01 | 210.00 |");
        latest.Should().Contain("| XETR:SAP | 2026-04-01 | 195.20 |");
        latest.Should().Contain("| XCSE:CARL-B | 2026-04-01 | 850.00 |");
        latest.Should().Contain("| XTSE:TOU | 2026-04-01 | 65.10 |");
    }

    [Fact]
    public async Task GetLatestClosingPricesAndGetStockPrices_MarkEmptyAndMissOutcomes()
    {
        DbContext.Add(AaplStock());
        await DbContext.SaveChangesAsync();

        var noData = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var latestNoData = await Sut().GetLatestClosingPrices(["AAPL"]);
        latestNoData.Should().Contain("| AAPL | — | No data |");
        noData.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "AAPL"));

        var invalid = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var invalidBatch = await Sut().GetLatestClosingPrices(["^GSPC"]);
        invalidBatch.Should().Contain("Invalid ticker '^GSPC'");
        invalid.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.InvalidInput, "^GSPC"));

        var stockMiss = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var miss = await Sut().GetStockPrices("ZZZZ");
        miss.Should().Contain("not found");
        stockMiss
            .Read()
            .Should()
            .Be((Equibles.Core.Contracts.AnswerOutcome.UnknownIdentifier, "ZZZZ"));
    }
}
