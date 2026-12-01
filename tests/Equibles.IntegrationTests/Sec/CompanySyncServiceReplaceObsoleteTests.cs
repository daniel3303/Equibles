using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins <c>ReplaceObsoleteStock</c> — the third major branch of
/// <see cref="CompanySyncService.SyncCompaniesFromSecApi"/>, alongside the
/// sibling tests for <c>CreateNewStock</c> and <c>UpdateExistingStock</c>.
/// When an incoming SEC company has a NEW CIK but its primary ticker is already
/// held by another stock whose CIK has DROPPED from SEC's feed, the existing
/// stock is obsolete and must be removed; the new one takes its ticker. A
/// regression that skipped the delete would trigger a unique-ticker constraint
/// failure on Create, breaking every sync where a ticker reassignment ever
/// happens.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceReplaceObsoleteTests : ParadeDbMcpTestBase
{
    public CompanySyncServiceReplaceObsoleteTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task SyncCompaniesFromSecApi_NewCikReusesTickerOfDroppedCik_RetainsHistoricalRow()
    {
        // Seed an "obsolete" stock whose CIK no longer appears in SEC's feed.
        EquityIssuer obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "REUSED",
            Name: "Defunct Old Inc.",
            PriceHistoryBackfilledTickers: ["REUSED"],
            HistoricalPriceBackfillAttemptedAt: DateTime.UtcNow
        );
        var secondary = Equibles.TestSupport.NativeListingSeed.ForStock(
            DbContext,
            obsolete,
            "OLD-B"
        );
        secondary.IsDirectoryListed = true;
        secondary.PriceHistoryBackfilled = true;
        var reference = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, obsolete, "REF");
        reference.IsDirectoryListed = true;
        reference.IsReferenceListed = true;
        reference.PriceHistoryBackfilled = true;
        var foreign = Equibles.TestSupport.NativeListingSeed.ForStock(
            DbContext,
            obsolete,
            "FOREIGN"
        );
        foreign.MarketCountryCode = "PT";
        foreign.IsDirectoryListed = true;
        foreign.PriceHistoryBackfilled = true;
        var exactPriceId = Guid.NewGuid();
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Id = exactPriceId,
                Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                    DbContext,
                    obsolete,
                    "REUSED"
                ),
                SourceTicker = "REUSED",
                Date = new DateOnly(2026, 8, 3),
                Open = 10m,
                High = 11m,
                Low = 9m,
                Close = 10m,
                AdjustedClose = 10m,
                Volume = 1_000,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // SEC returns ONE company: a brand-new CIK that wants the REUSED ticker.
        // The obsolete CIK is not in the feed → its row is removed; the new one
        // takes the ticker.
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns(
                new List<CompanyInfo>
                {
                    new()
                    {
                        Cik = "0000000111",
                        Name = "Acquirer Inc.",
                        Tickers = ["REUSED"],
                        EntityType = "operating",
                    },
                }
            );

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIdentityManager),
                new EquityIdentityManager(
                    new EquityIssuerRepository(DbContext),
                    Substitute.For<IBus>()
                )
            ),
            (typeof(EquiblesFinancialDbContext), DbContext)
        );

        var sut = new CompanySyncService(
            scopeFactory,
            secEdgarClient,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );

        await sut.SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var stocks = await verify.Set<EquityIssuer>().AsNoTracking().ToListAsync();
        stocks.Should().HaveCount(2, "ticker reuse must not erase historical identities");
        stocks
            .Should()
            .ContainSingle(stock => stock.Cik == "0000000111" && stock.Presentation.Listing.Active);
        EquityIssuer retired = stocks
            .Should()
            .ContainSingle(stock => stock.Cik == "0000000999" && !stock.Presentation.Listing.Active)
            .Subject;
        retired
            .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
            .Where(nativeListing =>
                nativeListing.MarketCountryCode == "US"
                && !nativeListing.IsReferenceListed
                && nativeListing.PriceHistoryBackfilled
            )
            .Select(nativeListing => nativeListing.Ticker)
            .ToList()
            .Should()
            .BeEmpty();
        retired.Presentation.Listing.HistoricalPriceBackfillAttemptedAt.Should().BeNull();
        var retainedListings = await verify
            .Set<EquityListing>()
            .Where(row => row.Security.EquityIssuerId == obsolete.Id)
            .ToListAsync();
        retainedListings.Single(row => row.Id == secondary.Id).Active.Should().BeFalse();
        retainedListings.Single(row => row.Id == secondary.Id).IsDirectoryListed.Should().BeFalse();
        var retainedReference = retainedListings.Single(row => row.Id == reference.Id);
        retainedReference.Active.Should().BeTrue();
        retainedReference.IsDirectoryListed.Should().BeFalse();
        retainedReference.IsReferenceListed.Should().BeTrue();
        retainedReference.PriceHistoryBackfilled.Should().BeTrue();
        var retainedForeign = retainedListings.Single(row => row.Id == foreign.Id);
        retainedForeign.Active.Should().BeTrue();
        retainedForeign.IsDirectoryListed.Should().BeTrue();
        retainedForeign.PriceHistoryBackfilled.Should().BeTrue();
        stocks.Should().OnlyContain(stock => stock.Presentation.Listing.Ticker == "REUSED");
        (await verify.Set<EquityDailyStockPrice>().AsNoTracking().ToListAsync())
            .Should()
            .ContainSingle("retiring a listing must preserve its exact historical prices");
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_TickerHeldByReferenceOwner_PreservesOwnerAndHistory()
    {
        EquityIssuer referenceOwner = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "REUSED",
            Name: "Reference-owned ETF",
            ReferenceTickers: ["REUSED"]
        );
        var exactPriceId = Guid.NewGuid();
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Id = exactPriceId,
                Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                    DbContext,
                    referenceOwner,
                    "REUSED"
                ),
                SourceTicker = "REUSED",
                Date = new DateOnly(2026, 8, 3),
                Open = 10m,
                High = 11m,
                Low = 9m,
                Close = 10m,
                AdjustedClose = 10m,
                Volume = 1_000,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns([
                new CompanyInfo
                {
                    Cik = "0000000111",
                    Name = "Incoming SEC Company",
                    Tickers = ["REUSED"],
                    EntityType = "operating",
                },
            ]);

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (
                typeof(EquityIdentityManager),
                new EquityIdentityManager(
                    new EquityIssuerRepository(DbContext),
                    Substitute.For<IBus>()
                )
            ),
            (typeof(EquiblesFinancialDbContext), DbContext)
        );
        var sut = new CompanySyncService(
            scopeFactory,
            secEdgarClient,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );

        await sut.SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        EquityIssuer stock = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        stock.Id.Should().Be(referenceOwner.Id);
        stock.Cik.Should().Be("0000000999");
        stock
            .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
            .Where(nativeListing =>
                nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
            )
            .Select(nativeListing => nativeListing.Ticker)
            .ToList()
            .Should()
            .Equal("REUSED");
        (await verify.Set<EquityDailyStockPrice>().AsNoTracking().SingleAsync())
            .Id.Should()
            .Be(exactPriceId);
    }
}
