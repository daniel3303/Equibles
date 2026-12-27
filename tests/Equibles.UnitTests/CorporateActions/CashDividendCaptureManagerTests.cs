using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Prices.Data;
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
                new PricesModuleConfiguration(),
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

    private static CapturedDividend Classified(
        DateOnly exDate,
        decimal amount,
        CashDividendKinds kind,
        CashDividendSource source = CashDividendSource.External
    ) =>
        new()
        {
            ExDate = exDate,
            AmountPerShare = amount,
            Currency = "USD",
            Source = source,
            Kinds = kind,
            ReturnOfCapitalPerShare =
                (kind & CashDividendKindNames.ReturnsOfCapital) != 0 ? amount : 0m,
        };

    // A fund repays capital and pays income on one day: the row holds all the cash, names both kinds and keeps the
    // repaid part apart, so its income is the rest.
    [Fact]
    public async Task Capture_AnAmortizationPaidWithIncome_StoresTheTotalItsKindsAndTheCapitalPart()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);
        var events = new[]
        {
            Classified(exDate, 1.2m, CashDividendKinds.Amortization),
            Classified(exDate, 0.8m, CashDividendKinds.Income),
        };

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);
        var secondPass = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);

        (changes, secondPass).Should().Be((1, 0));
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(2m);
        stored.Kinds.Should().Be(CashDividendKinds.Amortization | CashDividendKinds.Income);
        stored.ReturnOfCapitalPerShare.Should().Be(1.2m);
        stored.IncomePerShare.Should().Be(0.8m);
    }

    // Income kinds are classified with no capital part, which is zero and not unknown.
    [Fact]
    public async Task Capture_ADividendPaidWithInterestOnEquity_IsAllIncome()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);

        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [
                    Classified(exDate, 0.3m, CashDividendKinds.Dividend),
                    Classified(exDate, 0.2m, CashDividendKinds.InterestOnEquity),
                ]
            );

        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.Kinds.Should().Be(CashDividendKinds.Dividend | CashDividendKinds.InterestOnEquity);
        stored.ReturnOfCapitalPerShare.Should().Be(0m);
        stored.IncomePerShare.Should().Be(0.5m);
    }

    // A source that starts classifying a payment it already stated changes neither its amount nor its price
    // adjustment, so the stored row is classified in place and never queued for another adjustment.
    [Fact]
    public async Task Capture_KindsStatedForAStoredPayment_ClassifiesItAndKeepsItsAdjustment()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);
        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 1.5m, CashDividendSource.External)]
            );
        var original = await db.Set<CashDividend>().SingleAsync();
        var appliedAt = DateTime.UtcNow;
        original.PriceAdjustmentAppliedAmountPerShare = original.AmountPerShare;
        original.PriceAdjustmentAppliedTime = appliedAt;
        original.PriceAdjustmentUnservedTime = appliedAt;
        await db.SaveChangesAsync();
        original.Kinds.Should().Be(CashDividendKinds.None);
        original.ReturnOfCapitalPerShare.Should().BeNull();
        var classified = new[] { Classified(exDate, 1.5m, CashDividendKinds.CapitalReduction) };

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, classified);
        var secondPass = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, classified);

        (changes, secondPass).Should().Be((1, 0));
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.Kinds.Should().Be(CashDividendKinds.CapitalReduction);
        stored.ReturnOfCapitalPerShare.Should().Be(1.5m);
        stored.IncomePerShare.Should().Be(0m);
        stored.AmountPerShare.Should().Be(1.5m);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(1.5m);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedAt);
        stored.PriceAdjustmentUnservedTime.Should().Be(appliedAt);
    }

    // One payment of unknown kind could be capital too, so the day's income cannot be told and nothing is classified.
    [Fact]
    public async Task Capture_AComponentOfUnknownKindBesideAClassifiedOne_LeavesTheDayUnclassified()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);

        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [
                    Classified(exDate, 1.2m, CashDividendKinds.Amortization),
                    Dividend(exDate, 0.8m, CashDividendSource.External),
                ]
            );

        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(2m);
        stored.Kinds.Should().Be(CashDividendKinds.None);
        stored.ReturnOfCapitalPerShare.Should().BeNull();
        stored.IncomePerShare.Should().Be(2m);
    }

    private static CapturedDividend InShares(DateOnly exDate, decimal amount, decimal? inKind) =>
        new()
        {
            ExDate = exDate,
            AmountPerShare = amount,
            Currency = "USD",
            Source = CashDividendSource.External,
            Kinds = CashDividendKinds.DistributionInShares,
            ReturnOfCapitalPerShare = 0m,
            InKindPerShare = inKind,
        };

    // A company hands out shares of another one on the day of its ordinary dividend: the price falls by both, and only
    // the cash is income.
    [Fact]
    public async Task Capture_ADistributionInSharesBesideACashDividend_CountsOnlyTheCashAsIncome()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);
        var events = new[]
        {
            InShares(exDate, 5m, 5m),
            Classified(exDate, 0.25m, CashDividendKinds.Dividend),
        };

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);
        var secondPass = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, events);

        (changes, secondPass).Should().Be((1, 0));
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored
            .Kinds.Should()
            .Be(CashDividendKinds.DistributionInShares | CashDividendKinds.Dividend);
        (stored.AmountPerShare, stored.InKindPerShare, stored.ReturnOfCapitalPerShare)
            .Should()
            .Be((5.25m, 5m, 0m));
        stored.IncomePerShare.Should().Be(0.25m);
    }

    // One payment of open form leaves the day's form open; the day is all cash only when both payments are.
    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, 0.0)]
    public async Task Capture_TwoPaymentsOnADay_AreAllCashOnlyWhenBothAre(
        double? second,
        double? expected
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2026, 8, 7);
        var cash = Classified(exDate, 0.25m, CashDividendKinds.Dividend);
        cash.InKindPerShare = 0m;
        var other = Classified(exDate, 5m, CashDividendKinds.Dividend);
        other.InKindPerShare = (decimal?)second;

        await NewManager(db).Capture(stock.Id, stock.Presentation.Listing.Ticker, [cash, other]);

        var stored = await db.Set<CashDividend>().SingleAsync();
        (stored.AmountPerShare, stored.InKindPerShare).Should().Be((5.25m, (decimal?)expected));
    }

    // CENT, 6 February 2007: the price feed states two shares of a new class as $22.87 of cash. What was established
    // about the form of a payment outlives the feed's next statement of the same amount, and a new amount reopens it.
    [Theory]
    [InlineData(CashDividendKinds.DistributionInShares, 22.866093, 0)]
    [InlineData(CashDividendKinds.None, 0, 22.866093)]
    public async Task Capture_TheFeedStatesAPaymentOfEstablishedForm_KeepsTheFormUntilTheAmountChanges(
        CashDividendKinds kinds,
        double inKind,
        double income
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var ticker = stock.Presentation.Listing.Ticker;
        var payment = Dividend(new DateOnly(2007, 2, 6), 22.866093m);
        await NewManager(db).Capture(stock.Id, ticker, [payment]);
        var row = await db.Set<CashDividend>().SingleAsync();
        var appliedAt = DateTime.UtcNow;
        row.Kinds = kinds;
        row.ReturnOfCapitalPerShare = kinds == CashDividendKinds.None ? null : 0m;
        row.InKindPerShare = (decimal)inKind;
        row.PriceAdjustmentAppliedAmountPerShare = row.AmountPerShare;
        row.PriceAdjustmentAppliedTime = appliedAt;
        await db.SaveChangesAsync();

        (await NewManager(db).Capture(stock.Id, ticker, [payment])).Should().Be(0);

        var kept = await db.Set<CashDividend>().SingleAsync();
        (kept.Kinds, kept.InKindPerShare).Should().Be((kinds, (decimal)inKind));
        kept.IncomePerShare.Should().Be((decimal)income);
        kept.PriceAdjustmentAppliedTime.Should().Be(appliedAt);

        payment.AmountPerShare = 11.433m;
        (await NewManager(db).Capture(stock.Id, ticker, [payment])).Should().Be(1);

        var restated = await db.Set<CashDividend>().SingleAsync();
        (restated.Kinds, restated.InKindPerShare, restated.ReturnOfCapitalPerShare)
            .Should()
            .Be((CashDividendKinds.None, null, null));
        restated.IncomePerShare.Should().Be(11.433m);
    }

    // A source that names only the kinds of a payment established as cash leaves that standing; kinds without shares
    // replace a part in shares.
    [Theory]
    [InlineData(CashDividendKinds.None, 0, 0.0)]
    [InlineData(CashDividendKinds.DistributionInShares, 1.5, null)]
    public async Task Capture_KindsStatedWithoutTheForm_ReplaceOnlyAPartInShares(
        CashDividendKinds established,
        double inKind,
        double? expected
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var ticker = stock.Presentation.Listing.Ticker;
        var exDate = new DateOnly(2024, 2, 9);
        await NewManager(db)
            .Capture(stock.Id, ticker, [Dividend(exDate, 1.5m, CashDividendSource.External)]);
        var row = await db.Set<CashDividend>().SingleAsync();
        row.Kinds = established;
        row.InKindPerShare = (decimal)inKind;
        await db.SaveChangesAsync();

        await NewManager(db)
            .Capture(stock.Id, ticker, [Classified(exDate, 1.5m, CashDividendKinds.Dividend)]);

        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.Kinds.Should().Be(CashDividendKinds.Dividend);
        stored.InKindPerShare.Should().Be((decimal?)expected);
        stored.IncomePerShare.Should().Be(1.5m);
    }

    // The part in shares is stated with its own kind and lies within the amount; anything else is no usable payment.
    [Theory]
    [InlineData(CashDividendKinds.DistributionInShares, null)]
    [InlineData(CashDividendKinds.DistributionInShares, 0.0)]
    [InlineData(CashDividendKinds.DistributionInShares, 1.3)]
    [InlineData(CashDividendKinds.Dividend, 0.5)]
    [InlineData(CashDividendKinds.Dividend, -0.5)]
    public async Task Capture_APartInSharesThatContradictsItsPayment_IsDropped(
        CashDividendKinds kinds,
        double? inKind
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var payment = InShares(new DateOnly(2026, 8, 7), 1.2m, (decimal?)inKind);
        payment.Kinds = kinds;

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [payment]);

        changes.Should().Be(0);
        (await db.Set<CashDividend>().CountAsync()).Should().Be(0);
    }

    // The capital part is stated with the kinds and lies within the amount; anything else is no usable payment.
    [Theory]
    [InlineData(CashDividendKinds.Amortization, 1.3)]
    [InlineData(CashDividendKinds.Amortization, -0.1)]
    [InlineData(CashDividendKinds.Amortization, null)]
    [InlineData(CashDividendKinds.None, 0.5)]
    public async Task Capture_ACapitalPartThatContradictsItsPayment_IsDropped(
        CashDividendKinds kinds,
        double? capital
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var payment = Dividend(new DateOnly(2026, 8, 7), 1.2m, CashDividendSource.External);
        payment.Kinds = kinds;
        payment.ReturnOfCapitalPerShare = (decimal?)capital;

        var changes = await NewManager(db)
            .Capture(stock.Id, stock.Presentation.Listing.Ticker, [payment]);

        changes.Should().Be(0);
        (await db.Set<CashDividend>().CountAsync()).Should().Be(0);
    }

    // A source that may not restate a row still classifies it where both state one payment; the capital part is held
    // to the amount the row keeps, which a price feed rounds a fraction below the exchange's.
    [Fact]
    public async Task Capture_LowerPrioritySourceStatingTheSamePayment_ClassifiesTheStoredRow()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var same = new DateOnly(2024, 2, 9);
        var other = new DateOnly(2024, 5, 10);
        var roundedUp = new DateOnly(2024, 8, 9);
        var mixed = new DateOnly(2024, 11, 8);
        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [
                    Dividend(same, 1.234m),
                    Dividend(other, 0.9m),
                    Dividend(roundedUp, 1.235m),
                    Dividend(mixed, 2.001m),
                ]
            );

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [
                    Classified(same, 1.2345m, CashDividendKinds.Amortization),
                    Classified(other, 0.4m, CashDividendKinds.Amortization),
                    Classified(roundedUp, 1.2345m, CashDividendKinds.Amortization),
                    Classified(mixed, 1.2m, CashDividendKinds.Amortization),
                    Classified(mixed, 0.8m, CashDividendKinds.Income),
                ]
            );

        changes.Should().Be(3);
        var stored = await db.Set<CashDividend>().OrderBy(row => row.ExDate).ToListAsync();
        stored.Should().OnlyContain(row => row.Source == CashDividendSource.ChartFeed);
        (stored[0].AmountPerShare, stored[0].Kinds, stored[0].ReturnOfCapitalPerShare)
            .Should()
            .Be((1.234m, CashDividendKinds.Amortization, 1.234m));
        (stored[1].AmountPerShare, stored[1].Kinds, stored[1].ReturnOfCapitalPerShare)
            .Should()
            .Be((0.9m, CashDividendKinds.None, null));
        // All capital stays all capital at the amount the row keeps, and a mixed day keeps its stated capital part.
        (stored[2].AmountPerShare, stored[2].ReturnOfCapitalPerShare, stored[2].IncomePerShare)
            .Should()
            .Be((1.235m, 1.235m, 0m));
        (stored[3].AmountPerShare, stored[3].ReturnOfCapitalPerShare, stored[3].IncomePerShare)
            .Should()
            .Be((2.001m, 1.2m, 0.801m));
    }

    // Stored kinds describe the stored amount: a restatement that states none clears them, while the same amount
    // stated again without kinds keeps them.
    [Fact]
    public async Task Capture_AnUnclassifiedRestatement_ClearsTheKindsOnlyWhenTheAmountChanges()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db);
        var exDate = new DateOnly(2024, 2, 9);
        await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Classified(exDate, 1.5m, CashDividendKinds.Amortization)]
            );

        var sameAmount = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 1.5m, CashDividendSource.External)]
            );
        var kept = (await db.Set<CashDividend>().AsNoTracking().SingleAsync()).Kinds;
        var restated = await NewManager(db)
            .Capture(
                stock.Id,
                stock.Presentation.Listing.Ticker,
                [Dividend(exDate, 1.7m, CashDividendSource.External)]
            );

        (sameAmount, kept, restated).Should().Be((0, CashDividendKinds.Amortization, 1));
        var stored = await db.Set<CashDividend>().SingleAsync();
        (stored.AmountPerShare, stored.Kinds, stored.ReturnOfCapitalPerShare)
            .Should()
            .Be((1.7m, CashDividendKinds.None, null));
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

    private static CapturedDividend Converted(DateOnly exDate, decimal declared, decimal rate)
    {
        var dividend = Dividend(
            exDate,
            Math.Round(declared * rate, 6),
            CashDividendSource.External
        );
        dividend.Conversion = new CashDividendConversion
        {
            FromCurrency = "CAD",
            FromAmountPerShare = declared,
            Rate = rate,
            RateDate = exDate.AddDays(14),
        };
        return dividend;
    }

    // A payment no source states in dollars is stored at its converted amount, marked with what it came from, and
    // recorded as unserved: no price feed adjusted its history for it, so it never queues a price check.
    [Fact]
    public async Task Capture_AConvertedPayment_IsStoredMarkedAndQueuesNoPriceCheck()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 14);

        var changes = await NewManager(db)
            .Capture(stock.Id, "ENB", [Converted(exDate, 0.97m, 0.7123m)]);

        changes.Should().Be(1);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.690931m);
        stored.Currency.Should().Be("USD");
        stored.ConvertedFromCurrency.Should().Be("CAD");
        stored.ConvertedFromAmountPerShare.Should().Be(0.97m);
        stored.ConversionRate.Should().Be(0.7123m);
        stored.ConversionRateDate.Should().Be(exDate.AddDays(14));
        stored.PriceAdjustmentUnservedTime.Should().NotBeNull();
        (
            await new CashDividendRepository(db)
                .GetPendingPriceAdjustment()
                .Where(row => row.PriceAdjustmentUnservedTime == null)
                .AnyAsync()
        )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task Capture_AStatedPaymentOnTheConvertedExDate_ReplacesItFromAnySource()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 14);
        await NewManager(db).Capture(stock.Id, "ENB", [Converted(exDate, 0.97m, 0.7123m)]);

        var changes = await NewManager(db)
            .Capture(stock.Id, "ENB", [Dividend(exDate, 0.6912m, CashDividendSource.External)]);

        changes.Should().Be(1);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.6912m);
        stored.ConvertedFromCurrency.Should().BeNull();
        stored.ConvertedFromAmountPerShare.Should().BeNull();
        stored.ConversionRate.Should().BeNull();
        stored.ConversionRateDate.Should().BeNull();
        stored
            .PriceAdjustmentUnservedTime.Should()
            .BeNull("a stated payment may be in the feed's history");
    }

    [Fact]
    public async Task Capture_AConvertedPayment_NeverReplacesOrSitsBesideAStatedOne()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 14);
        await NewManager(db)
            .Capture(stock.Id, "ENB", [Dividend(exDate, 0.6912m, CashDividendSource.ChartFeed)]);

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [
                    Converted(exDate, 0.97m, 0.7123m),
                    Converted(
                        exDate.AddDays(CashDividendCaptureManager.ConvertedPaymentWindowDays),
                        0.97m,
                        0.7123m
                    ),
                ]
            );

        changes.Should().Be(0);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.6912m);
        stored.ConvertedFromCurrency.Should().BeNull();
    }

    // The 14 same payments the dry run found sat 4 to 7 days off the declared ex-date: the stated one takes the
    // converted row over with its own ex-date and keeps the declared payment date it does not state.
    [Fact]
    public async Task Capture_AStatedPaymentDatedNearAConvertedOne_TakesItOverInPlace()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 14);
        var converted = Converted(exDate, 0.97m, 0.7123m);
        converted.PaymentDate = new DateOnly(2026, 12, 1);
        await NewManager(db).Capture(stock.Id, "ENB", [converted]);
        var id = (await db.Set<CashDividend>().SingleAsync()).Id;

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [Dividend(exDate.AddDays(5), 0.6912m, CashDividendSource.ChartFeed)]
            );

        changes.Should().Be(1);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.Id.Should().Be(id);
        stored.ExDate.Should().Be(exDate.AddDays(5));
        stored.AmountPerShare.Should().Be(0.6912m);
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.PaymentDate.Should().Be(new DateOnly(2026, 12, 1));
        stored.ConvertedFromCurrency.Should().BeNull();
        stored.PriceAdjustmentUnservedTime.Should().BeNull();
    }

    // A daily payer states a payment on each neighbouring day: the one on the converted ex-date replaces it there, and
    // the others are new payments that never move it.
    [Fact]
    public async Task Capture_ADailyPayersNeighbouringPayments_LeaveTheConvertedRowOnItsExDate()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 16);
        await NewManager(db).Capture(stock.Id, "ENB", [Converted(exDate, 0.01m, 0.7123m)]);

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [
                    Dividend(exDate.AddDays(-1), 0.0071m),
                    Dividend(exDate, 0.0072m),
                    Dividend(exDate.AddDays(1), 0.0073m),
                ]
            );

        changes.Should().Be(3);
        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().OrderBy(row => row.ExDate).ToListAsync();
        stored
            .Select(row => (row.ExDate, row.AmountPerShare, row.ConvertedFromCurrency))
            .Should()
            .Equal(
                (exDate.AddDays(-1), 0.0071m, (string)null),
                (exDate, 0.0072m, null),
                (exDate.AddDays(1), 0.0073m, null)
            );
    }

    [Fact]
    public async Task Capture_TwoStatedPaymentsNearAConvertedOne_TheNearestTakesItOver()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 16);
        await NewManager(db).Capture(stock.Id, "ENB", [Converted(exDate, 0.97m, 0.7123m)]);
        var id = (await db.Set<CashDividend>().SingleAsync()).Id;

        await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [Dividend(exDate.AddDays(-5), 0.68m), Dividend(exDate.AddDays(1), 0.69m)]
            );

        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().OrderBy(row => row.ExDate).ToListAsync();
        stored.Select(row => row.ExDate).Should().Equal(exDate.AddDays(-5), exDate.AddDays(1));
        stored.Single(row => row.Id == id).ExDate.Should().Be(exDate.AddDays(1));
        stored.Should().OnlyContain(row => row.ConvertedFromCurrency == null);
    }

    [Fact]
    public async Task Capture_ConvertedPartsOfOneDay_SumWithTheirDeclaredAmounts()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 11, 14);

        await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [Converted(exDate, 0.5m, 0.7m), Converted(exDate, 0.25m, 0.7m)]
            );

        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().SingleAsync();
        stored.AmountPerShare.Should().Be(0.525m);
        stored.ConvertedFromAmountPerShare.Should().Be(0.75m);
        stored.ConversionRate.Should().Be(0.7m);
    }

    // A stated part summed with a converted one would pass the whole for stated, and two rates have no one rate.
    [Fact]
    public async Task Capture_ADayMixingStatedAndConvertedOrTwoRates_IsDropped()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var mixed = new DateOnly(2026, 11, 14);
        var rates = new DateOnly(2026, 12, 14);
        var stated = Converted(mixed, 0.5m, 0.7m);
        stated.Conversion = null;

        var changes = await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [
                    stated,
                    Converted(mixed, 0.25m, 0.7m),
                    Converted(rates, 0.5m, 0.7m),
                    Converted(rates, 0.25m, 0.71m),
                ]
            );

        changes.Should().Be(0);
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
    }

    // A stated payment in the same capture is as near as a stored one: the converted payment beside it is left out, and
    // the stated one takes over a stored converted row its converted restatement no longer protects.
    [Fact]
    public async Task Capture_AStatedPaymentInTheSameCapture_KeepsAConvertedOneNearItOut()
    {
        await using var db = NewDb();
        EquityIssuer stock = await AddStock(db, "ENB");
        var exDate = new DateOnly(2026, 3, 5);
        await NewManager(db).Capture(stock.Id, "ENB", [Converted(exDate, 0.97m, 0.7123m)]);
        var id = (await db.Set<CashDividend>().SingleAsync()).Id;

        await NewManager(db)
            .Capture(
                stock.Id,
                "ENB",
                [
                    Dividend(exDate.AddDays(-3), 0.69m),
                    Converted(exDate, 0.97m, 0.7123m),
                    Converted(exDate.AddDays(-12), 0.97m, 0.7123m),
                ]
            );

        db.ChangeTracker.Clear();
        var stored = await db.Set<CashDividend>().OrderBy(row => row.ExDate).ToListAsync();
        stored
            .Select(row => (row.ExDate, row.ConvertedFromCurrency))
            .Should()
            .Equal((exDate.AddDays(-12), "CAD"), (exDate.AddDays(-3), (string)null));
        stored.Single(row => row.ExDate == exDate.AddDays(-3)).Id.Should().Be(id);
    }

    [Fact]
    public async Task CaptureForListing_UsListingWithoutDenomination_AdoptsUsdFromTheStatedPaymentBesideAConvertedOne()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "ENB");
        db.Add(stock);
        await db.SaveChangesAsync();

        (
            await NewManager(db)
                .CaptureForListing(
                    stock.Id,
                    stock.Presentation.EquityListingId,
                    "ENB",
                    [
                        Converted(new DateOnly(2026, 11, 14), 0.97m, 0.7123m),
                        Dividend(new DateOnly(2026, 8, 14), 0.68m),
                    ]
                )
        )
            .Should()
            .Be(2);

        db.ChangeTracker.Clear();
        (await db.Set<EquityListing>().SingleAsync()).TradingCurrency.Should().Be("USD");
    }

    // A converted amount states no denomination: its converter chose dollars.
    [Fact]
    public async Task CaptureForListing_UsListingWithoutDenomination_DoesNotAdoptUsdFromAConvertedPayment()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "ENB");
        db.Add(stock);
        await db.SaveChangesAsync();

        (
            await NewManager(db)
                .CaptureForListing(
                    stock.Id,
                    stock.Presentation.EquityListingId,
                    "ENB",
                    [Converted(new DateOnly(2026, 11, 14), 0.97m, 0.7123m)]
                )
        )
            .Should()
            .Be(0);

        db.ChangeTracker.Clear();
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
        (await db.Set<EquityListing>().SingleAsync()).TradingCurrency.Should().BeNull();
    }

    // Admits the payments of the given ex-dates.
    private static CashDividendAdmission Admit(params DateOnly[] exDates) =>
        (_, stated, _) =>
            Task.FromResult<IReadOnlyCollection<CapturedDividend>>(
                stated.Where(payment => exDates.Contains(payment.ExDate)).ToList()
            );

    [Fact]
    public async Task CaptureForListing_WithAnAdmission_WritesOnlyTheAdmittedPayments()
    {
        await using var db = NewDb();
        var listing = (await AddStock(db)).Presentation.Listing;
        var (first, second) = (new DateOnly(2026, 3, 2), new DateOnly(2026, 6, 1));

        var changes = await NewManager(db)
            .CaptureForListing(
                listing.Security.EquityIssuerId,
                listing.Id,
                listing.Ticker,
                [Dividend(first, 0.2m), Dividend(second, 0.3m)],
                admission: Admit(second)
            );

        changes.Should().Be(1);
        (await db.Set<CashDividend>().SingleAsync()).ExDate.Should().Be(second);
    }

    [Fact]
    public async Task CaptureForListing_Admission_SeesTheHeldRowsAndTheAcceptedPaymentsOnce()
    {
        await using var db = NewDb();
        var listing = (await AddStock(db)).Presentation.Listing;
        var issuerId = listing.Security.EquityIssuerId;
        var (held, stated) = (new DateOnly(2026, 3, 2), new DateOnly(2026, 6, 1));
        await NewManager(db)
            .CaptureForListing(issuerId, listing.Id, listing.Ticker, [Dividend(held, 0.2m)]);
        var inOtherCurrency = Dividend(new DateOnly(2026, 9, 1), 0.4m);
        inOtherCurrency.Currency = "EUR";
        var calls =
            new List<(IEnumerable<CashDividend> Held, IEnumerable<CapturedDividend> Stated)>();

        var changes = await NewManager(db)
            .CaptureForListing(
                issuerId,
                listing.Id,
                listing.Ticker,
                [Dividend(stated, 0.3m), Dividend(stated, 0.1m), inOtherCurrency],
                admission: (rows, payments, _) =>
                {
                    calls.Add((rows.ToList(), payments.ToList()));
                    // A payment the capture did not accept is ignored.
                    return Task.FromResult<IReadOnlyCollection<CapturedDividend>>([
                        inOtherCurrency,
                    ]);
                }
            );

        changes.Should().Be(0);
        var call = calls.Should().ContainSingle().Subject;
        call.Held.Should().ContainSingle().Which.ExDate.Should().Be(held);
        var payment = call.Stated.Should().ContainSingle().Subject;
        (payment.ExDate, payment.AmountPerShare).Should().Be((stated, 0.4m));
        (await db.Set<CashDividend>().SingleAsync()).AmountPerShare.Should().Be(0.2m);
    }

    [Fact]
    public async Task CaptureForListing_ListingUnderAnotherTicker_NeverAsksTheAdmission()
    {
        await using var db = NewDb();
        var listing = (await AddStock(db)).Presentation.Listing;
        var asked = false;

        await NewManager(db)
            .CaptureForListing(
                listing.Security.EquityIssuerId,
                listing.Id,
                "MSFT",
                [Dividend(new DateOnly(2026, 3, 2), 0.2m)],
                admission: (_, stated, _) =>
                {
                    asked = true;
                    return Task.FromResult(stated);
                }
            );

        asked.Should().BeFalse();
        (await db.Set<CashDividend>().AnyAsync()).Should().BeFalse();
    }

    // The converted row's own payment is stated, so its neighbour is added beside it and never moves it.
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task CaptureForListing_AdmittedPaymentNearAConvertedRow_LeavesItToARefusedPaymentOfItsDay(
        bool ownDayStated,
        int rows
    )
    {
        await using var db = NewDb();
        var listing = (await AddStock(db)).Presentation.Listing;
        var issuerId = listing.Security.EquityIssuerId;
        var (converted, neighbour) = (new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 2));
        await NewManager(db)
            .CaptureForListing(
                issuerId,
                listing.Id,
                listing.Ticker,
                [Converted(converted, 30m, 0.01m)]
            );
        List<CapturedDividend> stated = [Dividend(neighbour, 0.2m)];
        if (ownDayStated)
            stated.Add(Dividend(converted, 0.31m));

        await NewManager(db)
            .CaptureForListing(
                issuerId,
                listing.Id,
                listing.Ticker,
                stated,
                admission: Admit(neighbour)
            );

        var stored = await db.Set<CashDividend>().OrderBy(row => row.ExDate).ToListAsync();
        stored.Should().HaveCount(rows);
        stored[0].ExDate.Should().Be(neighbour);
        stored[0].ConvertedFromCurrency.Should().BeNull();
        if (ownDayStated)
            stored[1].ConvertedFromCurrency.Should().NotBeNull();
    }
}
