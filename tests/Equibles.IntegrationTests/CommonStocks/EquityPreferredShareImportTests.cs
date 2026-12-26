using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.CommonStocks;

// A preferred share excluded by its market can neither open a presentation nor inherit one on reissue.
[Collection(ParadeDbCollection.Name)]
public class EquityPreferredShareImportTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task ImportListing_PreferredShareSeenFirst_LeavesThePresentationToTheOrdinaryShare()
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();

        await importer.ImportListing(Row("ABC-PR-A", EquitySecurityKind.PreferredShare));
        (await DbContext.Set<EquityIssuerPresentation>().CountAsync()).Should().Be(0);

        await importer.ImportListing(Row("ABC", EquitySecurityKind.OrdinaryShare));
        var presented = await DbContext
            .Set<EquityIssuerPresentation>()
            .Select(row => row.Listing.Ticker)
            .ToListAsync();
        presented.Should().Equal("ABC");
    }

    [Theory]
    [InlineData("XTSE", "CA", "CAD", "CA7800871021", "CA0636711016", null)]
    [InlineData("BVMF", "BR", "BRL", "BRJOPAACNPR2", "BRITUBACNPR1", "NEW")]
    public async Task ImportListing_PreferredReissue_RecordsSuccessionAndRespectsTheMarket(
        string venue,
        string country,
        string currency,
        string oldIsin,
        string newIsin,
        string expectedPresentation
    )
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();
        var old = Row("OLD", EquitySecurityKind.PreferredShare, oldIsin);
        var successor = Row("NEW", EquitySecurityKind.PreferredShare, newIsin);
        foreach (var row in new[] { old, successor })
        {
            row.MarketIdentifierCode = venue;
            row.MarketCountryCode = country;
            row.TradingCurrency = currency;
        }
        successor.ReplacesIsin = oldIsin;
        successor.ReplacedOn = new DateOnly(2026, 11, 24);
        var before = await importer.ImportListing(old);

        var now = await importer.ImportListing(successor);

        var lines = await DbContext.Set<EquityListing>().ToDictionaryAsync(line => line.Id);
        lines[before].Active.Should().BeFalse();
        lines[now].Active.Should().BeTrue();
        lines[now].IdentityState.Should().Be(EquityIdentityState.Verified);
        var succession = await DbContext.Set<EquityListingSuccession>().SingleAsync();
        succession.ReplacedIsin.Should().Be(oldIsin);
        succession.EquityListingId.Should().Be(now);
        succession.EffectiveOn.Should().Be(successor.ReplacedOn.Value);
        var presented = await DbContext
            .Set<EquityIssuerPresentation>()
            .Select(row => row.Listing.Ticker)
            .SingleOrDefaultAsync();
        presented.Should().Be(expectedPresentation);
    }

    [Fact]
    public async Task ImportListing_PresentedLineReplacedByCanadianPreferred_FallsBackToOrdinary()
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();
        // The earlier directory did not state the share class, so this line presented the company.
        var old = Row("OLD", null, "CA7800871021");
        var before = await importer.ImportListing(old);
        var ordinary = await importer.ImportListing(Row("ABC", EquitySecurityKind.OrdinaryShare));
        var presented = DbContext
            .Set<EquityIssuerPresentation>()
            .Select(row => row.EquityListingId);
        (await presented.SingleAsync()).Should().Be(before);
        var successor = Row("NEW", EquitySecurityKind.PreferredShare, "CA0636711016");
        successor.ReplacesIsin = old.Isin;

        await importer.ImportListing(successor);

        (await presented.SingleAsync()).Should().Be(ordinary);
    }

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddSingleton<EquityDirectoryIdentityImporter>()
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .BuildServiceProvider();

    private static EquityDirectoryListingInput Row(
        string ticker,
        EquitySecurityKind? kind,
        string isin = null
    ) =>
        new()
        {
            Source = "venue-directory",
            SourceIssuerIdentifier = "company:1",
            SourceSecurityIdentifier = "security:" + ticker,
            SourceListingIdentifier = "listing:" + ticker,
            IssuerName = "Abc Corp",
            SecurityType = kind,
            Isin = isin,
            Ticker = ticker,
            MarketIdentifierCode = "XTSE",
            MarketCountryCode = "CA",
            TradingCurrency = "CAD",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/venue/directory",
            PayloadJson = "{}",
        };
}
