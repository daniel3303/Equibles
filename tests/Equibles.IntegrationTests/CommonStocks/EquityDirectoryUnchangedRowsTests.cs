using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class EquityDirectoryUnchangedRowsTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Isin = "PTEDP0AM0009";
    private const string OtherIsin = "PTGAL0AM0009";
    private const string Lei = "529900HNOAA1KXQJUQ27";

    private static EquityDirectoryListingInput Input(
        string ticker = "ALPHA",
        string issuer = "issuer-a",
        string isin = Isin
    ) =>
        new()
        {
            Source = "official-directory",
            SourceIssuerIdentifier = issuer,
            IssuerName = "Source company",
            IssuerNameAliases = ["Source company, S.A."],
            SourceSecurityIdentifier = "share-" + ticker,
            SourceListingIdentifier = "line-" + ticker,
            Isin = isin,
            SecurityType = EquitySecurityKind.OrdinaryShare,
            ListedOn = new DateOnly(2020, 1, 2),
            Ticker = ticker,
            MarketIdentifierCode = "XLIS",
            MarketCountryCode = "PT",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/instruments/" + ticker,
            PayloadJson = JsonConvert.SerializeObject(new { ticker, capture = Guid.NewGuid() }),
        };

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddSingleton<EquityDirectoryIdentityImporter>()
            .BuildServiceProvider();

    private static Task<IReadOnlyDictionary<EquityDirectoryListingInput, Guid>> Unchanged(
        ServiceProvider services,
        params EquityDirectoryListingInput[] inputs
    ) => services.GetRequiredService<EquityDirectoryIdentityImporter>().ReadUnchanged(inputs);

    private static Task<Guid> Import(ServiceProvider services, EquityDirectoryListingInput input) =>
        services.GetRequiredService<EquityDirectoryIdentityImporter>().ImportListing(input);

    // Everything an import writes, beside its evidence row.
    private async Task<string> Stored()
    {
        DbContext.ChangeTracker.Clear();
        var issuers = await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.Name,
                row.NameAliases,
                row.LegalEntityIdentifier,
                row.IdentitySourceUrl,
                Presented = row.Presentation.EquityListingId,
                row.Presentation.PreviousEquityListingId,
            })
            .ToListAsync();
        var listings = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.Ticker,
                row.Active,
                row.IsDirectoryListed,
                row.ListedOn,
                row.DelistedOn,
                row.TradingCurrency,
                row.QuoteUnitMultiplier,
                row.IdentityState,
                row.IdentitySourceUrl,
                row.Security.Isin,
                row.Security.SecurityType,
            })
            .ToListAsync();
        return JsonConvert.SerializeObject(new { issuers, listings });
    }

    [Fact]
    public async Task AStoredRowIsUnchangedAndImportingItAgainStoresNothingNew()
    {
        await using var services = Services();
        (await Unchanged(services, Input())).Should().BeEmpty();
        var listingId = await Import(services, Input());

        // The payload names another capture: evidence alone never reopens a row.
        var again = Input();
        var unchanged = await Unchanged(services, again);

        unchanged.Should().ContainKey(again);
        var issuerId = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == listingId)
            .Select(row => row.Security.EquityIssuerId)
            .SingleAsync();
        unchanged[again].Should().Be(issuerId);
        var before = await Stored();
        (await Import(services, again)).Should().Be(listingId);
        (await Stored()).Should().Be(before);
    }

    private static readonly (string Name, Action<EquityDirectoryListingInput> Apply)[] Changes =
    [
        ("symbol", row => row.Ticker = "BETA"),
        ("name", row => row.IssuerName = "Renamed company"),
        (
            "corrected name",
            row =>
            {
                row.IssuerName = "Source company, S.A.";
                row.ReplacedIssuerNames = ["Source company"];
            }
        ),
        ("alias", row => row.IssuerNameAliases = ["Another name"]),
        ("legal identity", row => row.LegalEntityIdentifier = Lei),
        ("ISIN", row => row.Isin = OtherIsin),
        ("security type", row => row.SecurityType = EquitySecurityKind.PreferredShare),
        ("admission date", row => row.ListedOn = new DateOnly(2021, 1, 2)),
        ("currency", row => row.TradingCurrency = "USD"),
        ("unit", row => row.QuoteUnitMultiplier = 0.01m),
        ("venue", row => row.MarketIdentifierCode = "ALXL"),
        ("page", row => row.SourceUrl += "?moved"),
        ("company", row => row.SourceIssuerIdentifier = "issuer-b"),
        ("share", row => row.SourceSecurityIdentifier = "share-b"),
        ("line", row => row.SourceListingIdentifier = "line-b"),
        ("line, missing", row => row.SourceListingIdentifier = null),
        ("company, missing", row => row.SourceIssuerIdentifier = null),
        ("proven issuer", row => row.ProvenIssuerId = Guid.NewGuid()),
        ("proven security", row => row.ProvenSecurityId = Guid.NewGuid()),
        ("delisting", row => row.DelistedOn = new DateOnly(2026, 12, 1)),
        ("session", row => row.ExtendedSessionMarketIdentifierCodes = ["XLIS"]),
    ];

    [Fact]
    public async Task ARowThatStatesAnythingNewIsLeftToTheImport()
    {
        await using var services = Services();
        await Import(services, Input());
        // A regular-session sibling of the share, so a presented line whose venue turns extended has one to give way to.
        var sibling = Input();
        sibling.SourceListingIdentifier = "line-sibling";
        sibling.MarketIdentifierCode = "ENXL";
        sibling.SourceUrl += "/sibling";
        await Import(services, sibling);
        var untouched = Input();
        (await Unchanged(services, untouched)).Should().ContainKey(untouched);

        foreach (var (name, change) in Changes)
        {
            var input = Input();
            change(input);
            (await Unchanged(services, input)).Should().BeEmpty("the row states another " + name);
        }
    }

    [Fact]
    public async Task ARowWhoseStoredLineNoLongerHoldsIsLeftToTheImport()
    {
        await using var services = Services();
        var listingId = await Import(services, Input());

        async Task Reopens(Func<EquityListing, Task> change, string reason)
        {
            DbContext.ChangeTracker.Clear();
            var listing = await DbContext
                .Set<EquityListing>()
                .SingleAsync(row => row.Id == listingId);
            await change(listing);
            await DbContext.SaveChangesAsync();
            (await Unchanged(services, Input())).Should().BeEmpty(reason);
            var row = Input();
            await Import(services, row);
            (await Unchanged(services, row)).Should().ContainKey(row, "the import restored it");
        }

        await Reopens(
            listing =>
            {
                listing.Active = false;
                listing.IsDirectoryListed = false;
                return Task.CompletedTask;
            },
            "the directory withdrew the line"
        );
        await Reopens(
            listing =>
            {
                listing.IdentityState = EquityIdentityState.Legacy;
                return Task.CompletedTask;
            },
            "the line is not verified"
        );
        await Reopens(
            async listing =>
            {
                var identifier = await DbContext
                    .Set<EquityListingSourceIdentifier>()
                    .SingleAsync(row => row.EquityListingId == listing.Id);
                identifier.IsDirectoryListed = false;
            },
            "the source withdrew its identifier"
        );
    }

    [Fact]
    public async Task ARowWhoseIdentifiersNameAnotherCompanyIsLeftToTheImportToRefuse()
    {
        await using var services = Services();
        await Import(services, Input("BETA", "issuer-b", OtherIsin));
        var related = Input();
        related.LegalEntityIdentifier = Lei;
        related.RelatedIsins = [Isin];
        await Import(services, related);
        (await Unchanged(services, related)).Should().ContainKey(related);

        related.RelatedIsins = [Isin, OtherIsin];

        (await Unchanged(services, related)).Should().BeEmpty();
        var import = () => Import(services, related);
        await import.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task OneChangedLineKeepsEveryLineOfItsCompanyInTheImport()
    {
        await using var services = Services();
        await Import(services, Input());
        await Import(services, Input("PREF", isin: "PTPTC0AM0009"));
        await Import(services, Input("BETA", "issuer-b", OtherIsin));
        var ordinary = Input();
        var preferred = Input("PREF", isin: "PTPTC0AM0009");
        var other = Input("BETA", "issuer-b", OtherIsin);
        (await Unchanged(services, ordinary, preferred, other))
            .Keys.Should()
            .BeEquivalentTo([ordinary, preferred, other]);

        preferred.IssuerNameAliases = ["A new name"];

        (await Unchanged(services, ordinary, preferred, other))
            .Keys.Should()
            .BeEquivalentTo([other]);
    }

    [Fact]
    public async Task ARowWithRestatedAdmissionDateNearSuccession_IsUnchangedOnceImported()
    {
        var us = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BIP",
            Name: "Brookfield Infrastructure Partners Inc.",
            Cusip: "11275T101"
        );
        us.Cik = "2155396";
        DbContext.Add(us);
        await DbContext.SaveChangesAsync();
        var securityId = us.Presentation.Listing.EquitySecurityId;
        await using var services = Services();

        EquityDirectoryListingInput Row(DateOnly listedOn, Guid? provenSecurityId) =>
            new()
            {
                Source = "canadian-equity-directory",
                SourceIssuerIdentifier = "tmx:X-1738",
                SourceSecurityIdentifier = "figi:share-bip",
                SourceListingIdentifier = "figi:line-bip",
                ProvenSecurityId = provenSecurityId,
                IssuerName = "Brookfield Infrastructure Partners Inc.",
                ListedOn = listedOn,
                Ticker = "BIP",
                MarketIdentifierCode = "XTSE",
                MarketCountryCode = "CA",
                TradingCurrency = "CAD",
                QuoteUnitMultiplier = 1m,
                SourceUrl = "https://www.tsx.com/listings/BIP",
                PayloadJson = JsonConvert.SerializeObject(
                    new { listedOn, capture = Guid.NewGuid() }
                ),
            };

        await Import(services, Row(new DateOnly(2009, 9, 10), securityId));
        DbContext.Add(
            new EquityIssuerSuccession
            {
                EquityIssuerId = us.Id,
                PredecessorCik = "1406234",
                SuccessorCik = "2155396",
                Ticker = "BIP",
                HandoverOn = new DateOnly(2026, 11, 20),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var restated = Row(new DateOnly(2026, 11, 23), securityId);
        (await Unchanged(services, restated)).Should().ContainKey(restated);

        var outsideWindow = Row(new DateOnly(2026, 12, 21), securityId);
        (await Unchanged(services, outsideWindow)).Should().BeEmpty();

        var withoutProvenSecurity = Row(new DateOnly(2026, 11, 23), provenSecurityId: null);
        (await Unchanged(services, withoutProvenSecurity)).Should().BeEmpty();
    }

    [Fact]
    public async Task ARowRequestingSourceIssuerReassignment_IsNeverSkippedAsUnchanged()
    {
        await using var services = Services();
        await Import(services, Input());
        var row = Input();
        row.ExpectedFormerIssuerId = Guid.NewGuid();

        (await Unchanged(services, row)).Should().BeEmpty();
    }
}
