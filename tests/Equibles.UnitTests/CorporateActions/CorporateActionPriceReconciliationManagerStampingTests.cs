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
/// Pins snapshot-safe stamping for selected splits and cash dividends.
/// </summary>
public class CorporateActionPriceReconciliationManagerStampingTests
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

    private static CapturedDividend PriceSeriesDividend(DateOnly exDate, decimal amount) =>
        new()
        {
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
    public async Task RequeueAppliedSplits_ClearsOnlySelectedAppliedMarkers()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var appliedAt = new DateTime(2026, 8, 12, 0, 0, 0, DateTimeKind.Utc);
        var selected = PendingSplit(stockId, new DateOnly(2026, 8, 10));
        selected.PriceAdjustmentAppliedTime = appliedAt;
        var untouched = PendingSplit(stockId, new DateOnly(2026, 7, 10));
        untouched.PriceAdjustmentAppliedTime = appliedAt;
        db.Add(Stock(stockId));
        db.AddRange(selected, untouched);
        await SaveFixture(db);

        var count = await NewManager(db)
            .RequeueAppliedSplits([new AppliedSplitMarkerSnapshot(selected.Id, appliedAt)]);

        count.Should().Be(1);
        selected.PriceAdjustmentAppliedTime.Should().BeNull();
        untouched.PriceAdjustmentAppliedTime.Should().Be(appliedAt);
    }

    [Fact]
    public async Task RequeueAppliedSplits_MarkerChangedAfterAudit_KeepsNewerStamp()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var auditedAt = new DateTime(2026, 8, 12, 0, 0, 0, DateTimeKind.Utc);
        var restampedAt = auditedAt.AddMinutes(1);
        var split = PendingSplit(stockId, new DateOnly(2026, 8, 10));
        split.PriceAdjustmentAppliedTime = restampedAt;
        db.Add(Stock(stockId));
        db.Add(split);
        await SaveFixture(db);

        var count = await NewManager(db)
            .RequeueAppliedSplits([new AppliedSplitMarkerSnapshot(split.Id, auditedAt)]);

        count.Should().Be(0);
        split.PriceAdjustmentAppliedTime.Should().Be(restampedAt);
    }

    [Fact]
    public async Task StampApplied_StampsSelectedSplitAndDividendSnapshots()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        db.AddRange(Stock(stockId, secondaryTickers: ["AAPL-WS"]), Stock(otherId, "MSFT"));
        db.AddRange(
            PendingSplit(stockId, new DateOnly(2024, 6, 10)),
            PendingSplit(stockId, new DateOnly(2025, 1, 2), "AAPL-WS"),
            PendingDividend(stockId, new DateOnly(2024, 5, 9), 0.25m),
            PendingDividend(otherId, new DateOnly(2024, 5, 9), 0.75m)
        );
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single(
            series => series.EquityIssuerId == stockId && series.ListedTicker == "AAPL"
        );
        var appliedTime = new DateTime(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);

        var stamped = await manager.StampApplied(selected, appliedTime);

        stamped.Should().Be(2);
        var split = await db.Set<StockSplit>()
            .SingleAsync(row => row.EquityIssuerId == stockId && row.PriceSeriesTicker == "AAPL");
        split.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
        var dividend = await db.Set<CashDividend>()
            .SingleAsync(row => row.EquityIssuerId == stockId);
        dividend.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
        dividend.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.25m);
        (await manager.SelectPendingSeries(50, SettledBefore)).TotalPending.Should().Be(2);
    }

    [Fact]
    public async Task StampApplied_IsIdempotent_SecondPassStampsNothing()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        db.Add(PendingDividend(stockId, new DateOnly(2024, 5, 9)));
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();

        var first = await manager.StampApplied(selected, DateTime.UtcNow);
        var second = await manager.StampApplied(selected, DateTime.UtcNow);

        first.Should().Be(1);
        second.Should().Be(0);
        (await manager.SelectPendingSeries(50, SettledBefore)).Series.Should().BeEmpty();
    }

    [Fact]
    public async Task StampApplied_ActionsCapturedAfterSelection_RemainPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        db.AddRange(
            PendingSplit(stockId, new DateOnly(2024, 6, 10)),
            PendingDividend(stockId, new DateOnly(2024, 5, 9))
        );
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var newSplit = PendingSplit(stockId, new DateOnly(2025, 1, 2));
        var newDividend = PendingDividend(stockId, new DateOnly(2025, 2, 7), 0.26m);
        db.AddRange(newSplit, newDividend);
        await SaveFixture(db);

        var stamped = await manager.StampApplied(selected, DateTime.UtcNow);

        stamped.Should().Be(2);
        newSplit.PriceAdjustmentAppliedTime.Should().BeNull();
        newDividend.PriceAdjustmentAppliedTime.Should().BeNull();
        var next = (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which;
        next.Splits.Should().ContainSingle(snapshot => snapshot.Id == newSplit.Id);
        next.Dividends.Should().ContainSingle(snapshot => snapshot.Id == newDividend.Id);
    }

    [Fact]
    public async Task StampApplied_SelectedActionsRevisedAfterSelection_RemainPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        db.Add(Stock(stockId));
        var split = PendingSplit(stockId, new DateOnly(2024, 6, 10));
        var dividend = PendingDividend(stockId, new DateOnly(2024, 5, 9), 0.25m);
        db.AddRange(split, dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        split.Numerator = 3m;
        dividend.AmountPerShare = 0.26m;
        await SaveFixture(db);

        var stamped = await manager.StampApplied(selected, DateTime.UtcNow);

        stamped.Should().Be(0);
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which.Dividends.Should()
            .ContainSingle(snapshot => snapshot.AmountPerShare == 0.26m);
    }

    [Fact]
    public async Task StampApplied_SelectedDividendRevisedToPriceSeriesAmount_StampsCurrentAmount()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        db.Add(Stock(stockId));
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        dividend.Source = CashDividendSource.External;
        db.Add(dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        dividend.AmountPerShare = 0.26m;
        await SaveFixture(db);
        var appliedTime = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);

        var stamped = await manager.StampApplied(
            selected,
            [PriceSeriesDividend(exDate, 0.26m)],
            SettledBefore,
            appliedTime
        );

        stamped.Should().Be(1);
        dividend.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.26m);
        dividend.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
        (await manager.SelectPendingSeries(50, SettledBefore)).Series.Should().BeEmpty();
    }

    [Fact]
    public async Task StampApplied_CurrentDividendDoesNotMatchPriceSeries_RemainsPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        db.Add(Stock(stockId));
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        db.Add(dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        dividend.AmountPerShare = 0.27m;
        await SaveFixture(db);

        var stamped = await manager.StampApplied(
            selected,
            [PriceSeriesDividend(exDate, 0.26m)],
            SettledBefore,
            DateTime.UtcNow
        );

        stamped.Should().Be(0);
        dividend.PriceAdjustmentAppliedTime.Should().BeNull();
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which.Dividends.Should()
            .ContainSingle(snapshot => snapshot.AmountPerShare == 0.27m);
    }

    [Fact]
    public async Task StampApplied_SelectedDividendOmittedFromPriceSeriesResponse_RemainsPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        var split = PendingSplit(stockId, new DateOnly(2024, 6, 10));
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        db.Add(Stock(stockId));
        db.AddRange(split, dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var appliedTime = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);

        var stamped = await manager.StampApplied(selected, [], SettledBefore, appliedTime);

        stamped.Should().Be(1);
        split.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
        dividend.PriceAdjustmentAppliedAmountPerShare.Should().BeNull();
        dividend.PriceAdjustmentAppliedTime.Should().BeNull();
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which.Dividends.Should()
            .ContainSingle(snapshot => snapshot.Id == dividend.Id);
    }

    // A replacement that served bars past the same-event window without the dividend settles it
    // unapplied: the provider's answer will not change on the next fetch, so it leaves the queue.
    [Fact]
    public async Task StampApplied_DividendUnservedPastTheWindow_LeavesTheQueueUnapplied()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        dividend.Source = CashDividendSource.External;
        db.Add(Stock(stockId));
        db.Add(dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var appliedTime = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);

        var stamped = await manager.StampApplied(
            selected,
            [],
            SettledBefore,
            appliedTime,
            servedThrough: exDate.AddDays(SplitEvents.SameEventWindowDays)
        );

        stamped.Should().Be(0);
        dividend.PriceAdjustmentAppliedTime.Should().BeNull();
        dividend.PriceAdjustmentUnservedTime.Should().Be(appliedTime);
        (await manager.SelectPendingSeries(50, SettledBefore)).Series.Should().BeEmpty();
    }

    // Providers list a payment days after a source announces it, so one inside the window stays queued.
    [Fact]
    public async Task StampApplied_DividendUnservedWithinTheWindow_StaysPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        db.Add(Stock(stockId));
        db.Add(dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();

        await manager.StampApplied(
            selected,
            [],
            SettledBefore,
            DateTime.UtcNow,
            servedThrough: exDate.AddDays(SplitEvents.SameEventWindowDays - 1)
        );

        dividend.PriceAdjustmentUnservedTime.Should().BeNull();
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which.Dividends.Should()
            .ContainSingle(snapshot => snapshot.Id == dividend.Id);
    }

    // A settled dividend the provider later serves is stamped from that response like any other.
    [Fact]
    public async Task StampApplied_UnservedDividendLaterServed_IsStampedAndCleared()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2024, 5, 9);
        var stock = Stock(stockId);
        var dividend = PendingDividend(stockId, exDate, 0.25m);
        dividend.PriceAdjustmentUnservedTime = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        db.Add(stock);
        db.Add(dividend);
        await SaveFixture(db);

        var manager = NewManager(db);
        (await manager.SelectPendingSeries(50, SettledBefore)).Series.Should().BeEmpty();
        var series = new PendingPriceReconciliationSeries(
            stockId,
            "AAPL",
            [],
            [],
            stock.Presentation.EquityListingId
        );

        var stamped = await manager.StampApplied(
            series,
            [PriceSeriesDividend(exDate, 0.25m)],
            SettledBefore,
            DateTime.UtcNow
        );

        stamped.Should().Be(1);
        dividend.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.25m);
        dividend.PriceAdjustmentUnservedTime.Should().BeNull();
    }

    [Fact]
    public async Task StampApplied_NewPriceSeriesDividendAfterSelection_StampsSameFetch()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var selectedExDate = new DateOnly(2024, 5, 9);
        var discoveredExDate = new DateOnly(2025, 2, 7);
        db.Add(Stock(stockId));
        db.Add(PendingDividend(stockId, selectedExDate));
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var discovered = PendingDividend(stockId, discoveredExDate, 0.26m);
        db.Add(discovered);
        await SaveFixture(db);

        var stamped = await manager.StampApplied(
            selected,
            [
                PriceSeriesDividend(selectedExDate, 0.25m),
                PriceSeriesDividend(discoveredExDate, 0.26m),
            ],
            SettledBefore,
            DateTime.UtcNow
        );

        stamped.Should().Be(2);
        discovered.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.26m);
        discovered.PriceAdjustmentAppliedTime.Should().NotBeNull();
        (await manager.SelectPendingSeries(50, SettledBefore)).Series.Should().BeEmpty();
    }

    [Fact]
    public async Task StampApplied_UnsettledPriceSeriesDividend_RemainsPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var selectedExDate = new DateOnly(2024, 5, 9);
        db.Add(Stock(stockId));
        db.Add(PendingDividend(stockId, selectedExDate));
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var unsettled = PendingDividend(stockId, SettledBefore, 0.26m);
        db.Add(unsettled);
        await SaveFixture(db);

        var stamped = await manager.StampApplied(
            selected,
            [PriceSeriesDividend(selectedExDate, 0.25m), PriceSeriesDividend(SettledBefore, 0.26m)],
            SettledBefore,
            DateTime.UtcNow
        );

        stamped.Should().Be(1);
        unsettled.PriceAdjustmentAppliedTime.Should().BeNull();
    }

    [Fact]
    public async Task StampApplied_PrimaryChangedDuringFetch_LeavesDividendForNewPrimary()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        EquityIssuer stock = Stock(stockId);
        db.Add(stock);
        db.Add(PendingDividend(stockId, new DateOnly(2024, 5, 9)));
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        stock.Presentation.Listing.Ticker = "MSFT";
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(stock, ["AAPL"]);
        await SaveFixture(db);

        var stamped = await manager.StampApplied(selected, DateTime.UtcNow);

        stamped.Should().Be(0);
        (await manager.SelectPendingSeries(50, SettledBefore))
            .Series.Should()
            .ContainSingle()
            .Which.ListedTicker.Should()
            .Be("MSFT");
    }

    [Fact]
    public async Task StampApplied_ListingCutoffChangedDuringFetch_LeavesActionsPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var expectedDelistedOn = new DateOnly(2026, 7, 31);
        EquityIssuer stock = Stock(stockId);
        stock.Presentation.Listing.Active = false;
        stock.Presentation.Listing.DelistedOn = expectedDelistedOn.AddDays(1);
        var split = PendingSplit(stockId, new DateOnly(2026, 7, 15));
        db.Add(stock);
        db.Add(split);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var stamped = await manager.StampApplied(
            selected,
            [],
            expectedDelistedOn.AddDays(1),
            DateTime.UtcNow,
            expectedActive: false,
            expectedDelistedOn: expectedDelistedOn
        );

        stamped.Should().Be(0);
        split.PriceAdjustmentAppliedTime.Should().BeNull();
    }

    [Fact]
    public async Task StampApplied_ListingReactivatedDuringFetch_LeavesActionsPending()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var expectedDelistedOn = new DateOnly(2026, 7, 31);
        EquityIssuer stock = Stock(stockId);
        stock.Presentation.Listing.Active = true;
        stock.Presentation.Listing.DelistedOn = expectedDelistedOn;
        var split = PendingSplit(stockId, new DateOnly(2026, 7, 15));
        db.Add(stock);
        db.Add(split);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var stamped = await manager.StampApplied(
            selected,
            [],
            expectedDelistedOn.AddDays(1),
            DateTime.UtcNow,
            expectedActive: false,
            expectedDelistedOn: expectedDelistedOn
        );

        stamped.Should().Be(0);
        split.PriceAdjustmentAppliedTime.Should().BeNull();
    }

    [Fact]
    public async Task StampAppliedHistorical_ActiveFilerSibling_ValidatesExactListing()
    {
        await using var db = NewDb();
        var stockId = Guid.NewGuid();
        var delistedOn = new DateOnly(2026, 7, 31);
        EquityIssuer stock = Stock(stockId, "LIVE", ["OLD"]);
        var retired = stock
            .Securities.SelectMany(security => security.Listings)
            .Single(row => row.Ticker == "OLD");
        retired.Active = false;
        retired.DelistedOn = delistedOn;
        var listing = new EquityListingRetirementEvidence
        {
            EquityIssuerId = stockId,
            ListedTicker = "OLD",
            DelistedOn = delistedOn,
        };
        var split = PendingSplit(stockId, new DateOnly(2026, 7, 15), "OLD");
        db.AddRange(stock, listing, split);
        await SaveFixture(db);

        var manager = NewManager(db);
        var selected = (await manager.SelectPendingSeries(50, SettledBefore)).Series.Single();
        var stamped = await manager.StampAppliedHistorical(
            selected,
            [],
            delistedOn.AddDays(1),
            DateTime.UtcNow,
            listing.Id,
            delistedOn
        );

        stamped.Should().Be(1);
        split.PriceAdjustmentAppliedTime.Should().NotBeNull();
    }
}
