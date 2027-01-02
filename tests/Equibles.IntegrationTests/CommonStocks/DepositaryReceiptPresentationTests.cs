using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class DepositaryReceiptPresentationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Theory]
    [InlineData("CA", "NEOE", "SONY", "CA83572B1094", "CAD", false)]
    [InlineData("NL", "XAMS", "ABN", "NL0011540547", "EUR", true)]
    public async Task ImportListing_SoleReceipt_ReplaysTheListingAndAppliesTheVenueRule(
        string country,
        string mic,
        string ticker,
        string isin,
        string currency,
        bool presents
    )
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();
        var input = Input(country, mic, ticker, isin, currency);

        var id = await importer.ImportListing(input);
        (await importer.ImportListing(input)).Should().Be(id);

        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
            .SingleAsync();
        listing.Id.Should().Be(id);
        listing.Active.Should().BeTrue();
        listing.Security.SecurityType.Should().Be(EquitySecurityKind.DepositaryReceipt);
        listing.IsSecondLine.Should().BeFalse();
        var presented = await DbContext
            .Set<EquityIssuerPresentation>()
            .Select(row => (Guid?)row.EquityListingId)
            .SingleOrDefaultAsync();
        presented.Should().Be(presents ? id : null);
    }

    [Fact]
    public async Task ImportListing_TwoCanadianReceipts_CannotPresentAfterTheSwissLineCloses()
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();
        var first = Input("CA", "NEOE", "RECEIPT1", "CA64108U1003", "CAD");
        var second = Input("CA", "NEOE", "RECEIPT2", "CA6410701073", "CAD");
        var share = Input("CH", "XSWX", "NESN", "CH0038863350", "CHF");
        share.SecurityType = EquitySecurityKind.OrdinaryShare;

        var firstId = await importer.ImportListing(first);
        var secondId = await importer.ImportListing(second);
        firstId.Should().NotBe(secondId);
        var shareId = await importer.ImportListing(share);

        var home = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == shareId);
        home.Active = false;
        home.IsDirectoryListed = false;
        await DbContext.SaveChangesAsync();
        (await importer.ImportListing(first)).Should().Be(firstId);
        (await importer.ImportListing(second)).Should().Be(secondId);

        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(3);
        (await DbContext.Set<EquityIssuerPresentation>().SingleAsync())
            .EquityListingId.Should()
            .Be(shareId);
        var nominations = await new EquityIssuerRepository(DbContext)
            .GetReplaceablePresentationIssuerIds([])
            .ToListAsync();
        nominations.Should().BeEmpty();
    }

    [Fact]
    public async Task ImportListing_CanadianReceiptCannotInheritAReplacedLinesPresentation()
    {
        await using var services = Services();
        var importer = services.GetRequiredService<EquityDirectoryIdentityImporter>();
        var old = Input("CA", "NEOE", "OLD", "CA0000000012", "CAD");
        old.SecurityType = EquitySecurityKind.OrdinaryShare;
        var receipt = Input("CA", "NEOE", "NEW", "CA83572B1094", "CAD");
        receipt.ReplacesIsin = old.Isin;

        var oldId = await importer.ImportListing(old);
        var receiptId = await importer.ImportListing(receipt);
        (await importer.ImportListing(receipt)).Should().Be(receiptId);

        var listings = await DbContext.Set<EquityListing>().ToDictionaryAsync(row => row.Id);
        listings[oldId].Active.Should().BeFalse();
        listings[receiptId].Active.Should().BeTrue();
        (await DbContext.Set<EquityIssuerPresentation>().SingleAsync())
            .EquityListingId.Should()
            .Be(oldId);
    }

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddSingleton<EquityDirectoryIdentityImporter>()
            .BuildServiceProvider();

    private static EquityDirectoryListingInput Input(
        string country,
        string mic,
        string ticker,
        string isin,
        string currency
    ) =>
        new()
        {
            Source = "official-directory",
            SourceIssuerIdentifier = "issuer-a",
            IssuerName = "Source company",
            Isin = isin,
            SecurityType = EquitySecurityKind.DepositaryReceipt,
            Ticker = ticker,
            MarketIdentifierCode = mic,
            MarketCountryCode = country,
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/instruments/" + isin,
            PayloadJson = $$"""{"isin":"{{isin}}"}""",
        };
}
