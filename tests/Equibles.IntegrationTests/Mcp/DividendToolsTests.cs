using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Mcp.Tools;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class DividendToolsTests : ParadeDbMcpTestBase
{
    public DividendToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private DividendTools Sut() =>
        new(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<DividendTools>()
        );

    private async Task<EquityIssuer> SeedStock(
        string ticker = "AAPL",
        string name = "Apple Inc.",
        params string[] secondaryTickers
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: Random.Shared.NextInt64(1_000_000_000L, 9_999_999_999L).ToString(),
            SecondaryTickers: secondaryTickers.ToList()
        );
        foreach (var listing in stock.Securities.SelectMany(security => security.Listings))
            listing.TradingCurrency = "USD";
        DbContext.Add(stock);
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private async Task SeedDividend(
        EquityIssuer stock,
        DateOnly exDate,
        decimal amount,
        CashDividendSource source = CashDividendSource.ChartFeed,
        string listedTicker = null
    )
    {
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = stock.Id,
                EquityListingId = stock
                    .Securities.SelectMany(security => security.Listings)
                    .Single(listing =>
                        listing.Ticker == (listedTicker ?? stock.Presentation.Listing.Ticker)
                    )
                    .Id,
                Currency = "USD",
                ExDate = exDate,
                AmountPerShare = amount,
                Source = source,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetDividendHistory_ReturnsNewestFirstWithoutProvenance()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m, CashDividendSource.External);

        var result = await Sut().GetDividendHistory("AAPL");

        result
            .Should()
            .Contain("Cash dividends for Apple Inc. (AAPL) by ex-dividend date, newest first:");
        result.IndexOf("2025-05-12").Should().BeLessThan(result.IndexOf("2025-02-10"));
        result.Should().Contain("2025-05-12 | $0.26");
        result.Should().NotContain("External");
        result.Should().NotContain("| Source");
    }

    [Fact]
    public async Task GetDividendHistory_FiltersByExDateAndPagesWithOffset()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);
        await SeedDividend(stock, new DateOnly(2025, 8, 11), 0.27m);

        var filtered = await Sut()
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2025, 5, 1),
                endDate: new DateTime(2025, 8, 1)
            );
        var secondPage = await Sut().GetDividendHistory("AAPL", maxResults: 1, offset: 1);

        filtered.Should().Contain("2025-05-12");
        filtered.Should().NotContain("2025-02-10");
        filtered.Should().NotContain("2025-08-11");
        secondPage.Should().Contain("2025-05-12");
        secondPage.Should().Contain("pass offset=2 to continue");
    }

    [Fact]
    public async Task GetDividendHistory_SecondaryShareClass_ReadsOnlyItsOwnListing()
    {
        var stock = await SeedStock("BRK-B", "Berkshire Hathaway Inc.", "BRK-A");
        await SeedDividend(stock, new DateOnly(2025, 2, 10), 0.25m);

        var outcome = Equibles.Core.Contracts.AnswerOutcome.Begin();
        var withoutOwnPayments = await Sut().GetDividendHistory("BRK.A");
        // A listed line with no dividend rows is the host's gap, named by the listing asked for.
        outcome.Read().Should().Be((Equibles.Core.Contracts.AnswerOutcome.NoData, "BRK-A"));
        await SeedDividend(stock, new DateOnly(2025, 3, 10), 375m, listedTicker: "BRK-A");
        var ownPayments = await Sut().GetDividendHistory("BRK.A");
        var primary = await Sut().GetDividendHistory("BRK-B");

        withoutOwnPayments.Should().Contain("No cash-dividend records are stored for BRK-A.");
        ownPayments.Should().Contain("Cash dividends for BRK-A by ex-dividend date, newest first:");
        ownPayments.Should().Contain("2025-03-10 | $375");
        ownPayments.Should().NotContain("2025-02-10");
        primary.Should().Contain("2025-02-10 | $0.25");
        primary.Should().NotContain("2025-03-10");
    }

    [Fact]
    public async Task GetDividendHistory_SecondaryEtfSeries_ReadsItsOwnListingWithoutTheTrustName()
    {
        var trust = await SeedStock("FNDA", "Schwab Strategic Trust", "SCHD");
        await SeedDividend(trust, new DateOnly(2026, 9, 24), 0.22m);
        await SeedDividend(trust, new DateOnly(2026, 9, 24), 0.26m, listedTicker: "SCHD");

        var result = await Sut().GetDividendHistory("SCHD");

        result.Should().Contain("Cash dividends for SCHD by ex-dividend date, newest first:");
        result.Should().Contain("2026-09-24 | $0.26");
        result.Should().NotContain("$0.22");
        result.Should().NotContain("Schwab Strategic Trust");
    }

    [Fact]
    public async Task GetDividendHistory_InvertedDateRange_ReturnsCorrectiveError()
    {
        var result = await Sut()
            .GetDividendHistory(
                "AAPL",
                startDate: new DateTime(2025, 8, 1),
                endDate: new DateTime(2025, 5, 1)
            );

        result.Should().Contain("startDate 2025-08-01 is after endDate 2025-05-01");
    }

    [Fact]
    public async Task GetDividendHistory_UnderNonGregorianCulture_RendersIsoDate()
    {
        EquityIssuer stock = await SeedStock();
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);

        var previous = CultureInfo.CurrentCulture;
        string result;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            result = await Sut().GetDividendHistory("AAPL");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        result.Should().Contain("2025-05-12 | $0.26");
    }

    [Fact]
    public async Task GetDividendHistory_EscapesCompanyNameInHeading()
    {
        EquityIssuer stock = await SeedStock(name: "Pipe | Corp\\Line\nTwo");
        await SeedDividend(stock, new DateOnly(2025, 5, 12), 0.26m);

        var result = await Sut().GetDividendHistory("AAPL");

        result.Should().Contain(@"Pipe \| Corp\\Line Two (AAPL)");
        result.Should().NotContain("Corp\\Line\nTwo");
    }

    // A listing outside the US keeps its trading currency, and its bare ticker still means the US listing.
    [Fact]
    public async Task GetDividendHistory_VenueSymbol_ReadsThatListingInItsCurrency()
    {
        await SeedStock("MC", "US Namesake Corp");
        EquityIssuer lvmh = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MC",
            Name: "LVMH",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        lvmh.Presentation.Listing.IdentitySourceUrl = "https://example.test/amf-register";
        DbContext.Add(lvmh);
        DbContext.Add(
            new CashDividend
            {
                EquityIssuerId = lvmh.Id,
                EquityListingId = lvmh.Presentation.Listing.Id,
                Currency = "EUR",
                ExDate = new DateOnly(2025, 4, 24),
                AmountPerShare = 7.5m,
                Source = CashDividendSource.ChartFeed,
            }
        );
        await DbContext.SaveChangesAsync();

        var venue = await Sut().GetDividendHistory("XPAR:MC");
        venue.Should().Contain("LVMH (XPAR:MC)").And.Contain("7.50 EUR");

        (await Sut().GetDividendHistory("MC.PA")).Should().Contain("LVMH (XPAR:MC)");
        (await Sut().GetDividendHistory("MC")).Should().NotContain("LVMH");
    }

    // A bare ticker only a listing abroad uses names that MIC:TICKER spelling to retry with.
    [Fact]
    public async Task GetDividendHistory_BareTickerListedOnlyAbroad_NamesItsMicTickerSpelling()
    {
        EquityIssuer bcp = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BCP",
            Name: "Banco Comercial Portugues",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        bcp.Presentation.Listing.IdentitySourceUrl = "https://example.test/cmvm-register";
        DbContext.Add(bcp);
        await DbContext.SaveChangesAsync();

        (await Sut().GetDividendHistory("BCP"))
            .Should()
            .StartWith("Stock 'BCP' not found.")
            .And.Contain("listed as XLIS:BCP");

        // Two current US claimants make the ticker ambiguous, not missing, so no venue is offered for it.
        DbContext.AddRange(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "BCP",
                Name: "First US Claimant",
                Cik: "0000000101",
                MarketIdentifierCode: "XNYS"
            ),
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "BCP",
                Name: "Second US Claimant",
                Cik: "0000000102",
                MarketIdentifierCode: "XNAS"
            )
        );
        await DbContext.SaveChangesAsync();

        (await Sut().GetDividendHistory("BCP")).Should().Be("Stock 'BCP' not found.");
    }
}
