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
        var succession = await verify.Set<EquityIssuerSuccession>().SingleAsync();
        succession.ReleasedCusip.Should().Be("G16252101");
        succession.ReleasedIsin.Should().Be("BMG162521014");
        (await verify.Set<BackfillState>().AnyAsync(state => state.Name == Cursor))
            .Should()
            .BeTrue("the adoption recorded itself, so the repair finds nothing");
    }

    // Finding: a fails-to-deliver write takes the CUSIP lock, then the issuer row. The adoption takes
    // them in the same order, so the writer gets the row while the adoption waits, and both finish.
    [Fact]
    public async Task AnAdoption_WaitsForTheCusipLockBeforeTheIssuerRow_SoACusipWriterNeverDeadlocks()
    {
        var incumbent = Seed("BIP", PredecessorCik, null);
        DbContext.Add(Span(PredecessorCik, "BIP", Today.AddDays(-45), Today.AddDays(-1)));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var edgar = Feed("BIP");
        edgar.GetCompanyMetadata(SuccessorCik).Returns(SuccessorMetadata(Today.AddDays(-3)));

        await using var writer = Fixture.CreateDbContext();
        await using (var transaction = await writer.Database.BeginTransactionAsync())
        {
            await writer.Database.ExecuteSqlRawAsync(CusipLockSql);
            var sync = Task.Run(() => Sut(edgar).SyncCompaniesFromSecApi());
            await WaitForCusipLockWaiter();
            await writer.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '10s'");
            await writer.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"EquityIssuer\" WHERE \"Id\" = {incumbent.Id} FOR NO KEY UPDATE"
            );
            await transaction.CommitAsync();
            await sync;
        }

        await using var verify = Fixture.CreateDbContext();
        var issuer = await verify.Set<EquityIssuer>().SingleAsync();
        issuer.Cik.Should().Be(SuccessorCik);
        AssertReleased(issuer.Presentation.Listing.Security);
    }

    // Finding: the fails lane proves the successor's CUSIP while the repair waits for the CUSIP lock.
    // The repair decides only under that lock, so it sees the replacement and keeps the new CUSIP.
    [Fact]
    public async Task TheRepair_DecidesUnderTheCusipLock_AndKeepsACusipProvenWhileItWaited()
    {
        var handover = Today.AddDays(-17);
        var carried = Seed("BIP", SuccessorCik, PredecessorCik);
        DbContext.AddRange(
            Span(PredecessorCik, "BIP", handover.AddDays(-30), handover),
            Span(SuccessorCik, "BIP", handover, Today.AddDays(-1))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var edgar = Feed("BIP");
        edgar.GetCompanyMetadata(SuccessorCik).Returns(SuccessorMetadata(handover.AddDays(-2)));
        var securityId = carried.Presentation.Listing.EquitySecurityId;

        await using var writer = Fixture.CreateDbContext();
        await using (var transaction = await writer.Database.BeginTransactionAsync())
        {
            await writer.Database.ExecuteSqlRawAsync(CusipLockSql);
            var sync = Task.Run(() => Sut(edgar).SyncCompaniesFromSecApi());
            await WaitForCusipLockWaiter();
            await writer.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"EquitySecurity\" SET \"Cusip\" = 'G1625A107' WHERE \"Id\" = {securityId}"
            );
            writer.Add(
                new EquityIssuerCusipAlias { EquityIssuerId = carried.Id, Cusip = "G16252101" }
            );
            await writer.SaveChangesAsync();
            await transaction.CommitAsync();
            await sync;
        }

        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<EquitySecurity>().SingleAsync(row => row.Id == securityId))
            .Cusip.Should()
            .Be("G1625A107");
        (await verify.Set<EquityIssuerSuccession>().SingleAsync()).ReleasedCusip.Should().BeNull();
    }

    private const string CusipLockSql = "SELECT pg_advisory_xact_lock(1163282519, 7456)";

    // The sync is parked on the CUSIP identity lock the test's writer holds.
    private async Task WaitForCusipLockWaiter()
    {
        await using var probe = Fixture.CreateDbContext();
        for (var attempt = 0; attempt < 600; attempt++)
        {
            var waiting = await probe
                .Database.SqlQueryRaw<int>(
                    "SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND classid = 1163282519 AND objid = 7456 AND NOT granted"
                )
                .SingleAsync();
            if (waiting > 0)
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException("The sync never waited for the CUSIP identity lock.");
    }

    private static CompanyMetadata SuccessorMetadata(DateOnly filedOn) =>
        new()
        {
            Cik = SuccessorCik,
            FilerCik = SuccessorCik,
            Name = "Brookfield Infrastructure Partners Inc.",
            EntityType = "operating",
            SuccessorRegistration = new SuccessorRegistration(
                "8-K12B",
                filedOn,
                "0001104659-26-130000"
            ),
        };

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

        var edgar = Feed("BIP", "NAVI");
        edgar
            .GetCompanyMetadata(Arg.Any<string>())
            .Returns(SuccessorMetadata(handover.AddDays(-2)));

        await Sut(edgar).SyncCompaniesFromSecApi();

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
