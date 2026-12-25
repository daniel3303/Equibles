using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceClaimSuppressionTests : ParadeDbMcpTestBase
{
    public CompanySyncServiceClaimSuppressionTests(ParadeDbFixture fixture)
        : base(fixture)
    {
        CompanySyncService.ClearBlankWebsiteMemoForTests();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_NoSuppressionPolicyRegistered_SyncsNormally()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "ACME",
            Name: "Acme Corp",
            Active: false,
            DelistedOn: new DateOnly(2025, 6, 1)
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Acme Corporation",
                        Tickers = ["ACME", "ACME.W"],
                        EntityType = "operating",
                    }
                )
            )
            .SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        saved.Name.Should().Be("Acme Corporation");
        var listings = saved
            .Securities.SelectMany(security => security.Listings)
            .OrderBy(listing => listing.Ticker)
            .ToList();
        listings
            .Select(listing => (listing.Ticker, listing.Active, listing.IsDirectoryListed))
            .Should()
            .Equal(("ACME", true, true), ("ACME.W", true, true));
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_SolePrimaryTickerSuppressed_SkipsCikWithoutReactivatingListing()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "SUPP",
            Name: "Acme Corp",
            Active: false,
            DelistedOn: new DateOnly(2025, 6, 1)
        );
        UsEquityDirectory.MainLine(issuer).IsDirectoryListed = false;
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(_ =>
            [new SuppressedCompanyTicker(issuer.Id, "SUPP")]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Renamed Acme Corp",
                        Tickers = ["SUPP"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        var listing = saved.Securities.SelectMany(security => security.Listings).Single();
        listing.Ticker.Should().Be("SUPP");
        listing.Active.Should().BeFalse();
        listing.IsDirectoryListed.Should().BeFalse();
        listing.DelistedOn.Should().Be(new DateOnly(2025, 6, 1));
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_FirstOfTwoTickersSuppressed_SelectsRemainingPrimaryAndOmitsSuppressed()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "SUPP",
            Name: "Acme Corp",
            Active: false
        );
        UsEquityDirectory.MainLine(issuer).IsDirectoryListed = false;
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(_ =>
            [new SuppressedCompanyTicker(issuer.Id, "supp")]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Acme Corp",
                        Tickers = ["SUPP", "KEEP"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        UsEquityDirectory.MainLine(saved).Ticker.Should().Be("KEEP");
        UsEquityDirectory.MainLine(saved).Active.Should().BeTrue();
        var suppressedListing = saved
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "SUPP");
        suppressedListing.Active.Should().BeFalse();
        suppressedListing.IsDirectoryListed.Should().BeFalse();
        (await verify.Set<EquityIssuerTickerAlias>().AnyAsync(alias => alias.Ticker == "SUPP"))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_SecondaryTickerSuppressed_NeitherCreatesNorReactivatesIt()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "MAIN",
            Name: "Acme Corp"
        );
        var retiredSecondary = UsEquityDirectory.GetOrAddListing(issuer, "MAIN.B");
        retiredSecondary.Active = false;
        retiredSecondary.IsDirectoryListed = false;
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(_ =>
            [
                new SuppressedCompanyTicker(issuer.Id, "MAIN-B"),
                new SuppressedCompanyTicker(issuer.Id, "MAIN.W"),
            ]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Acme Corp",
                        Tickers = ["MAIN", "MAIN.B", "MAIN.W"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        var listings = saved.Securities.SelectMany(security => security.Listings).ToList();
        listings.Should().NotContain(listing => listing.Ticker == "MAIN.W");
        var dotSecondary = listings.Single(listing => listing.Ticker == "MAIN.B");
        dotSecondary.Active.Should().BeFalse();
        dotSecondary.IsDirectoryListed.Should().BeFalse();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_PrimaryBecomesSuppressedUnderDirectoryLock_AbortsWithoutReactivatingOrCreating()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "OLD",
            Name: "Acme Corp",
            Website: "https://acme.example"
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Call 1 (pre-selection): empty; Call 2+ (inside BeginDirectoryIdentityWrite): suppressed.
        var suppression = new FakeTickerSuppression(call =>
            call == 1 ? [] : [new SuppressedCompanyTicker(issuer.Id, "SUPP")]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Renamed Acme Corp",
                        Tickers = ["SUPP"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        saved.Name.Should().Be("Acme Corp");
        var listings = saved.Securities.SelectMany(security => security.Listings).ToList();
        listings.Should().ContainSingle().Which.Ticker.Should().Be("OLD");
        listings.Should().NotContain(listing => listing.Ticker == "SUPP");
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_PrimaryBecomesSuppressedUnderSuccessorAdoptionLock_AbortsAdoption()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "SUPP",
            Name: "Incumbent Corp",
            Website: "https://incumbent.example"
        );
        DbContext.Add(incumbent);
        DbContext.Add(
            new SecTickerDirectoryObservation
            {
                Cik = "1000001",
                Ticker = "SUPP",
                Exchange = "NYSE",
                FirstObservedOn = today.AddDays(-30),
                LastObservedOn = today.AddDays(-1),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var client = Feed(
            new CompanyInfo
            {
                Cik = "0002000002",
                Name = "Successor Corp",
                Tickers = ["SUPP"],
                EntityType = "operating",
            }
        );
        client
            .GetCompanyMetadata("0002000002")
            .Returns(
                new CompanyMetadata
                {
                    Cik = "0002000002",
                    EntityType = "operating",
                    Exchanges = ["NYSE"],
                    SuccessorRegistration = new SuccessorRegistration(
                        "8-K12B",
                        today,
                        "0002000002-26-000001"
                    ),
                }
            );

        // Call 1 (pre-selection): empty; Call 2 (inside TryAdoptSuccessorCik lock): suppressed;
        // Call 3 (WithdrawSuppressedClaims + its lock revalidation): withdraws SUPP from incumbent.
        var suppression = new FakeTickerSuppression(call =>
            call == 1 ? [] : [new SuppressedCompanyTicker(incumbent.Id, "SUPP")]
        );
        await BuildService(client, suppression).SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var issuers = await verify.Set<EquityIssuer>().ToListAsync();
        var saved = issuers.Should().ContainSingle().Subject;
        saved.Cik.Should().Be("0001000001");
        saved.SecondaryCiks.Should().BeEmpty();
        var listing = saved.Securities.SelectMany(security => security.Listings).Single();
        listing.Active.Should().BeFalse();
        listing.IsDirectoryListed.Should().BeFalse();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_ActiveSuppressedDirectoryClaims_WithdrawsWithoutDelistingDateAndPreservesReferenceListed()
    {
        var current = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "CUR",
            Name: "Current Registrant",
            PriceHistoryBackfilledTickers: ["CUR", "CUR.R"]
        );
        var currentMain = UsEquityDirectory.MainLine(current);
        currentMain.HistoricalPriceBackfillAttemptedAt = new DateTime(
            2026,
            12,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        );
        var referenceLine = UsEquityDirectory.GetOrAddListing(current, "CUR.R");
        referenceLine.Active = true;
        referenceLine.IsDirectoryListed = true;
        referenceLine.IsReferenceListed = true;

        var departed = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000002",
            Ticker: "DEP",
            Name: "Departed Registrant",
            PriceHistoryBackfilledTickers: ["DEP"]
        );
        UsEquityDirectory.MainLine(departed).HistoricalPriceBackfillAttemptedAt = new DateTime(
            2026,
            12,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        );

        DbContext.AddRange(current, departed);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(_ =>
            [
                new SuppressedCompanyTicker(current.Id, "CUR"),
                new SuppressedCompanyTicker(current.Id, "CUR-R"),
                new SuppressedCompanyTicker(departed.Id, "DEP"),
            ]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Current Registrant",
                        Tickers = ["CUR", "CUR.R"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var listings = await verify
            .Set<EquityListing>()
            .AsNoTracking()
            .ToDictionaryAsync(listing => listing.Ticker);

        listings["CUR"].Active.Should().BeFalse();
        listings["CUR"].IsDirectoryListed.Should().BeFalse();
        listings["CUR"].PriceHistoryBackfilled.Should().BeFalse();
        listings["CUR"].HistoricalPriceBackfillAttemptedAt.Should().BeNull();
        listings["CUR"].DelistedOn.Should().BeNull();

        listings["DEP"].Active.Should().BeFalse();
        listings["DEP"].IsDirectoryListed.Should().BeFalse();
        listings["DEP"].PriceHistoryBackfilled.Should().BeFalse();
        listings["DEP"].HistoricalPriceBackfillAttemptedAt.Should().BeNull();
        listings["DEP"].DelistedOn.Should().BeNull();

        listings["CUR.R"].Active.Should().BeTrue();
        listings["CUR.R"].IsReferenceListed.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SyncCompaniesFromSecApi_SuppressionPolicyThrows_FailsClosedWithoutModifyingListings(
        int throwOnCall
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "ACME",
            Name: "Acme Corp",
            Website: "https://acme.example"
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(call =>
            call == throwOnCall
                ? throw new InvalidOperationException("suppression store unavailable")
                : []
        );
        var sut = BuildService(
            Feed(
                new CompanyInfo
                {
                    Cik = "0001000001",
                    Name = "Renamed Acme Corp",
                    Tickers = ["ACME", "ACME.W"],
                    EntityType = "operating",
                }
            ),
            suppression
        );

        var act = () => sut.SyncCompaniesFromSecApi();

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("suppression store unavailable");

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<EquityIssuer>().SingleAsync();
        saved.Name.Should().Be("Acme Corp");
        var listings = saved.Securities.SelectMany(security => security.Listings).ToList();
        listings.Should().ContainSingle().Which.Ticker.Should().Be("ACME");
        listings[0].Active.Should().BeTrue();
    }

    private static ISecEdgarClient Feed(params CompanyInfo[] companies)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client.GetActiveCompanies().Returns(companies.ToList());
        return client;
    }

    private CompanySyncService BuildService(
        ISecEdgarClient secEdgarClient,
        params ISecCompanyTickerSuppression[] suppressions
    )
    {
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

        return new CompanySyncService(
            scopeFactory,
            secEdgarClient,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>(),
            suppressions
        );
    }

    private sealed class FakeTickerSuppression(
        Func<int, IReadOnlyCollection<SuppressedCompanyTicker>> onCall
    ) : ISecCompanyTickerSuppression
    {
        private int _calls;

        public int Calls => _calls;

        public Task<IReadOnlyCollection<SuppressedCompanyTicker>> GetSuppressedClaims(
            DbContext dbContext,
            CancellationToken cancellationToken
        )
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(onCall(call));
        }
    }
}
