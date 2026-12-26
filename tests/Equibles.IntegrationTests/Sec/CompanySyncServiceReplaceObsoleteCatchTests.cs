using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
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
/// Completes the ticker-reuse pins: retiring the obsolete holder and creating its
/// replacement run in one directory-write transaction, so when <c>CommonStockManager.Create</c>
/// fails validation (empty Name), the catch arm rolls back the retirement, logs and reports
/// rather than rethrowing — preserving the incumbent and keeping the sync alive.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceReplaceObsoleteCatchTests : ParadeDbMcpTestBase
{
    public CompanySyncServiceReplaceObsoleteCatchTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task SyncCompaniesFromSecApi_ReplacementFailsValidation_RetainsInactiveIdentity()
    {
        EquityIssuer obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "REUSED",
            Name: "Defunct Old Inc."
        );
        DbContext.Add(obsolete);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // New CIK (not in feed-scoped existing set) wants REUSED. The obsolete
        // holder's own CIK is absent from the feed → replace path. The new
        // company has an empty Name → Create throws inside the shared transaction,
        // rolling back the retirement and exercising the catch arm.
        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetActiveCompanies()
            .Returns(
                new List<CompanyInfo>
                {
                    new()
                    {
                        Cik = "0000000111",
                        Name = "",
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
        EquityIssuer retained = stocks.Should().ContainSingle().Which;
        retained.Cik.Should().Be(obsolete.Cik);
        retained.Presentation.Listing.Ticker.Should().Be(obsolete.Presentation.Listing.Ticker);
        retained.Presentation.Listing.Active.Should().BeTrue();
    }
}
