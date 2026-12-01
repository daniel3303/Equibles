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
/// Pins the upsert contract of <see cref="CashDividendCaptureManager"/>, mirroring the split
/// capture manager: the exact current primary is locked and revalidated, idempotent events write
/// nothing, same-date components are summed, a higher-priority restatement updates in place,
/// lower-priority sources cannot overwrite it, and a non-positive amount is dropped as unusable.
/// </summary>
public class CashDividendCaptureManagerTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static CashDividendCaptureManager NewManager(EquiblesFinancialDbContext context) =>
        new(new CashDividendRepository(context), new EquityIssuerRepository(context));

    private static async Task<EquityIssuer> AddStock(
        EquiblesFinancialDbContext context,
        string ticker = "AAPL"
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker
        );
        stock.Presentation.Listing.TradingCurrency = "USD";
        context.Add(stock);
        await context.SaveChangesAsync();
        return stock;
    }

    private static CapturedDividend Dividend(
        DateOnly exDate,
        decimal amount,
        CashDividendSource source = CashDividendSource.ChartFeed
    ) =>
        new()
        {
            ExDate = exDate,
            AmountPerShare = amount,
            Currency = "USD",
            Source = source,
        };

    [Fact]
    public async Task Capture_StoredCurrencyConflict_PreservesAmountSourceAndMarkers()
    {
        await using var db = NewDb();
        var stock = await AddStock(db);
        var listing = stock.Presentation.Listing;
        listing.TradingCurrency = "EUR";
        var applied = DateTime.UtcNow;
        var original = new CashDividend
        {
            EquityIssuerId = stock.Id,
            EquityListingId = listing.Id,
            Currency = "USD",
            ExDate = new(2025, 1, 2),
            AmountPerShare = 1m,
            Source = CashDividendSource.External,
            PriceAdjustmentAppliedAmountPerShare = 1m,
            PriceAdjustmentAppliedTime = applied,
        };
        db.Add(original);
        await db.SaveChangesAsync();
        var incoming = Dividend(original.ExDate, 99m);
        incoming.Currency = "EUR";
        (await NewManager(db).CaptureForListing(stock.Id, listing.Id, listing.Ticker, [incoming]))
            .Should()
            .Be(0);
        original.Currency.Should().Be("USD");
        original.AmountPerShare.Should().Be(1m);
        original.Source.Should().Be(CashDividendSource.External);
        original.PriceAdjustmentAppliedAmountPerShare.Should().Be(1m);
        original.PriceAdjustmentAppliedTime.Should().Be(applied);
    }

    [Fact]
    public async Task Capture_NewDividends_InsertsOneRowPerExDate()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var manager = NewManager(db);

        var changes = await manager.Capture(
            stock.Id,
            stock.Presentation.Listing.Ticker,
            [Dividend(new DateOnly(2024, 2, 9), 0.24m), Dividend(new DateOnly(2024, 5, 9), 0.25m)]
        );

        changes.Should().Be(2);
        var stored = await new CashDividendRepository(db).GetByStock(stock.Id).ToListAsync();
        stored.Should().HaveCount(2);
        stored.Single(d => d.ExDate == new DateOnly(2024, 2, 9)).AmountPerShare.Should().Be(0.24m);
        stored.Should().OnlyContain(d => d.Source == CashDividendSource.ChartFeed);
        stored.Should().OnlyContain(d => d.PriceAdjustmentAppliedTime == null);
        stored.Should().OnlyContain(d => d.PriceAdjustmentAppliedAmountPerShare == null);
    }

    [Fact]
    public async Task Capture_SameEventsRerun_IsIdempotentAndWritesNothing()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var events = new[] { Dividend(new DateOnly(2024, 2, 9), 0.24m) };

        await NewManager(db).Capture(stock.Id, stock.Presentation.Listing.Ticker, events);
        var secondPass = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);

        secondPass.Should().Be(0);
        (await new CashDividendRepository(db).GetByStock(stock.Id).CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Capture_MultipleCashComponentsOnSameExDate_StoresTheirTotalOnce()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);
        var events = new[] { Dividend(exDate, 0.045m), Dividend(exDate, 0.775m) };

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);
        var secondPass = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);

        changes.Should().Be(1);
        secondPass.Should().Be(0);
        var stored = await new CashDividendRepository(db).GetByStock(stock.Id).SingleAsync();
        stored.ExDate.Should().Be(exDate);
        stored.AmountPerShare.Should().Be(0.82m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
    }

    [Fact]
    public async Task Capture_MixedSourcesOnSameExDate_ThrowsWithoutWriting()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);
        var events = new[]
        {
            Dividend(exDate, 0.045m),
            new CapturedDividend
            {
                ExDate = exDate,
                AmountPerShare = 0.775m,
                Currency = "USD",
                Source = CashDividendSource.External,
            },
        };

        var capture = () =>
            NewManager(db).Capture(stock.Id, stock.Presentation.Listing.Ticker, events);

        await capture.Should().ThrowAsync<InvalidOperationException>();
        (await new CashDividendRepository(db).GetByStock(stock.Id).CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Capture_RestatedAmountForExistingExDate_UpdatesInPlace()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);

        await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.24m)]);
        var original = await db.Set<CashDividend>().SingleAsync();
        original.PriceAdjustmentAppliedAmountPerShare = original.AmountPerShare;
        original.PriceAdjustmentAppliedTime = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.26m)]);

        changes.Should().Be(1);
        var stored = await new CashDividendRepository(db).GetByStock(stock.Id).ToListAsync();
        stored.Should().HaveCount(1);
        stored[0].AmountPerShare.Should().Be(0.26m);
        stored[0].PriceAdjustmentAppliedAmountPerShare.Should().BeNull();
        stored[0].PriceAdjustmentAppliedTime.Should().BeNull();
    }

    // The exchange's record states the record and payment dates; a restated date follows it without
    // touching the amount's reconciliation markers, and a source stating no dates keeps the stored ones.
    [Fact]
    public async Task Capture_DeclaredDates_AreStoredRestatedAndKeptThroughAnUndatedRestatement()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 11, 13);
        var declared = Dividend(exDate, 0.97m, CashDividendSource.External);
        declared.RecordDate = exDate;
        declared.PaymentDate = new DateOnly(2026, 12, 1);

        await NewManager(db).Capture(stock.Id, stock.Presentation.Listing.Ticker, [declared]);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.RecordDate.Should().Be(exDate);
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 1));
        stored.PriceAdjustmentAppliedAmountPerShare = stored.AmountPerShare;
        var appliedAt = DateTime.UtcNow;
        stored.PriceAdjustmentAppliedTime = appliedAt;
        await db.SaveChangesAsync();

        declared.PaymentDate = new DateOnly(2026, 12, 2);
        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [declared]);

        changes.Should().Be(1);
        stored = await db.Set<CashDividend>().SingleAsync();
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 2));
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.97m);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedAt);

        changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.97m)]);

        changes.Should().Be(1);
        stored = await db.Set<CashDividend>().SingleAsync();
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.RecordDate.Should().Be(exDate);
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 2));
    }

    // A source that cannot supersede the row still fills dates the row lacks, and only those.
    [Fact]
    public async Task Capture_LowerPrioritySource_FillsOnlyEmptyDeclaredDates()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 11, 13);
        await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.97m)]);
        var declared = Dividend(exDate, 0.95m, CashDividendSource.External);
        declared.RecordDate = exDate;
        declared.PaymentDate = new DateOnly(2026, 12, 1);

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [declared]);

        changes.Should().Be(1);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.97m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.RecordDate.Should().Be(exDate);
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 1));

        declared.PaymentDate = new DateOnly(2026, 12, 2);
        changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [declared]);

        changes.Should().Be(0);
        stored = await db.Set<CashDividend>().SingleAsync();
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public async Task Capture_HigherPrioritySource_ReplacesAmountAndSource()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);

        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.24m, CashDividendSource.External)]
            );
        var original = await db.Set<CashDividend>().SingleAsync();
        original.PriceAdjustmentAppliedAmountPerShare = original.AmountPerShare;
        original.PriceAdjustmentAppliedTime = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.26m)]);

        changes.Should().Be(1);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.26m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().BeNull();
        stored.PriceAdjustmentAppliedTime.Should().BeNull();
    }

    [Fact]
    public async Task Capture_LowerPrioritySource_DoesNotOverwriteAmountOrMarker()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);

        await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.26m)]);
        var original = await db.Set<CashDividend>().SingleAsync();
        var appliedAt = DateTime.UtcNow;
        original.PriceAdjustmentAppliedAmountPerShare = original.AmountPerShare;
        original.PriceAdjustmentAppliedTime = appliedAt;
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.24m, CashDividendSource.External)]
            );

        changes.Should().Be(0);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.26m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.26m);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedAt);
    }

    [Fact]
    public async Task Capture_HigherPrioritySourceWithSameAmount_PromotesWithoutInvalidatingMarker()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);

        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.26m, CashDividendSource.External)]
            );
        var original = await db.Set<CashDividend>().SingleAsync();
        var appliedAt = DateTime.UtcNow;
        original.PriceAdjustmentAppliedAmountPerShare = original.AmountPerShare;
        original.PriceAdjustmentAppliedTime = appliedAt;
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.26m)]);

        changes.Should().Be(1);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.26m);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedAt);
    }

    // A provider that now states the payment, or a restated amount, may be served on the next full
    // fetch, so the earlier unserved verdict is dropped and the dividend queues again.
    [Theory]
    [InlineData(0.26, CashDividendSource.ChartFeed)]
    [InlineData(0.27, CashDividendSource.External)]
    public async Task Capture_UnservedDividendPromotedOrRestated_QueuesAgain(
        double amount,
        CashDividendSource source
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);
        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.26m, CashDividendSource.External)]
            );
        var original = await db.Set<CashDividend>().SingleAsync();
        original.PriceAdjustmentUnservedTime = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, (decimal)amount, source)]
            );

        changes.Should().Be(1);
        (await db.Set<CashDividend>().SingleAsync()).PriceAdjustmentUnservedTime.Should().BeNull();
    }

    [Fact]
    public async Task Capture_SameUnservedDividendAgain_KeepsItsVerdict()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);
        CapturedDividend[] reported = [Dividend(exDate, 0.26m, CashDividendSource.External)];
        await NewManager(db).Capture(stock.Id, stock.Presentation.Listing.Ticker, reported);
        var original = await db.Set<CashDividend>().SingleAsync();
        var unservedAt = DateTime.UtcNow;
        original.PriceAdjustmentUnservedTime = unservedAt;
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, reported);

        changes.Should().Be(0);
        (await db.Set<CashDividend>().SingleAsync())
            .PriceAdjustmentUnservedTime.Should()
            .Be(unservedAt);
    }

    [Fact]
    public async Task Capture_AutomaticSources_DoNotOverwriteManualAmount()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);

        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.255m, CashDividendSource.Manual)]
            );

        var feedChanges = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [Dividend(exDate, 0.26m)]);
        var externalChanges = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 0.24m, CashDividendSource.External)]
            );

        feedChanges.Should().Be(0);
        externalChanges.Should().Be(0);
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.255m);
        stored.Source.Should().Be(CashDividendSource.Manual);
    }

    // Recorded 2026-11-30: the issuer and the reference feed date this weekly payment 11-12 (record 11-12),
    // while the price feed also lists it on 11-10; a feed correction (Veterans Day moved an ex-date from 11-11
    // to 11-10, record 11-11) leaves the old date behind the same way.
    [Theory]
    [InlineData("2026-11-12", "2026-11-12", "2026-11-10")]
    [InlineData("2026-11-10", "2026-11-11", "2026-11-11")]
    public async Task Capture_UndatedCopyBesideADeclaredPayment_IsNotAdded(
        string declaredExDate,
        string recordDate,
        string copyExDate
    )
    {
        await using var db = NewDb();
        var stock = await AddStock(db);
        var declared = Dividend(
            DateOnly.Parse(declaredExDate),
            0.4127m,
            CashDividendSource.External
        );
        declared.RecordDate = DateOnly.Parse(recordDate);
        declared.PaymentDate = DateOnly.Parse(recordDate).AddDays(1);
        await NewManager(db).Capture(stock.Id, "AAPL", [declared]);

        var retained = await db.Set<CashDividend>().SingleAsync();
        retained.SupersededPriceExDate = DateOnly.Parse(copyExDate);
        await db.SaveChangesAsync();

        var changes = await NewManager(db)
            .Capture(stock.Id, "AAPL", [Dividend(DateOnly.Parse(copyExDate), 0.413m)]);

        changes.Should().Be(0);
        (await db.Set<CashDividend>().SingleAsync())
            .ExDate.Should()
            .Be(DateOnly.Parse(declaredExDate));
    }

    // Two separately declared daily payments can arrive in either order during a history import.
    [Theory]
    [InlineData(10, 11)]
    [InlineData(11, 10)]
    public async Task Capture_DailyPayersOtherPayment_IsAdded(int storedDay, int incomingDay)
    {
        await using var db = NewDb();
        var stock = await AddStock(db);
        var stored = new DateOnly(2026, 11, storedDay);
        var incoming = new DateOnly(2026, 11, incomingDay);
        var declared = Dividend(stored, 0.03m, CashDividendSource.External);
        declared.RecordDate = stored;
        await NewManager(db).Capture(stock.Id, "AAPL", [declared]);

        await NewManager(db).Capture(stock.Id, "AAPL", [Dividend(incoming, 0.03m)]);

        (await db.Set<CashDividend>().Select(row => row.ExDate).ToListAsync())
            .Should()
            .BeEquivalentTo([stored, incoming]);
    }

    [Fact]
    public async Task Capture_DatedPaymentBesideADeclaredOne_IsAdded()
    {
        // A source that states dates may move its own event; the stale row is retired by its reader, not kept out here.
        await using var db = NewDb();
        var stock = await AddStock(db);
        var first = Dividend(new DateOnly(2026, 11, 11), 0.14m, CashDividendSource.External);
        first.RecordDate = new DateOnly(2026, 11, 11);
        await NewManager(db).Capture(stock.Id, "AAPL", [first]);
        var moved = Dividend(new DateOnly(2026, 11, 10), 0.14m, CashDividendSource.External);
        moved.RecordDate = new DateOnly(2026, 11, 11);

        await NewManager(db).Capture(stock.Id, "AAPL", [moved]);

        (await db.Set<CashDividend>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Capture_UndatedNeighbourWithoutADeclaredTwin_IsAdded()
    {
        await using var db = NewDb();
        var stock = await AddStock(db);
        await NewManager(db)
            .Capture(stock.Id, "AAPL", [Dividend(new DateOnly(2026, 11, 12), 0.413m)]);

        await NewManager(db)
            .Capture(stock.Id, "AAPL", [Dividend(new DateOnly(2026, 11, 10), 0.413m)]);

        (await db.Set<CashDividend>().CountAsync()).Should().Be(2);
    }

    [Theory]
    [InlineData(0.2885, 0.289, true)]
    [InlineData(0.0265, 0.027, true)]
    [InlineData(0.1237, 0.120505, false)]
    [InlineData(0.84, 1.5, false)]
    public void IsSameAmount_AllowsRoundingAndNothingMore(
        decimal stated,
        decimal held,
        bool same
    ) => DividendEvents.IsSameAmount(stated, held).Should().Be(same);

    [Fact]
    public async Task Capture_NonPositiveAmount_IsDropped()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var manager = NewManager(db);

        var changes = await manager.Capture(
            stock.Id,
            stock.Presentation.Listing.Ticker,
            [Dividend(new DateOnly(2024, 2, 9), 0m), Dividend(new DateOnly(2024, 5, 9), -0.1m)]
        );

        changes.Should().Be(0);
        (await new CashDividendRepository(db).GetByStock(stock.Id).AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Capture_StalePrimaryTargetAfterReorder_DoesNotWriteIssuerAction()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "GOOG",
            SecondaryTickers: ["GOOGL"]
        );
        stock.Presentation.Listing.TradingCurrency = "USD";
        db.Add(stock);
        await db.SaveChangesAsync();

        // The fetch originally saw GOOGL as primary. By the write boundary it is secondary, so
        // the issuer-level dividend must be skipped rather than attached to GOOG's price series.
        var staleWrite = await NewManager(db)
            .Capture(stock.Id, "GOOGL", [Dividend(new DateOnly(2024, 2, 9), 0.24m)]);

        staleWrite.Should().Be(0);
        (await db.Set<CashDividend>().ToListAsync()).Should().BeEmpty();

        var currentWrite = await NewManager(db)
            .Capture(stock.Id, "GOOG", [Dividend(new DateOnly(2024, 2, 9), 0.24m)]);

        currentWrite.Should().Be(1);
        (await db.Set<CashDividend>().SingleAsync()).EquityIssuerId.Should().Be(stock.Id);
    }

    [Fact]
    public async Task Capture_NullOrEmpty_ReturnsZero()
    {
        await using var db = NewDb();
        var manager = NewManager(db);

        (await manager.Capture(Guid.NewGuid(), "AAPL", null)).Should().Be(0);
        (await manager.Capture(Guid.NewGuid(), "AAPL", [])).Should().Be(0);
    }

    [Fact]
    public async Task CaptureForListing_UsSecondaryWithoutDenomination_AdoptsUsdAndStoresItsOwnPayment()
    {
        await using var db = NewDb();
        EquityIssuer trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "FNDA",
            SecondaryTickers: ["SCHD"],
            ReferenceTickers: ["FNDA", "SCHD"]
        );
        trust.Presentation.Listing.TradingCurrency = "USD";
        db.Add(trust);
        await db.SaveChangesAsync();
        var schd = trust
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "SCHD");

        var changes = await NewManager(db)
            .CaptureForListing(
                trust.Id,
                schd.Id,
                "SCHD",
                [Dividend(new DateOnly(2026, 9, 24), 0.26m, CashDividendSource.External)]
            );

        changes.Should().Be(1);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.EquityListingId.Should().Be(schd.Id);
        stored.Currency.Should().Be("USD");
        var listing = await db.Set<EquityListing>().SingleAsync(row => row.Id == schd.Id);
        listing.TradingCurrency.Should().Be("USD");
        listing.QuoteUnitMultiplier.Should().BeNull("a payment does not prove the quotation scale");
    }

    [Theory]
    [InlineData("US", "EUR")]
    [InlineData("PT", "USD")]
    public async Task CaptureForListing_WithoutDenominationOrUsdUsEvidence_WritesNothing(
        string marketCountryCode,
        string paymentCurrency
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SAME",
            MarketCountryCode: marketCountryCode,
            MarketIdentifierCode: marketCountryCode == "US" ? null : "XLIS"
        );
        db.Add(stock);
        await db.SaveChangesAsync();
        var payment = Dividend(new DateOnly(2026, 9, 24), 0.26m);
        payment.Currency = paymentCurrency;

        (
            await NewManager(db)
                .CaptureForListing(stock.Id, stock.Presentation.EquityListingId, "SAME", [payment])
        )
            .Should()
            .Be(0);

        db.ChangeTracker.Clear();
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
        (await db.Set<EquityListing>().SingleAsync()).TradingCurrency.Should().BeNull();
    }

    [Fact]
    public async Task CaptureForListing_UsListingWithAScaledQuotation_DoesNotAdoptUsd()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SAME");
        stock.Presentation.Listing.QuoteUnitMultiplier = 0.01m;
        db.Add(stock);
        await db.SaveChangesAsync();

        (
            await NewManager(db)
                .CaptureForListing(
                    stock.Id,
                    stock.Presentation.EquityListingId,
                    "SAME",
                    [Dividend(new DateOnly(2026, 9, 24), 0.26m)]
                )
        )
            .Should()
            .Be(0);

        db.ChangeTracker.Clear();
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
        (await db.Set<EquityListing>().SingleAsync()).TradingCurrency.Should().BeNull();
    }

    [Fact]
    public async Task CaptureForHistoricalListing_WithoutDenomination_DoesNotAdoptUsd()
    {
        await using var db = NewDb();
        var delistedOn = new DateOnly(2025, 6, 30);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SAME",
            Active: false,
            DelistedOn: delistedOn
        );
        db.Add(stock);
        await db.SaveChangesAsync();

        (
            await NewManager(db)
                .CaptureForHistoricalListing(
                    stock.Id,
                    stock.Presentation.EquityListingId,
                    "SAME",
                    delistedOn,
                    [Dividend(new DateOnly(2025, 3, 14), 0.26m)]
                )
        )
            .Should()
            .Be(0);

        db.ChangeTracker.Clear();
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
        (await db.Set<EquityListing>().SingleAsync()).TradingCurrency.Should().BeNull();
    }
}
