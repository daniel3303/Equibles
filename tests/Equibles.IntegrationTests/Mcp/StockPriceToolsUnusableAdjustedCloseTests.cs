using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// A provider applies each payment it holds to the whole history before it, so one it sizes above the price turns the
// earlier adjusted closes negative and the next one turns the sessions before that positive again.
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsUnusableAdjustedCloseTests : ParadeDbMcpTestBase
{
    private const string Unavailable = "Adj Close is unavailable (—) through 2026-05-08";

    private EquityIssuer _broken;
    private EquityIssuer _sound;

    public StockPriceToolsUnusableAdjustedCloseTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private EquityDailyStockPriceRepository Prices => new(DbContext);

    private StockPriceTools Sut() =>
        new(
            Prices,
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>()
        );

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _broken = Seed(
            "BROK",
            "0000000001",
            // Positive again before the second break, at a tenth of the price it stands for.
            (new DateOnly(2026, 3, 2), 20m, 2m, 100),
            (new DateOnly(2026, 3, 3), 21m, 2.1m, 100),
            (new DateOnly(2026, 4, 8), 22m, -15m, 100),
            (new DateOnly(2026, 5, 4), 23m, -16m, 100),
            // The last bad session never traded, and nor did the ex-date after it.
            (new DateOnly(2026, 5, 8), 23m, -16m, 0),
            (new DateOnly(2026, 5, 11), 23m, 22.5m, 0),
            (new DateOnly(2026, 5, 12), 24m, 23.5m, 100),
            (new DateOnly(2026, 6, 2), 25m, 25m, 100)
        );
        _sound = Seed(
            "SOUN",
            "0000000002",
            (new DateOnly(2026, 3, 2), 20m, 19m, 100),
            (new DateOnly(2026, 6, 2), 25m, 25m, 100)
        );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task Daily_WithholdsEverySessionUpToTheLastBadOneAndKeepsTheRest()
    {
        using var capture = McpResultCapture.Begin();

        var answer = await Sut().GetStockPrices("BROK", "2026-03-01", "2026-06-30");

        answer.Should().Contain("| 2026-03-02 | 20.00 | 20.00 | 20.00 | 20.00 | — | 100 |");
        answer.Should().Contain("| 2026-05-04 | 23.00 | 23.00 | 23.00 | 23.00 | — | 100 |");
        answer.Should().Contain("| 2026-05-12 | 24.00 | 24.00 | 24.00 | 24.00 | 23.50 | 100 |");
        answer.Should().Contain("| 2026-06-02 | 25.00 | 25.00 | 25.00 | 25.00 | 25.00 | 100 |");
        answer.Should().Contain(Unavailable);
        capture
            .Get<StockPriceHistoryCapture>()
            .Bars.Select(bar => bar.AdjustedClose)
            .Should()
            .Equal(null, null, null, null, 23.5m, 25m);
    }

    // Every row the window holds is positive; only a later session shows the history is spoiled.
    [Fact]
    public async Task Daily_OldWindowThatEndsBeforeTheBadSessions_IsWithheldToo()
    {
        var answer = await Sut().GetStockPrices("BROK", "2026-03-01", "2026-03-31");

        answer.Should().Contain("| 2026-03-03 | 21.00 | 21.00 | 21.00 | 21.00 | — | 100 |");
        answer.Should().Contain(Unavailable).And.NotContain("2.10");
    }

    [Fact]
    public async Task Daily_WindowAfterTheLastBadSession_SaysNothingIsMissing()
    {
        var answer = await Sut().GetStockPrices("BROK", "2026-05-09", "2026-06-30");

        answer.Should().Contain("| 23.50 |").And.NotContain("unavailable");
    }

    [Fact]
    public async Task Daily_AnotherListing_KeepsItsAdjustedCloses()
    {
        var answer = await Sut().GetStockPrices("SOUN", "2026-03-01", "2026-06-30");

        answer.Should().Contain("| 2026-03-02 | 20.00 | 20.00 | 20.00 | 20.00 | 19.00 | 100 |");
        answer.Should().NotContain("unavailable");
    }

    // A month whose last session is sound keeps its adjusted close although it opened inside the bad stretch.
    [Fact]
    public async Task Monthly_TakesEachMonthsLastSession()
    {
        using var capture = McpResultCapture.Begin();

        var answer = await Sut()
            .GetStockPrices("BROK", "2026-03-01", "2026-06-30", interval: "monthly");

        answer.Should().Contain(Unavailable);
        capture
            .Get<StockPriceHistoryCapture>()
            .Bars.Select(bar => (bar.Close, bar.AdjustedClose))
            .Should()
            .Equal((21m, null), (22m, null), (24m, 23.5m), (25m, 25m));
    }

    [Fact]
    public async Task Indicators_CaptureWithholdsTheSameSessions()
    {
        using var capture = McpResultCapture.Begin();

        await Sut().GetTechnicalIndicators("BROK", "sma(2)", "2026-04-01", "2026-06-30");

        capture
            .Get<StockIndicatorCapture>()
            .Bars.Select(bar => bar.AdjustedClose)
            .Should()
            .Equal(null, null, 23.5m, 25m);
    }

    // The boundary is read from the rows, so a history replaced with a sound one needs nothing cleared.
    [Fact]
    public async Task ReplacedHistory_ServesItsAdjustedClosesAgain()
    {
        await Prices
            .GetByListing(ListingId(_broken))
            .Where(price => price.Date <= new DateOnly(2026, 5, 8))
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.AdjustedClose, p => p.Close - 1m));
        // The bulk write goes past the tracker, which would answer with the rows as seeded.
        DbContext.ChangeTracker.Clear();

        var answer = await Sut().GetStockPrices("BROK", "2026-03-01", "2026-03-31");

        answer.Should().Contain("| 2026-03-02 | 20.00 | 20.00 | 20.00 | 20.00 | 19.00 | 100 |");
        answer.Should().NotContain("unavailable");
    }

    [Fact]
    public async Task LoadAdjustedCloseBoundaries_AnswersABatchPerListingFromThePartialIndex()
    {
        var ids = new[] { ListingId(_broken), ListingId(_sound) };

        var boundaries = await Prices.LoadAdjustedCloseBoundaries(ids);

        boundaries.Should().ContainSingle();
        boundaries[ids[0]].UnusableThrough.Should().Be(new DateOnly(2026, 5, 8));

        // Enough sound history that reading it would cost more than the index holding only the bad rows.
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "EquityDailyStockPrice" ("Id", "EquityListingId", "Date", "Open", "High", "Low", "Close", "AdjustedClose", "Volume", "CreationTime")
            SELECT gen_random_uuid(), {0}, DATE '2000-01-01' + day, 10, 10, 10, 10, 9, 100, now()
            FROM generate_series(1, 5000) AS day;
            ANALYZE "EquityDailyStockPrice";
            """,
            ids[1]
        );
        // Single, since the context's split mode would end the text with a sentence that is no SQL.
        var sql = Prices
            .GetUnusableAdjustedCloses()
            .Where(price => price.EquityListingId == Guid.Empty)
            .AsSingleQuery()
            .Select(price => price.Date)
            .ToQueryString();
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + sql, connection);
        await using var reader = await explain.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await reader.ReadAsync())
            plan.Add(reader.GetString(0));
        string.Join('\n', plan).Should().Contain("IX_EquityDailyStockPrice_UnusableAdjustedClose");
    }

    private static Guid ListingId(EquityIssuer issuer) => issuer.Presentation.Listing.Id;

    private EquityIssuer Seed(
        string ticker,
        string cik,
        params (DateOnly Date, decimal Close, decimal AdjustedClose, long Volume)[] bars
    )
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker,
            Cik: cik
        );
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
                    AdjustedClose = bar.AdjustedClose,
                    Volume = bar.Volume,
                }
            );
        return issuer;
    }
}
