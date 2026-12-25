using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.CommonStocks;

// Contract: on a market where a preferred share never presents its company, the directory's first row is not made the
// company's main listing when it is one.
[Collection(HistoricalEquityDbCollection.Name)]
public class EquityPreferredShareImportTests(HistoricalEquityDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task ImportListing_PreferredShareSeenFirst_LeavesThePresentationToTheOrdinaryShare()
    {
        await using var services = new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .BuildServiceProvider();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        await importer.ImportListing(Row("ABC-PR-A", EquitySecurityKind.PreferredShare));
        (await DbContext.Set<EquityIssuerPresentation>().CountAsync()).Should().Be(0);

        await importer.ImportListing(Row("ABC", EquitySecurityKind.OrdinaryShare));
        var presented = await DbContext
            .Set<EquityIssuerPresentation>()
            .Select(row => row.Listing.Ticker)
            .ToListAsync();
        presented.Should().Equal("ABC");
    }

    private static EquityDirectoryListingInput Row(string ticker, EquitySecurityKind kind) =>
        new()
        {
            Source = "venue-directory",
            SourceIssuerIdentifier = "company:1",
            SourceSecurityIdentifier = "security:" + ticker,
            SourceListingIdentifier = "listing:" + ticker,
            IssuerName = "Abc Corp",
            SecurityType = kind,
            Ticker = ticker,
            MarketIdentifierCode = "XTSE",
            MarketCountryCode = "CA",
            TradingCurrency = "CAD",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/venue/directory",
            PayloadJson = "{}",
        };
}
