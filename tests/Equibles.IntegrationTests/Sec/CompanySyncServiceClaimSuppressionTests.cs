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

        var repository = new EquityIssuerRepository(verify);
        var resolvedSurviving = await repository.GetUsByTicker("CUR.R");
        resolvedSurviving.Should().NotBeNull();
        resolvedSurviving.Id.Should().Be(current.Id);
        UsEquityDirectory.MainLine(resolvedSurviving).Ticker.Should().Be("CUR.R");
        (await repository.GetUsByTicker("CUR")).Should().BeNull();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_UpdateExistingCollision_SuppressionAppearsUnderLock_DoesNotRetireCollidingIncumbent()
    {
        var incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "NEW",
            Name: "Departed Incumbent Corp",
            PriceHistoryBackfilledTickers: ["NEW"],
            Website: "https://incumbent.example"
        );
        var updating = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "OLD",
            Name: "Updating Corp",
            Website: "https://updating.example"
        );
        DbContext.AddRange(incumbent, updating);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Pre-selection allows NEW; inside BeginDirectoryIdentityWrite NEW becomes suppressed.
        var suppression = new FakeTickerSuppression(call =>
            call == 1 ? [] : [new SuppressedCompanyTicker(updating.Id, "NEW")]
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Renamed Updating Corp",
                        Tickers = ["NEW"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var issuers = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .ToDictionaryAsync(row => row.Id);

        var savedIncumbent = issuers[incumbent.Id];
        var incumbentMain = UsEquityDirectory.MainLine(savedIncumbent);
        incumbentMain.Ticker.Should().Be("NEW");
        incumbentMain.Active.Should().BeTrue();
        incumbentMain.IsDirectoryListed.Should().BeTrue();
        incumbentMain.PriceHistoryBackfilled.Should().BeTrue();

        var savedUpdating = issuers[updating.Id];
        savedUpdating.Name.Should().Be("Updating Corp");
        UsEquityDirectory.MainLine(savedUpdating).Ticker.Should().Be("OLD");
        UsEquityDirectory.MainLine(savedUpdating).Active.Should().BeTrue();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_UpdateExistingCollision_SuppressionThrowsUnderLock_FailsClosedWithoutRetiringCollidingIncumbent()
    {
        var incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "NEW",
            Name: "Departed Incumbent Corp",
            PriceHistoryBackfilledTickers: ["NEW"],
            Website: "https://incumbent.example"
        );
        var updating = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "OLD",
            Name: "Updating Corp",
            Website: "https://updating.example"
        );
        DbContext.AddRange(incumbent, updating);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(call =>
            call == 2 ? throw new InvalidOperationException("suppression store unavailable") : []
        );
        var sut = BuildService(
            Feed(
                new CompanyInfo
                {
                    Cik = "0001000001",
                    Name = "Renamed Updating Corp",
                    Tickers = ["NEW"],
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
        var issuers = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .ToDictionaryAsync(row => row.Id);

        var savedIncumbent = issuers[incumbent.Id];
        var incumbentMain = UsEquityDirectory.MainLine(savedIncumbent);
        incumbentMain.Ticker.Should().Be("NEW");
        incumbentMain.Active.Should().BeTrue();
        incumbentMain.IsDirectoryListed.Should().BeTrue();
        incumbentMain.PriceHistoryBackfilled.Should().BeTrue();

        var savedUpdating = issuers[updating.Id];
        savedUpdating.Name.Should().Be("Updating Corp");
        UsEquityDirectory.MainLine(savedUpdating).Ticker.Should().Be("OLD");
        UsEquityDirectory.MainLine(savedUpdating).Active.Should().BeTrue();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_ReplaceObsolete_ExistingIssuerSuppressionAppearsUnderLock_DoesNotRetireObsoleteIncumbent()
    {
        var obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "REUSED",
            Name: "Obsolete Holder Corp",
            PriceHistoryBackfilledTickers: ["REUSED"],
            Website: "https://obsolete.example"
        );
        DbContext.Add(obsolete);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        Guid concurrentIssuerId = Guid.Empty;
        var suppression = new AsyncFakeTickerSuppression(async call =>
        {
            if (call == 1)
            {
                // Simulates another writer inserting an issuer row for incoming CIK 0001000001
                // after BuildSyncState snapshot ExistingStocks, before ReplaceObsoleteStock locks.
                await using var concurrentDb = Fixture.CreateDbContext();
                var concurrentIssuer = Equibles.TestSupport.EquityIssuerSeed.Create(
                    Cik: "0001000001",
                    Ticker: "OTHER",
                    Name: "Concurrent Incoming Corp",
                    Active: false
                );
                UsEquityDirectory.MainLine(concurrentIssuer).IsDirectoryListed = false;
                concurrentIssuerId = concurrentIssuer.Id;
                concurrentDb.Add(concurrentIssuer);
                await concurrentDb.SaveChangesAsync();
                return [];
            }

            return [new SuppressedCompanyTicker(concurrentIssuerId, "REUSED")];
        });

        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Incoming Replacement Corp",
                        Tickers = ["REUSED"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var savedObsolete = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync(row => row.Id == obsolete.Id);
        var obsoleteMain = UsEquityDirectory.MainLine(savedObsolete);
        obsoleteMain.Ticker.Should().Be("REUSED");
        obsoleteMain.Active.Should().BeTrue();
        obsoleteMain.IsDirectoryListed.Should().BeTrue();
        obsoleteMain.PriceHistoryBackfilled.Should().BeTrue();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_ReplaceObsolete_SuppressionThrowsUnderLock_FailsClosedWithoutRetiringObsoleteIncumbent()
    {
        var obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "REUSED",
            Name: "Obsolete Holder Corp",
            PriceHistoryBackfilledTickers: ["REUSED"],
            Website: "https://obsolete.example"
        );
        DbContext.Add(obsolete);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var suppression = new FakeTickerSuppression(call =>
            call == 2 ? throw new InvalidOperationException("suppression store unavailable") : []
        );
        var sut = BuildService(
            Feed(
                new CompanyInfo
                {
                    Cik = "0001000001",
                    Name = "Incoming Replacement Corp",
                    Tickers = ["REUSED"],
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
        var saved = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync();
        saved.Id.Should().Be(obsolete.Id);
        var mainLine = UsEquityDirectory.MainLine(saved);
        mainLine.Ticker.Should().Be("REUSED");
        mainLine.Active.Should().BeTrue();
        mainLine.IsDirectoryListed.Should().BeTrue();
        mainLine.PriceHistoryBackfilled.Should().BeTrue();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_SecondarySuppressionLiftsUnderDirectoryLock_KeepsSecondaryActive()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "MAIN",
            Name: "Acme Corp",
            SecondaryTickers: ["MAIN.B"],
            Website: "https://acme.example"
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Pre-selection suppresses MAIN.B; by the time UpdateExistingStock holds the directory
        // lock, the suppression lifted, so MAIN.B must stay active and directory-listed.
        var suppression = new FakeTickerSuppression(call =>
            call == 1 ? [new SuppressedCompanyTicker(issuer.Id, "MAIN-B")] : []
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Acme Corp",
                        Tickers = ["MAIN", "MAIN.B"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync();
        var listings = saved
            .Securities.SelectMany(security => security.Listings)
            .ToDictionary(listing => listing.Ticker);
        listings["MAIN"].Active.Should().BeTrue();
        listings["MAIN"].IsDirectoryListed.Should().BeTrue();
        listings["MAIN.B"].Active.Should().BeTrue();
        listings["MAIN.B"].IsDirectoryListed.Should().BeTrue();
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_PrimarySuppressionLiftsUnderDirectoryLock_DefersWithoutRetiringCollidingIncumbent()
    {
        var incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "SECOND",
            Name: "Departed Second Holder",
            Website: "https://second.example"
        );
        var updating = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "OLD",
            Name: "Acme Corp",
            Website: "https://acme.example"
        );
        DbContext.AddRange(incumbent, updating);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Call 1 suppresses FIRST so pre-selection picks SECOND (colliding with incumbent).
        // Call 2 under the lock lifts FIRST, changing primary selection to FIRST != SECOND -> defer!
        var suppression = new FakeTickerSuppression(call =>
            call == 1 ? [new SuppressedCompanyTicker(updating.Id, "FIRST")] : []
        );
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001000001",
                        Name = "Renamed Acme Corp",
                        Tickers = ["FIRST", "SECOND"],
                        EntityType = "operating",
                    }
                ),
                suppression
            )
            .SyncCompaniesFromSecApi();

        suppression.Calls.Should().BeGreaterThanOrEqualTo(2);
        await using var verify = Fixture.CreateDbContext();
        var issuers = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .ToDictionaryAsync(row => row.Id);
        UsEquityDirectory.MainLine(issuers[incumbent.Id]).Active.Should().BeTrue();
        UsEquityDirectory.MainLine(issuers[updating.Id]).Ticker.Should().Be("OLD");
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_SuccessorAdoptionWithSuppressedBackfilledSecondary_DeactivatesAndResetsBackfillCompletion()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var incumbent = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "MAIN",
            Name: "Incumbent Corp",
            SecondaryTickers: ["MAIN.B"],
            PriceHistoryBackfilledTickers: ["MAIN", "MAIN.B"],
            Website: "https://incumbent.example"
        );
        var secondary = incumbent
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "MAIN.B");
        secondary.HistoricalPriceBackfillAttemptedAt = new DateTime(
            2026,
            12,
            1,
            0,
            0,
            0,
            DateTimeKind.Utc
        );
        DbContext.Add(incumbent);
        DbContext.Add(
            new SecTickerDirectoryObservation
            {
                Cik = "1000001",
                Ticker = "MAIN",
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
                Tickers = ["MAIN", "MAIN.B"],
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

        var suppression = new FakeTickerSuppression(_ =>
            [new SuppressedCompanyTicker(incumbent.Id, "MAIN-B")]
        );
        await BuildService(client, suppression).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<EquityIssuer>()
            .Include(row => row.Presentation)
                .ThenInclude(row => row.Listing)
            .Include(row => row.Securities)
                .ThenInclude(row => row.Listings)
            .SingleAsync();
        saved.Cik.Should().Be("0002000002");
        saved.SecondaryCiks.Should().Contain("0001000001");
        var listings = saved
            .Securities.SelectMany(security => security.Listings)
            .ToDictionary(listing => listing.Ticker);
        listings["MAIN"].Active.Should().BeTrue();
        listings["MAIN"].IsDirectoryListed.Should().BeTrue();
        listings["MAIN.B"].Active.Should().BeFalse();
        listings["MAIN.B"].IsDirectoryListed.Should().BeFalse();
        listings["MAIN.B"].PriceHistoryBackfilled.Should().BeFalse();
        listings["MAIN.B"].HistoricalPriceBackfillAttemptedAt.Should().BeNull();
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

    private sealed class AsyncFakeTickerSuppression(
        Func<int, Task<IReadOnlyCollection<SuppressedCompanyTicker>>> onCall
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
            return onCall(call);
        }
    }
}
