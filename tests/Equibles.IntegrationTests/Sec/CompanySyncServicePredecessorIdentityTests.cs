using Equibles.CommonStocks.BusinessLogic;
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
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The successor adoption and the one-time repair release the predecessor's CUSIP, ISIN and kind
/// under PostgreSQL's identity locks and row locks, which the in-memory provider skips.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServicePredecessorIdentityTests : ParadeDbMcpTestBase
{
    private const string PredecessorCik = "1406234";
    private const string SuccessorCik = "2155396";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    public CompanySyncServicePredecessorIdentityTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task AnAdoption_ReleasesThePredecessorsIdentityInTheSameWrite()
    {
        var incumbent = Seed("BIP", PredecessorCik, null);
        DbContext.Add(Span(PredecessorCik, "BIP", Today.AddDays(-45), Today.AddDays(-1)));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var edgar = Feed("BIP");
        edgar
            .GetCompanyMetadata(SuccessorCik)
            .Returns(
                new CompanyMetadata
                {
                    Cik = SuccessorCik,
                    FilerCik = SuccessorCik,
                    Name = "Brookfield Infrastructure Partners Inc.",
                    EntityType = "operating",
                    SuccessorRegistration = new SuccessorRegistration(
                        "8-K12B",
                        Today.AddDays(-3),
                        "0001104659-26-130000"
                    ),
                }
            );

        await Sut(edgar).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().SingleAsync();
        issuer.Id.Should().Be(incumbent.Id);
        issuer.Cik.Should().Be(SuccessorCik);
        AssertReleased(issuer.Presentation.Listing.Security);
        (await verify.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be("G16252101");
        (await verify.Set<BackfillState>().AnyAsync(state => state.Name == Cursor))
            .Should()
            .BeTrue("the adoption's own alias postdates the handover, so the repair finds nothing");
    }

    [Fact]
    public async Task TheRepair_ReleasesAnEarlierAdoption_AndKeepsOneWhoseCusipMovedSince()
    {
        var handover = Today.AddDays(-17);
        var carried = Seed("BIP", SuccessorCik, PredecessorCik);
        var moved = Seed("NAVI", "2152623", "1593538");
        moved.Presentation.Listing.Security.Cusip = "63943R108";
        moved.Presentation.Listing.Security.Isin = "US63943R1086";
        DbContext.AddRange(
            Span(PredecessorCik, "BIP", handover.AddDays(-30), handover),
            Span(SuccessorCik, "BIP", handover, Today.AddDays(-1)),
            Span("1593538", "NAVI", handover.AddDays(-30), handover),
            Span("2152623", "NAVI", handover, Today.AddDays(-1)),
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = moved.Id,
                Cusip = "63938C108",
                CreationTime = DateTime.UtcNow.AddDays(-2),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await Sut(Feed("BIP", "NAVI")).SyncCompaniesFromSecApi();

        await using var verify = Fixture.CreateDbContext();
        var issuers = await verify.Set<EquityIssuer>().ToListAsync();
        AssertReleased(
            issuers.Single(issuer => issuer.Id == carried.Id).Presentation.Listing.Security
        );
        var kept = issuers.Single(issuer => issuer.Id == moved.Id).Presentation.Listing.Security;
        kept.Cusip.Should().Be("63943R108");
        kept.Isin.Should().Be("US63943R1086");
        kept.SecurityType.Should().Be(EquitySecurityKind.TrustUnit);
        (await verify.Set<EquityIssuerCusipAlias>().Select(alias => alias.Cusip).ToListAsync())
            .Should()
            .BeEquivalentTo(["G16252101", "63938C108"]);
        (await verify.Set<BackfillState>().AnyAsync(state => state.Name == Cursor))
            .Should()
            .BeTrue();
    }

    private static string Cursor => CompanySyncService.PredecessorIdentityReleaseCursor;

    private static void AssertReleased(EquitySecurity security)
    {
        security.Cusip.Should().BeNull();
        security.Isin.Should().BeNull();
        security.SecurityType.Should().Be(EquitySecurityKind.Unknown);
    }

    // A US line still holding the limited partnership's CINS, the ISIN numbered after it and the
    // kind Toronto stated for its units.
    private EquityIssuer Seed(string ticker, string cik, string predecessorCik)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: cik,
            Ticker: ticker,
            Name: ticker,
            Website: "https://www.example.com",
            SecondaryCiks: predecessorCik == null ? null : [predecessorCik],
            Cusip: "G16252101",
            Isin: "BMG162521014"
        );
        issuer.Presentation.Listing.Security.SecurityType = EquitySecurityKind.TrustUnit;
        DbContext.Add(issuer);
        return issuer;
    }

    private static SecTickerDirectoryObservation Span(
        string cik,
        string ticker,
        DateOnly first,
        DateOnly last
    ) =>
        new()
        {
            Cik = cik,
            Ticker = ticker,
            Exchange = "NYSE",
            FirstObservedOn = first,
            LastObservedOn = last,
        };

    private static ISecEdgarClient Feed(params string[] tickers)
    {
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetActiveCompanies()
            .Returns(
                tickers
                    .Select(ticker => new CompanyInfo
                    {
                        Cik = ticker == "NAVI" ? "2152623" : SuccessorCik,
                        Name = ticker,
                        Tickers = [ticker],
                        EntityType = "operating",
                    })
                    .ToList()
            );
        return edgar;
    }

    private CompanySyncService Sut(ISecEdgarClient edgar) =>
        new(
            ServiceScopeSubstitute.Create(
                (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
                (
                    typeof(EquityIdentityManager),
                    new EquityIdentityManager(
                        new EquityIssuerRepository(DbContext),
                        Substitute.For<IBus>()
                    )
                ),
                (typeof(BackfillStateRepository), new BackfillStateRepository(DbContext)),
                (typeof(EquiblesFinancialDbContext), DbContext)
            ),
            edgar,
            Options.Create(new WorkerOptions { TickersToSync = [] }),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );
}
