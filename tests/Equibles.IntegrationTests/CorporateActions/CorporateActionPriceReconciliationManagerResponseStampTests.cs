using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.CorporateActions;

[Collection(ParadeDbCollection.Name)]
public class CorporateActionPriceReconciliationManagerResponseStampTests : IAsyncLifetime
{
    private static readonly DateOnly SettledBefore = new(2026, 8, 10);
    private readonly ParadeDbFixture _fixture;

    public CorporateActionPriceReconciliationManagerResponseStampTests(ParadeDbFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task StampApplied_RequestVariantDividendMatchingPriceResponse_StampsCurrentAmount()
    {
        var stockId = Guid.NewGuid();
        var exDate = new DateOnly(2026, 7, 31);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Add(Equibles.TestSupport.EquityIssuerSeed.Create(Id: stockId, Ticker: "GRTUF"));
            seed.ChangeTracker.Entries<EquityListing>()
                .ToList()
                .ForEach(entry => entry.Entity.TradingCurrency = "USD");
            await seed.SaveChangesAsync();
            seed.Add(
                new CashDividend
                {
                    EquityIssuerId = stockId,
                    EquityListingId = seed.Set<EquityIssuer>()
                        .Local.Single()
                        .Presentation.EquityListingId,
                    Currency = "USD",
                    ExDate = exDate,
                    AmountPerShare = 0.21222556m,
                    Source = CashDividendSource.External,
                }
            );
            seed.ChangeTracker.Entries<EquityListing>()
                .ToList()
                .ForEach(entry => entry.Entity.TradingCurrency = "USD");
            await seed.SaveChangesAsync();
        }

        PendingPriceReconciliationSeries selected;
        await using (var selection = _fixture.CreateDbContext())
        {
            selected = (
                await NewManager(selection).SelectPendingSeries(50, SettledBefore)
            ).Series.Single();
        }

        await using (var capture = _fixture.CreateDbContext())
        {
            var changes = await new CashDividendCaptureManager(
                new CashDividendRepository(capture),
                new EquityIssuerRepository(capture)
            ).Capture(
                stockId,
                "GRTUF",
                [
                    new CapturedDividend
                    {
                        Currency = "USD",
                        ExDate = exDate,
                        AmountPerShare = 0.21219057m,
                        Source = CashDividendSource.ChartFeed,
                    },
                ]
            );
            changes.Should().Be(1);
        }

        var appliedTime = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);
        await using (var stamping = _fixture.CreateDbContext())
        {
            var stamped = await NewManager(stamping)
                .StampApplied(
                    selected,
                    [
                        new CapturedDividend
                        {
                            Currency = "USD",
                            ExDate = exDate,
                            AmountPerShare = 0.21219057m,
                            Source = CashDividendSource.ChartFeed,
                        },
                    ],
                    SettledBefore,
                    appliedTime
                );

            stamped.Should().Be(1);
        }

        await using var verification = _fixture.CreateDbContext();
        var stored = await verification.Set<CashDividend>().SingleAsync();
        stored.Source.Should().Be(CashDividendSource.ChartFeed);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.21219057m);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedTime);

        var externalReplay = await new CashDividendCaptureManager(
            new CashDividendRepository(verification),
            new EquityIssuerRepository(verification)
        ).Capture(
            stockId,
            "GRTUF",
            [
                new CapturedDividend
                {
                    Currency = "USD",
                    ExDate = exDate,
                    AmountPerShare = 0.21222556m,
                    Source = CashDividendSource.External,
                },
            ]
        );
        externalReplay.Should().Be(0);

        var afterReplay = await verification.Set<CashDividend>().SingleAsync();
        afterReplay.AmountPerShare.Should().Be(0.21219057m);
        afterReplay.Source.Should().Be(CashDividendSource.ChartFeed);
        afterReplay.PriceAdjustmentAppliedAmountPerShare.Should().Be(0.21219057m);
        afterReplay.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
    }

    // The provider's history serves the payment a few days off the declared ex-date, recorded as
    // the row's alias when the duplicate copy was retired.
    [Theory]
    [InlineData("2025-05-23", "2025-05-20", "7.00")]
    [InlineData("2025-06-17", "2025-06-16", "1.35")]
    public async Task StampApplied_PaymentServedOnRecordedAlias_StampsTheSurvivorWithoutACopy(
        string exDateText,
        string aliasText,
        string amountText
    )
    {
        var stockId = Guid.NewGuid();
        var exDate = DateOnly.Parse(exDateText);
        var alias = DateOnly.Parse(aliasText);
        var amount = decimal.Parse(amountText, System.Globalization.CultureInfo.InvariantCulture);
        var listingId = await SeedIssuer(stockId);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Add(AliasedDividend(stockId, listingId, exDate, alias, amount, unserved: true));
            await seed.SaveChangesAsync();
        }
        var series = new PendingPriceReconciliationSeries(stockId, "ALIAS", [], [], listingId);
        var appliedTime = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc);

        await using (var stamping = _fixture.CreateDbContext())
        {
            var stamped = await NewManager(stamping)
                .StampApplied(
                    series,
                    [ChartFeedDividend(alias, amount)],
                    SettledBefore,
                    appliedTime,
                    servedThrough: SettledBefore.AddDays(-1)
                );
            stamped.Should().Be(1);
        }

        await using (var capture = _fixture.CreateDbContext())
        {
            var changes = await new CashDividendCaptureManager(
                new CashDividendRepository(capture),
                new EquityIssuerRepository(capture)
            ).Capture(stockId, "ALIAS", [ChartFeedDividend(alias, amount)]);
            changes.Should().Be(0);
        }

        await using (var replay = _fixture.CreateDbContext())
        {
            var again = await NewManager(replay)
                .StampApplied(
                    series,
                    [ChartFeedDividend(alias, amount)],
                    SettledBefore,
                    appliedTime.AddDays(1),
                    servedThrough: SettledBefore.AddDays(-1)
                );
            again.Should().Be(0);
        }

        await using var verification = _fixture.CreateDbContext();
        var stored = await verification.Set<CashDividend>().SingleAsync();
        stored.ExDate.Should().Be(exDate);
        stored.SupersededPriceExDate.Should().Be(alias);
        stored.Source.Should().Be(CashDividendSource.External);
        stored.AmountPerShare.Should().Be(amount);
        stored.PriceAdjustmentAppliedAmountPerShare.Should().Be(amount);
        stored.PriceAdjustmentAppliedTime.Should().Be(appliedTime);
        stored.PriceAdjustmentUnservedTime.Should().BeNull();
    }

    [Fact]
    public async Task StampApplied_TwoRowsClaimOneAlias_StampsNeither()
    {
        var stockId = Guid.NewGuid();
        var alias = new DateOnly(2025, 5, 20);
        var listingId = await SeedIssuer(stockId);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.AddRange(
                AliasedDividend(stockId, listingId, new DateOnly(2025, 5, 21), alias, 0.25m),
                AliasedDividend(stockId, listingId, new DateOnly(2025, 5, 22), alias, 0.25m)
            );
            await seed.SaveChangesAsync();
        }

        await using (var stamping = _fixture.CreateDbContext())
        {
            var stamped = await NewManager(stamping)
                .StampApplied(
                    new PendingPriceReconciliationSeries(stockId, "ALIAS", [], [], listingId),
                    [ChartFeedDividend(alias, 0.25m)],
                    SettledBefore,
                    DateTime.UtcNow
                );
            stamped.Should().Be(0);
        }

        await using var verification = _fixture.CreateDbContext();
        (await verification.Set<CashDividend>().ToListAsync())
            .Should()
            .HaveCount(2)
            .And.OnlyContain(dividend => dividend.PriceAdjustmentAppliedTime == null);
    }

    private async Task<Guid> SeedIssuer(Guid stockId)
    {
        await using var seed = _fixture.CreateDbContext();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Id: stockId, Ticker: "ALIAS");
        seed.Add(issuer);
        seed.ChangeTracker.Entries<EquityListing>()
            .ToList()
            .ForEach(entry => entry.Entity.TradingCurrency = "USD");
        await seed.SaveChangesAsync();
        return issuer.Presentation.EquityListingId;
    }

    private static CashDividend AliasedDividend(
        Guid stockId,
        Guid listingId,
        DateOnly exDate,
        DateOnly alias,
        decimal amount,
        bool unserved = false
    ) =>
        new()
        {
            EquityIssuerId = stockId,
            EquityListingId = listingId,
            Currency = "USD",
            ExDate = exDate,
            AmountPerShare = amount,
            RecordDate = exDate.AddDays(1),
            PaymentDate = exDate.AddDays(14),
            SupersededPriceExDate = alias,
            Source = CashDividendSource.External,
            PriceAdjustmentUnservedTime = unserved
                ? new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc)
                : null,
        };

    private static CapturedDividend ChartFeedDividend(DateOnly exDate, decimal amount) =>
        new()
        {
            Currency = "USD",
            ExDate = exDate,
            AmountPerShare = amount,
            Source = CashDividendSource.ChartFeed,
        };

    private static CorporateActionPriceReconciliationManager NewManager(
        Equibles.Data.EquiblesFinancialDbContext context
    ) =>
        new(
            new StockSplitRepository(context),
            new CashDividendRepository(context),
            new EquityIssuerRepository(context),
            new CorporateActionPriceReconciliationCursorRepository(context)
        );
}
