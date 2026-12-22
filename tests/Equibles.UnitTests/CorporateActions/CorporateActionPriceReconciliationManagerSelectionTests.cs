using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.UnitTests.CorporateActions;

/// <summary>
/// Pins the distinct, capped exact-series selection for pending splits and cash dividends.
/// </summary>
public class CorporateActionPriceReconciliationManagerSelectionTests
{
    private static readonly DateOnly SettledBefore = new(2026, 8, 10);

    private static CorporateActionPriceReconciliationManager NewManager(
        EquiblesFinancialDbContext db
    ) =>
        new(
            new StockSplitRepository(db),
            new CashDividendRepository(db),
            new EquityIssuerRepository(db),
            new CorporateActionPriceReconciliationCursorRepository(db)
        );

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(warning => warning.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var context = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        context.Database.EnsureCreated();
        return context;
    }

    private static EquityIssuer Stock(
        Guid id,
        string ticker = "AAPL",
        List<string> secondaryTickers = null
    ) =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: id,
            Ticker: ticker,
            SecondaryTickers: secondaryTickers ?? []
        );

    private static StockSplit PendingSplit(
        Guid stockId,
        DateOnly effectiveDate,
        string listedTicker = "AAPL"
    ) =>
        new()
        {
            EquityIssuerId = stockId,
            PriceSeriesTicker = listedTicker,
            EffectiveDate = effectiveDate,
            Numerator = 2m,
            Denominator = 1m,
            Source = StockSplitSource.ChartFeed,
        };

    private static CashDividend PendingDividend(
        Guid stockId,
        DateOnly exDate,
        decimal amount = 0.25m
    ) =>
        new()
        {
            EquityIssuerId = stockId,
            ExDate = exDate,
            AmountPerShare = amount,
            Currency = "USD",
            Source = CashDividendSource.ChartFeed,
        };

    // These fixtures explicitly represent known primary payments and named split observations.
    private static async Task SaveFixture(EquiblesFinancialDbContext db)
    {
        foreach (
            var entry in db
                .ChangeTracker.Entries<CashDividend>()
                .Where(entry => entry.State == EntityState.Added)
        )
        {
            var issuer = db.Set<EquityIssuer>()
                .Local.Single(stock => stock.Id == entry.Entity.EquityIssuerId);
            entry.Entity.Listing = issuer.Presentation.Listing;
            entry.Entity.EquityListingId = issuer.Presentation.EquityListingId;
            entry.Entity.Listing.TradingCurrency = "USD";
        }
        foreach (
            var entry in db
                .ChangeTracker.Entries<StockSplit>()
                .Where(entry =>
                    entry.State == EntityState.Added && entry.Entity.PriceSeriesTicker != null
                )
        )
        {
            var issuer = db.Set<EquityIssuer>()
                .Local.Single(stock => stock.Id == entry.Entity.EquityIssuerId);
            entry.Entity.Listing = issuer
                .Securities.SelectMany(security => security.Listings)
                .Single(listing => listing.Ticker == entry.Entity.PriceSeriesTicker);
            entry.Entity.EquityListingId = entry.Entity.Listing.Id;
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task SelectPendingSeries_SplitAndDividendForPrimary_CollapseToOneSeries()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        db.AddRange(
            PendingSplit(stockId, new DateOnly(2021, 1, 4)),
            PendingSplit(stockId, new DateOnly(2024, 6, 10)),
            PendingDividend(stockId, new DateOnly(2024, 2, 9)),
            PendingDividend(stockId, new DateOnly(2024, 5, 9))
        );
        await SaveFixture(db);

        var selection = await NewManager(db).SelectPendingSeries(50, SettledBefore);

        var selected = selection.Series.Should().ContainSingle().Which;
        selected.ListedTicker.Should().Be("AAPL");
        selected.Splits.Should().HaveCount(2);
        selected.Dividends.Should().HaveCount(2);
        selection.TotalPending.Should().Be(1);
        selection.Skipped.Should().Be(0);
    }

    [Fact]
    public async Task SelectPendingSeries_CapsDistinctSeriesAndReportsRemainder()
    {
        await using var db = NewDb();
        for (var index = 0; index < 5; index++)
        {
            var stockId = Guid.NewGuid();
            db.Add(Stock(stockId, $"T{index}"));
            db.Add(PendingDividend(stockId, new DateOnly(2024, 1, 1)));
        }
        await SaveFixture(db);

        var selection = await NewManager(db).SelectPendingSeries(2, SettledBefore);

        selection.Series.Should().HaveCount(2);
        selection.TotalPending.Should().Be(5);
        selection.Skipped.Should().Be(3);
    }

    [Fact]
    public async Task SelectPendingSeries_CappedFailuresRotateInsteadOfStarvingLaterSeries()
    {
        await using var db = NewDb();
        for (var index = 0; index < 3; index++)
        {
            var stockId = Guid.NewGuid();
            db.Add(Stock(stockId, $"T{index}"));
            db.Add(PendingDividend(stockId, new DateOnly(2024, 1, 1)));
        }
        await SaveFixture(db);

        var manager = NewManager(db);
        var first = (await manager.SelectPendingSeries(1, SettledBefore)).Series.Single();
        var second = (await manager.SelectPendingSeries(1, SettledBefore)).Series.Single();
        var third = (await manager.SelectPendingSeries(1, SettledBefore)).Series.Single();
        var wrapped = (await manager.SelectPendingSeries(1, SettledBefore)).Series.Single();

        new[] { first.EquityIssuerId, second.EquityIssuerId, third.EquityIssuerId }
            .Should()
            .OnlyHaveUniqueItems();
        wrapped.EquityIssuerId.Should().Be(first.EquityIssuerId);
    }

    // Nothing is stamped here, so each split is one the provider keeps refusing.
    [Fact]
    public async Task SelectPendingSeries_NewSplits_GoFirstOnceADayInHalfThePlaces()
    {
        await using var db = NewDb();
        var labels = await Queue(db, "DDDDDDDDSSS");
        var manager = NewManager(db);
        var nextDay = SettledBefore.AddDays(1);

        (await Select(SettledBefore)).Should().Be("S9 S10 D1 D2");
        (await Select(SettledBefore)).Should().Be("S11 D3 D4 D5");
        (await Select(SettledBefore)).Should().Be("D6 D7 D8 S9");
        (await Select(nextDay)).Should().Be("S9 S10 S11 D1");
        // A cycle that began before midnight asks for its own day again and leaves the new round where it is.
        (await Select(SettledBefore))
            .Should()
            .Be("D2 D3 D4 D5");
        (await Select(nextDay)).Should().Be("S11 D6 D7 D8");

        async Task<string> Select(DateOnly settledBefore)
        {
            var selection = await manager.SelectPendingSeries(4, settledBefore);
            selection.Skipped.Should().Be(labels.Count - 4);
            return Labels(selection, labels);
        }
    }

    [Theory]
    [InlineData(5, "DDS", "S3 D1 D2")]
    [InlineData(3, "DDSS", "S3 D1 D2")]
    [InlineData(2, "DDSS", "S3 D1")]
    [InlineData(1, "DDSS", "D1")]
    [InlineData(0, "DDSS", "D1 D2 S3 S4")]
    [InlineData(2, "DDDO", "D1 D2")]
    public async Task SelectPendingSeries_NewSplits_LeaveTheFairOrderItsPlaces(
        int maxPerCycle,
        string queue,
        string selected
    )
    {
        await using var db = NewDb();
        var labels = await Queue(db, queue);

        var selection = await NewManager(db).SelectPendingSeries(maxPerCycle, SettledBefore);

        Labels(selection, labels).Should().Be(selected);
        db.Set<CorporateActionPriceReconciliationCursor>()
            .Any(row => row.Name == CorporateActionPriceReconciliationCursor.NewSplitsName)
            .Should()
            .Be(selected.StartsWith('S'));
    }

    // One stock per letter, in the queue's order: D waits for a dividend, S for a split still new a day later, O for one
    // captured today that took effect a day too long ago to be new.
    private static async Task<Dictionary<Guid, string>> Queue(
        EquiblesFinancialDbContext db,
        string letters
    )
    {
        var stocks = letters
            .Select((_, index) => Stock(Guid.NewGuid(), $"T{index}"))
            .OrderBy(stock => stock.Presentation.Listing.Id)
            .ToList();
        db.AddRange(stocks);
        foreach (var (letter, stock) in letters.Zip(stocks))
        {
            object action = letter switch
            {
                'D' => PendingDividend(stock.Id, new DateOnly(2024, 1, 1)),
                _ => PendingSplit(
                    stock.Id,
                    SettledBefore.AddDays(letter == 'S' ? -13 : -15),
                    stock.Presentation.Listing.Ticker
                ),
            };
            db.Add(action);
        }
        await SaveFixture(db);
        return stocks
            .Select((stock, index) => (stock.Id, Label: $"{letters[index]}{index + 1}"))
            .ToDictionary(row => row.Id, row => row.Label);
    }

    private static string Labels(
        PendingPriceReconciliationSelection selection,
        Dictionary<Guid, string> labels
    ) => string.Join(' ', selection.Series.Select(series => labels[series.EquityIssuerId]));

    [Fact]
    public async Task SelectPendingSeries_FutureActionsRemainPendingThroughEffectiveDate()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var effectiveDate = new DateOnly(2026, 8, 12);
        db.Add(Stock(stockId));
        db.AddRange(PendingSplit(stockId, effectiveDate), PendingDividend(stockId, effectiveDate));
        await SaveFixture(db);

        var manager = NewManager(db);

        (await manager.SelectPendingSeries(50, effectiveDate)).Series.Should().BeEmpty();
        var eligible = await manager.SelectPendingSeries(50, effectiveDate.AddDays(1));

        var series = eligible.Series.Should().ContainSingle().Which;
        series.Splits.Should().ContainSingle();
        series.Dividends.Should().ContainSingle();
    }

    [Fact]
    public async Task SelectPendingSeries_ServedMarkets_LeaveAnotherMarketsActionsUnselected()
    {
        await using var db = NewDb();
        var (us, paris, saoPaulo) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        db.AddRange(
            Stock(us),
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: paris,
                Ticker: "MC",
                MarketCountryCode: "FR",
                MarketIdentifierCode: "XPAR"
            ),
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: saoPaulo,
                Ticker: "PETR4",
                MarketCountryCode: "BR",
                MarketIdentifierCode: "BVMF"
            )
        );
        db.AddRange(
            PendingDividend(us, new DateOnly(2024, 1, 1)),
            PendingDividend(paris, new DateOnly(2024, 1, 1)),
            PendingDividend(saoPaulo, new DateOnly(2024, 1, 1)),
            PendingSplit(saoPaulo, new DateOnly(2024, 2, 1), "PETR4")
        );
        await SaveFixture(db);

        var manager = NewManager(db);
        var selection = await manager.SelectPendingSeries(
            50,
            SettledBefore,
            DateOnly.MinValue,
            new PriceReconciliationMarkets(["US"], ["XPAR"])
        );

        selection
            .Series.Select(series => series.EquityIssuerId)
            .Should()
            .BeEquivalentTo([us, paris]);
        selection.TotalPending.Should().Be(2);
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .Contain(series => series.EquityIssuerId == saoPaulo);
    }

    [Fact]
    public async Task SelectPendingSeries_DividendsOnOrBeforeHistoryFloor_AreNotSelected()
    {
        await using var db = NewDb();
        var (early, current) = (Guid.NewGuid(), Guid.NewGuid());
        var floor = new DateOnly(2020, 1, 1);
        db.AddRange(Stock(early, "OLD"), Stock(current, "NEW"));
        db.AddRange(
            PendingDividend(early, new DateOnly(2014, 7, 3)),
            PendingDividend(early, floor),
            PendingDividend(current, floor.AddDays(1))
        );
        await SaveFixture(db);

        var manager = NewManager(db);
        var selection = await manager.SelectPendingSeries(50, SettledBefore, floor);

        selection.Series.Should().ContainSingle().Which.EquityIssuerId.Should().Be(current);
        selection.TotalPending.Should().Be(1);
        (await manager.SelectPendingSeries(50, SettledBefore, floor.AddYears(-10)))
            .Series.Single(series => series.EquityIssuerId == early)
            .Dividends.Should()
            .HaveCount(2);
    }

    [Fact]
    public async Task SelectPendingSeries_SplitBeforeHistoryFloor_StillQueuesItsSeries()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var floor = new DateOnly(2020, 1, 1);
        db.Add(Stock(stockId));
        db.AddRange(
            PendingSplit(stockId, new DateOnly(2016, 5, 2)),
            PendingDividend(stockId, new DateOnly(2015, 8, 6))
        );
        await SaveFixture(db);

        var series = (await NewManager(db).SelectPendingSeries(50, SettledBefore, floor))
            .Series.Should()
            .ContainSingle()
            .Which;

        series.Splits.Should().ContainSingle();
        series.Dividends.Should().BeEmpty();
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public async Task SelectPendingSeries_PrematurelyStampedSplit_RequeuesAfterEffectiveDate(
        int appliedDay
    )
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var effectiveDate = new DateOnly(2026, 8, 12);
        db.Add(Stock(stockId));
        var split = PendingSplit(stockId, effectiveDate);
        split.PriceAdjustmentAppliedTime = new DateTime(
            2026,
            8,
            appliedDay,
            12,
            0,
            0,
            DateTimeKind.Utc
        );
        db.Add(split);
        await SaveFixture(db);

        var manager = NewManager(db);

        (await manager.SelectPendingSeries(50, effectiveDate)).Series.Should().BeEmpty();
        var selected = (await manager.SelectPendingSeries(50, effectiveDate.AddDays(1)))
            .Series.Should()
            .ContainSingle()
            .Which;

        var correctedAppliedTime = new DateTime(2026, 8, 13, 12, 0, 0, DateTimeKind.Utc);
        (await manager.StampApplied(selected, correctedAppliedTime)).Should().Be(1);
        split.PriceAdjustmentAppliedTime.Should().Be(correctedAppliedTime);
        (await manager.SelectPendingSeries(50, effectiveDate.AddDays(1))).Series.Should().BeEmpty();
    }

    [Fact]
    public void SplitPendingPredicate_TranslatesForNpgsql()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .EnableServiceProviderCaching(false)
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );

        var sql = new StockSplitRepository(db).GetPendingPriceAdjustment().ToQueryString();

        sql.Should().Contain("AT TIME ZONE 'UTC' AS date");
        sql.Should().Contain("\"EffectiveDate\"");
    }

    [Fact]
    public async Task SelectPendingSeries_IgnoresActionsWhoseAppliedSnapshotStillMatches()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        var split = PendingSplit(stockId, new DateOnly(2024, 6, 10));
        split.PriceAdjustmentAppliedTime = DateTime.UtcNow;
        var dividend = PendingDividend(stockId, new DateOnly(2024, 5, 9));
        dividend.PriceAdjustmentAppliedAmountPerShare = dividend.AmountPerShare;
        dividend.PriceAdjustmentAppliedTime = DateTime.UtcNow;
        db.AddRange(split, dividend);
        await SaveFixture(db);

        var selection = await NewManager(db).SelectPendingSeries(50, SettledBefore);

        selection.Series.Should().BeEmpty();
        selection.TotalPending.Should().Be(0);
    }

    [Fact]
    public async Task SelectPendingSeries_KeepsSplitSeriesIndependentAndTargetsDividendAtPrimary()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId, "GOOGL", ["GOOG"]));
        db.AddRange(
            PendingSplit(stockId, new DateOnly(2024, 1, 1), "GOOGL"),
            PendingSplit(stockId, new DateOnly(2024, 2, 1), "GOOG"),
            PendingSplit(stockId, new DateOnly(2024, 3, 1), listedTicker: null),
            PendingDividend(stockId, new DateOnly(2024, 4, 1))
        );
        await SaveFixture(db);

        var selection = await NewManager(db).SelectPendingSeries(50, SettledBefore);

        selection
            .Series.Select(series => series.ListedTicker)
            .Should()
            .BeEquivalentTo("GOOG", "GOOGL");
        selection
            .Series.Single(series => series.ListedTicker == "GOOG")
            .Dividends.Should()
            .BeEmpty();
        selection
            .Series.Single(series => series.ListedTicker == "GOOGL")
            .Dividends.Should()
            .ContainSingle();
    }

    [Fact]
    public async Task SelectPendingSeries_RetiringWorkerRestatesAmount_SelectsDividendAgain()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        var dividend = PendingDividend(stockId, new DateOnly(2024, 5, 9), 0.26m);
        dividend.PriceAdjustmentAppliedAmountPerShare = 0.24m;
        dividend.PriceAdjustmentAppliedTime = DateTime.UtcNow;
        db.Add(dividend);
        await SaveFixture(db);

        var selection = await NewManager(db).SelectPendingSeries(50, SettledBefore);

        selection
            .Series.Should()
            .ContainSingle()
            .Which.Dividends.Should()
            .ContainSingle(snapshot => snapshot.AmountPerShare == 0.26m);
    }
}
