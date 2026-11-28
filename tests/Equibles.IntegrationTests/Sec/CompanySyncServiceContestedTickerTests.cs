using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.FinancialFacts.Data.Models;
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
/// A ticker two issuers' active listings hold resolves toward the issuer whose own 12(b) covers register
/// it: SEC's directory listing a bank's renamed symbol does not take it from the trust that trades under it,
/// and a REIT's operating partnership that SEC no longer lists gives the REIT's preferred back.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CompanySyncServiceContestedTickerTests : ParadeDbMcpTestBase
{
    private const string BankCommon = "Common Stock, par value $5.00 per share";

    public CompanySyncServiceContestedTickerTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task SyncCompaniesFromSecApi_DirectoryRevivesASymbolTheCoversMovedAway_LeavesItToTheTrust()
    {
        EquityIssuer bank = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001516912",
            Ticker: "OBK",
            Name: "Origin Bancorp, Inc.",
            SecondaryTickers: ["OBNK"]
        );
        EquityIssuer trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0002042444",
            Ticker: "OBNK",
            Name: "Osprey BONK Trust"
        );
        DbContext.AddRange(bank, trust);
        DbContext.AddRange(
            Registration(bank, "OBNK", BankCommon, new DateOnly(2023, 5, 11)),
            Registration(bank, "OBK", BankCommon, new DateOnly(2026, 11, 16))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0001516912",
                        Name = "Origin Bancorp, Inc.",
                        Tickers = ["OBK", "OBNK"],
                        EntityType = "operating",
                    }
                )
            )
            .SyncCompaniesFromSecApi();

        var obnk = await ListingsOf("OBNK");
        obnk.Should()
            .ContainSingle(row => row.IssuerId == bank.Id && !row.Active && !row.IsDirectoryListed);
        obnk.Should().ContainSingle(row => row.IssuerId == trust.Id && row.Active);
    }

    [Fact]
    public async Task SyncCompaniesFromSecApi_DepartedPartnershipHoldsTheReitsPreferred_WithdrawsThePartnershipsClaim()
    {
        EquityIssuer reit = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001301236",
            Ticker: "SOHON",
            Name: "Sotherly Hotels Inc.",
            SecondaryTickers: ["SOHOB"]
        );
        EquityIssuer partnership = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001313536",
            Ticker: "SOHOB",
            Name: "Sotherly Hotels LP"
        );
        DbContext.AddRange(reit, partnership);
        DbContext.AddRange(
            Registration(reit, "SOHOB", "8.0% Series B Preferred Stock", new DateOnly(2026, 4, 15)),
            Registration(reit, "SOHON", "8.25% Series D Preferred Stock", new DateOnly(2026, 4, 15))
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Neither Sotherly CIK is in SEC's directory any more.
        await BuildService(
                Feed(
                    new CompanyInfo
                    {
                        Cik = "0000320193",
                        Name = "Apple Inc.",
                        Tickers = ["AAPL"],
                        EntityType = "operating",
                    }
                )
            )
            .SyncCompaniesFromSecApi();

        var sohob = await ListingsOf("SOHOB");
        sohob
            .Should()
            .ContainSingle(row =>
                row.IssuerId == partnership.Id && !row.Active && !row.IsDirectoryListed
            );
        sohob
            .Should()
            .ContainSingle(row => row.IssuerId == reit.Id && row.Active && row.IsDirectoryListed);
    }

    private static IssuerSecurityRegistration Registration(
        EquityIssuer issuer,
        string symbol,
        string title,
        DateOnly filed
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            TradingSymbol = symbol,
            Title = title,
            AccessionNumber = $"{issuer.Cik}-{filed:yy}-000001",
            FiledDate = filed,
        };

    private static ISecEdgarClient Feed(params CompanyInfo[] companies)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client.GetActiveCompanies().Returns(companies.ToList());
        return client;
    }

    private async Task<List<(Guid IssuerId, bool Active, bool IsDirectoryListed)>> ListingsOf(
        string ticker
    )
    {
        await using var verify = Fixture.CreateDbContext();
        var rows = await verify
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing => listing.Ticker == ticker)
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.Active,
                listing.IsDirectoryListed,
            })
            .ToListAsync();
        return rows.Select(row => (row.EquityIssuerId, row.Active, row.IsDirectoryListed)).ToList();
    }

    private CompanySyncService BuildService(ISecEdgarClient secEdgarClient)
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
            Substitute.For<IBus>()
        );
    }
}
