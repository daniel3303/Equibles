using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class EquityDirectoryReplacedLineTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string OldIsin = "PTALT0AE0002";
    private const string NewIsin = "PTALT1AE0001";
    private static readonly DateOnly Changed = new(2026, 11, 24);

    private static EquityDirectoryListingInput Input(string ticker, string isin) =>
        new()
        {
            Source = "official-directory",
            SourceIssuerIdentifier = "issuer-a",
            IssuerName = "Source company",
            LegalEntityIdentifier = "213800AKSTYRLHY3X497",
            Isin = isin,
            RelatedIsins = [isin],
            Ticker = ticker,
            MarketIdentifierCode = "XLIS",
            MarketCountryCode = "PT",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/instruments/" + ticker,
            PayloadJson = $$"""{"ticker":"{{ticker}}"}""",
        };

    // A directory row can state which ISIN it replaces without a day, and a day alone replaces nothing.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AReplacedIsin_SwapsTheLines_AndIsRecordedOnlyWithItsDay(
        bool dated,
        int recorded
    )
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
        var before = await importer.ImportListing(Input("OLD", OldIsin));
        var reissue = Input("NEW", NewIsin);
        reissue.ReplacedOn = Changed;
        var replacesNothing = () => importer.ImportListing(reissue);
        await replacesNothing.Should().ThrowAsync<InvalidDataException>();
        reissue.ReplacesIsin = OldIsin;
        reissue.ReplacedOn = dated ? Changed : null;

        var now = await importer.ImportListing(reissue);

        var lines = await DbContext.Set<EquityListing>().ToDictionaryAsync(line => line.Id);
        lines.Should().HaveCount(2);
        lines[before].Active.Should().BeFalse();
        lines[now].Active.Should().BeTrue();
        (await DbContext.Set<EquityIssuerPresentation>().SingleAsync())
            .EquityListingId.Should()
            .Be(now);
        (await DbContext.Set<EquityListingSuccession>().CountAsync()).Should().Be(recorded);
    }
}
