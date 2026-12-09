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

/// <summary>
/// AGRH's shape: the reference sync re-presented a fund trust by another product once the series
/// behind its presentation ended, while SEC's company directory still lists the closed fund's
/// ticker first. The company sync must not present or reactivate that ticker again.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceEndedFundTickerTests : ParadeDbMcpTestBase
{
    private const string TrustCik = "0001524513";

    public CompanySyncServiceEndedFundTickerTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task EndedSeriesTicker_SecListsItFirst_KeepsTheTrustPresentedByItsLiveProduct()
    {
        var trust = SeedTrust(closedListingActive: false);
        await SeedSeries(trust.Id, final: true);

        await BuildSut(["AGRH", "CMDY"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer.Presentation.Listing.Ticker.Should().Be("CMDY");
        var closed = issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "AGRH");
        closed.Active.Should().BeFalse();
        closed.DelistedOn.Should().Be(new DateOnly(2026, 8, 12));
        closed.IsDirectoryListed.Should().BeFalse();
    }

    [Fact]
    public async Task SeriesFilesAgain_SecOrderPresentsItsTickerOnceMore()
    {
        var trust = SeedTrust(closedListingActive: false);
        await SeedSeries(trust.Id, final: false);

        await BuildSut(["AGRH", "CMDY"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer.Presentation.Listing.Ticker.Should().Be("AGRH");
        issuer.Presentation.Listing.Active.Should().BeTrue();
    }

    // SPAX's shape: the symbol still trades after its fund ended, so the reference sync holds the
    // listing live and the company sync leaves SEC's order alone.
    [Fact]
    public async Task EndedSeriesTickerStillTrading_IsLeftToTheReferenceSync()
    {
        var trust = SeedTrust(closedListingActive: true);
        await SeedSeries(trust.Id, final: true);

        await BuildSut(["CMDY", "AGRH"]).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().AsNoTracking().SingleAsync();
        issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "AGRH")
            .Active.Should()
            .BeTrue();
    }

    private EquityIssuer SeedTrust(bool closedListingActive)
    {
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: TrustCik,
            Ticker: "CMDY",
            Name: "Issuer",
            SecondaryTickers: closedListingActive ? ["AGRH"] : []
        );
        var closed = UsEquityDirectory.GetOrAddListing(trust, "AGRH");
        closed.Active = closedListingActive;
        closed.DelistedOn = closedListingActive ? null : new DateOnly(2026, 8, 12);
        DbContext.Add(trust);
        return trust;
    }

    private async Task SeedSeries(Guid issuerId, bool final)
    {
        var period = new DateOnly(2026, 7, 31);
        var filing = new NportFiling
        {
            EquityIssuerId = issuerId,
            AccessionNumber = "0001524513-26-000001",
            FilingDate = period.AddDays(55),
            ReportPeriodDate = period,
            ReportPeriodEnd = period,
            SeriesId = "S000076590",
            IsFinalFiling = final,
        };
        DbContext.Add(filing);
        DbContext.Add(
            new FundSeries
            {
                IdentityKey = $"cs:{issuerId}:S000076590",
                Slug = "fund-s000076590",
                EquityIssuerId = issuerId,
                SeriesId = "S000076590",
                SeriesName = "Interest Rate Hedged Fund",
                ClassTickers = ["AGRH"],
                LatestNportFilingId = filing.Id,
                LatestReportPeriodDate = period,
                LatestFilingDate = filing.FilingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private CompanySyncService BuildSut(List<string> tickers)
    {
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns(
                new List<CompanyInfo>
                {
                    new()
                    {
                        Cik = TrustCik,
                        Name = "Issuer",
                        Tickers = tickers,
                        EntityType = "other",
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
        return new CompanySyncService(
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
    }
}
