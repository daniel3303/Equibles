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
public class SourceInstrumentIdentityTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static EquityDirectoryListingInput Input(
        string security = "share-a",
        string listing = "counter-a",
        string ticker = "ALPHA",
        string currency = "EUR",
        string isin = null,
        string issuer = "issuer-a"
    ) =>
        new()
        {
            Source = "official-directory",
            SourceIssuerIdentifier = issuer,
            IssuerName = "Source company",
            SourceSecurityIdentifier = security,
            SourceListingIdentifier = listing,
            Isin = isin,
            Ticker = ticker,
            MarketIdentifierCode = "XLIS",
            MarketCountryCode = "PT",
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://example.org/instruments/" + listing,
            PayloadJson = JsonConvert.SerializeObject(
                new
                {
                    security,
                    listing,
                    ticker,
                    currency,
                    isin,
                    issuer,
                }
            ),
        };

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .BuildServiceProvider();

    private static EquityDirectoryIdentityImporter Importer(ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>());

    [Fact]
    public async Task OfficialNamesSurviveReplayWithoutMergingUnrelatedIssuers()
    {
        await using var services = Services();
        var importer = Importer(services);
        var input = Input();
        input.IssuerNameAliases = ["CSI SOLAR", " CSI Solar ", "CSI SOLAR CO., LTD."];
        var listingId = await importer.ImportListing(input);
        input.IssuerNameAliases = ["Another official name"];
        (await importer.ImportListing(input)).Should().Be(listingId);
        var other = Input(security: "other", listing: "other", ticker: "OTHER", issuer: "other");
        other.IssuerNameAliases = ["CSI SOLAR"];
        await importer.ImportListing(other);
        DbContext.ChangeTracker.Clear();
        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
                .ThenInclude(row => row.Issuer)
            .SingleAsync(row => row.Id == listingId);
        listing.Security.Issuer.Name.Should().Be("Source company");
        listing
            .Security.Issuer.NameAliases.Should()
            .BeEquivalentTo(
                "CSI SOLAR",
                "CSI SOLAR CO., LTD.",
                "Source company",
                "Another official name"
            );
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task MissingIsinPreservesSourceShareClassesWithoutMatchingOtherNullIsins()
    {
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "ALPHA", Name: "Source company")
        );
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var importer = Importer(services);
        var first = await importer.ImportListing(Input());
        var second = await importer.ImportListing(Input("share-b", "counter-b", "BETA", "USD"));
        (await importer.ImportListing(Input())).Should().Be(first);
        var listings = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
            .Where(row => row.Id == first || row.Id == second)
            .ToListAsync();
        listings.Select(row => row.EquitySecurityId).Distinct().Should().HaveCount(2);
        listings.Select(row => row.Security.EquityIssuerId).Distinct().Should().ContainSingle();
        listings
            .Should()
            .OnlyContain(row =>
                row.Security.Isin == null && row.IdentityState == EquityIdentityState.Verified
            );
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquitySecuritySourceIdentifier>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityListingSourceIdentifier>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task CurrencyCountersShareSecurityButKeepListingIdentityThroughReplayAndRename()
    {
        await using var services = Services();
        var importer = Importer(services);
        var first = await importer.ImportListing(Input(isin: "PTALT0AE0002"));
        var other = await importer.ImportListing(
            Input(listing: "counter-usd", ticker: "ALPHAUSD", currency: "USD", isin: "PTALT0AE0002")
        );
        first.Should().NotBe(other);
        (await importer.ImportListing(Input(ticker: "NEWALPHA", isin: "PTALT0AE0002")))
            .Should()
            .Be(first);
        (
            await importer.ImportListing(
                Input(
                    listing: "counter-usd",
                    ticker: "ALPHAUSD",
                    currency: "USD",
                    isin: "PTALT0AE0002"
                )
            )
        )
            .Should()
            .Be(other);
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == first))
            .Ticker.Should()
            .Be("NEWALPHA");
        (await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == other))
            .TradingCurrency.Should()
            .Be("USD");
    }

    [Fact]
    public async Task LaterAuthoritativeIsinEnrichesTheSameSecurity()
    {
        await using var services = Services();
        var importer = Importer(services);
        var original = await importer.ImportListing(Input());
        (await importer.ImportListing(Input(isin: "PTALT0AE0002"))).Should().Be(original);
        (await DbContext.Set<EquitySecurity>().SingleAsync()).Isin.Should().Be("PTALT0AE0002");
        (await DbContext.Set<EquityDirectorySourceRecord>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquitySecuritySourceIdentifier>().SingleAsync())
            .SourceRecordId.Should()
            .NotBe(Guid.Empty);
    }

    [Theory]
    [InlineData("security")]
    [InlineData("issuer")]
    [InlineData("currency")]
    [InlineData("isin")]
    [InlineData("venue")]
    public async Task ConflictingBindingsRollBackAllIdentityAndEvidenceChanges(string conflict)
    {
        await using var services = Services();
        var importer = Importer(services);
        await importer.ImportListing(Input(isin: "PTALT0AE0002"));
        await importer.ImportListing(
            Input("other-security", "other-listing", "OTHER", issuer: "other-issuer")
        );
        var changed = Input(isin: "PTALT0AE0002");
        switch (conflict)
        {
            case "security":
                changed.SourceSecurityIdentifier = "other-security";
                break;
            case "issuer":
                changed.SourceIssuerIdentifier = "other-issuer";
                break;
            case "currency":
                changed.TradingCurrency = "USD";
                break;
            case "isin":
                changed.Isin = "GB0002875804";
                break;
            case "venue":
                changed.MarketIdentifierCode = "XPAR";
                break;
        }
        changed.PayloadJson = "{\"changed\":true}";
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(changed));
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityDirectorySourceRecord>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ProvenSecurityJoinsTheInterlistedShareWithoutAnotherIssuer()
    {
        var home = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "RY",
            Name: "Royal Bank Of Canada",
            Cik: "1000275",
            Cusip: "780087102"
        );
        DbContext.Add(home);
        await DbContext.SaveChangesAsync();
        var security = home.Securities.Single();
        await using var services = Services();
        var importer = Importer(services);
        var input = Input("share-ry", "line-ry", "RY", "CAD");
        input.MarketIdentifierCode = "XTSE";
        input.MarketCountryCode = "CA";
        input.SecurityType = EquitySecurityKind.OrdinaryShare;
        input.ProvenSecurityId = security.Id;

        var listingId = await importer.ImportListing(input);
        (await importer.ImportListing(input)).Should().Be(listingId);

        DbContext.ChangeTracker.Clear();
        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
                .ThenInclude(row => row.Issuer)
                    .ThenInclude(row => row.Presentation)
            .SingleAsync(row => row.Id == listingId);
        listing.EquitySecurityId.Should().Be(security.Id);
        listing.IdentityState.Should().Be(EquityIdentityState.Verified);
        listing.Security.Issuer.Name.Should().Be("Royal Bank Of Canada");
        listing.Security.Issuer.Presentation.EquityListingId.Should().NotBe(listingId);
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(1);
    }

    // A receipt is another security than the home share, so only the issuer is proven: the home share becomes a new
    // security of the issuer we already hold, and the source's own issuer identifier is bound to it from then on.
    [Fact]
    public async Task ProvenIssuerTakesTheHomeShareOfACompanyHeldThroughAReceipt()
    {
        var held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CSANY",
            Name: "Cosan S.A.",
            Cik: "1430162"
        );
        DbContext.Add(held);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var importer = Importer(services);
        var input = Input("share-csan3", "line-csan3", "CSAN3", "BRL", "BRCSANACNOR6", "cvm:19836");
        input.IssuerName = "COSAN S.A.";
        input.LegalEntityIdentifier = "549300PGFCX2JMKKLC96";
        input.RelatedIsins = ["BRCSANACNOR6"];
        input.MarketIdentifierCode = "BVMF";
        input.MarketCountryCode = "BR";
        input.ProvenIssuerId = held.Id;

        var listingId = await importer.ImportListing(input);
        // The source's issuer identifier is bound now: a sibling line stating nothing but that identifier joins the
        // same issuer with no proof.
        var sibling = Input("share-csan4", "line-csan4", "CSAN4", "BRL", issuer: "cvm:19836");
        sibling.MarketIdentifierCode = "BVMF";
        sibling.MarketCountryCode = "BR";
        var siblingId = await importer.ImportListing(sibling);

        DbContext.ChangeTracker.Clear();
        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
                .ThenInclude(row => row.Issuer)
            .SingleAsync(row => row.Id == listingId);
        listing.Security.EquityIssuerId.Should().Be(held.Id);
        listing.Security.Isin.Should().Be("BRCSANACNOR6");
        listing.IdentityState.Should().Be(EquityIdentityState.Verified);
        listing.Security.Issuer.Name.Should().Be("Cosan S.A.");
        listing.Security.Issuer.LegalEntityIdentifier.Should().Be("549300PGFCX2JMKKLC96");
        (
            await DbContext
                .Set<EquityListing>()
                .Where(row => row.Id == siblingId)
                .Select(row => row.Security.EquityIssuerId)
                .SingleAsync()
        )
            .Should()
            .Be(held.Id);
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(3);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("another-legal-entity")]
    [InlineData("identifier-bound-elsewhere")]
    [InlineData("legal-entity-held-elsewhere")]
    public async Task ProvenIssuerRefusesWhenAnIdentifierNamesAnotherIssuer(string conflict)
    {
        var held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CSANY",
            Name: "Cosan S.A.",
            Cik: "1430162",
            LegalEntityIdentifier: conflict == "another-legal-entity"
                ? "5493000J801JZRCMFE49"
                : null
        );
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Another company",
            Cik: "1000001",
            LegalEntityIdentifier: conflict == "legal-entity-held-elsewhere"
                ? "549300PGFCX2JMKKLC96"
                : null
        );
        DbContext.AddRange(held, other);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var importer = Importer(services);
        // The source's issuer identifier, already bound to an issuer of its own.
        if (conflict == "identifier-bound-elsewhere")
            await importer.ImportListing(Input(issuer: "cvm:19836"));
        var issuers = await DbContext.Set<EquityIssuer>().CountAsync();
        var input = Input("share-csan3", "line-csan3", "CSAN3", "BRL", "BRCSANACNOR6", "cvm:19836");
        input.LegalEntityIdentifier = "549300PGFCX2JMKKLC96";
        input.RelatedIsins = ["BRCSANACNOR6"];
        input.MarketIdentifierCode = "BVMF";
        input.MarketCountryCode = "BR";
        input.ProvenIssuerId = conflict == "missing" ? Guid.NewGuid() : held.Id;

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(input));

        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(issuers);
        (await DbContext.Set<EquityListing>().AnyAsync(row => row.Ticker == "CSAN3"))
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData("bound-elsewhere")]
    [InlineData("missing")]
    public async Task ProvenSecurityRefusesWhenTheSourceNamesAnotherShare(string conflict)
    {
        var home = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "RY", Name: "Home");
        DbContext.Add(home);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var importer = Importer(services);
        await importer.ImportListing(Input());
        var input = Input();
        input.ProvenSecurityId =
            conflict == "missing" ? Guid.NewGuid() : home.Securities.Single().Id;
        input.PayloadJson = "{\"changed\":true}";

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(input));
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(2);
        (await DbContext.Set<EquityDirectorySourceRecord>().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("CA7800871021", true)]
    [InlineData("CA0636711016", false)]
    [InlineData("GB0002875804", false)]
    public async Task ProvenSecurityTakesOnlyAnIsinThatEmbedsItsCusip(string isin, bool joins)
    {
        var home = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "RY",
            Name: "Royal Bank Of Canada",
            Cik: "1000275",
            Cusip: "780087102"
        );
        DbContext.Add(home);
        await DbContext.SaveChangesAsync();
        var security = home.Securities.Single();
        await using var services = Services();
        var importer = Importer(services);
        var input = Input("share-ry", "line-ry", "RY", "CAD");
        input.MarketIdentifierCode = "XTSE";
        input.MarketCountryCode = "CA";
        input.Isin = isin;
        input.RelatedIsins = [isin];
        input.ProvenSecurityId = security.Id;

        if (joins)
            await importer.ImportListing(input);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(input));

        DbContext.ChangeTracker.Clear();
        var stored = await DbContext.Set<EquitySecurity>().SingleAsync();
        stored.Isin.Should().Be(joins ? isin : null);
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(joins ? 2 : 1);
        (await DbContext.Set<EquityDirectorySourceRecord>().CountAsync())
            .Should()
            .Be(joins ? 1 : 0);
    }

    // A home share traded over the counter in the US is held with no CUSIP and no ISIN, so nothing recorded contradicts
    // the ISIN its home market states; from the second pass the line is found by that ISIN, no longer proven.
    [Fact]
    public async Task ProvenSecurityWithoutACusipTakesTheStatedIsin()
    {
        var held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NRSCF",
            Name: "Nomura Holdings Inc",
            Cik: "1163653"
        );
        DbContext.Add(held);
        await DbContext.SaveChangesAsync();
        var security = held.Securities.Single();
        await using var services = Services();
        var importer = Importer(services);
        var input = Input("share-8604", "line-8604", "8604", "JPY", "JP3762600009");
        input.MarketIdentifierCode = "XTKS";
        input.MarketCountryCode = "JP";
        input.ProvenSecurityId = security.Id;

        var listingId = await importer.ImportListing(input);
        input.ProvenSecurityId = null;
        (await importer.ImportListing(input)).Should().Be(listingId);

        DbContext.ChangeTracker.Clear();
        var stored = await DbContext.Set<EquitySecurity>().SingleAsync();
        stored.Id.Should().Be(security.Id);
        stored.Isin.Should().Be("JP3762600009");
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ProvenSecurityWithoutACusipRefusesAnIsinAnotherCompanyHolds()
    {
        var held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NRSCF",
            Name: "Nomura Holdings Inc",
            Cik: "1163653"
        );
        DbContext.Add(held);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var importer = Importer(services);
        await importer.ImportListing(Input(isin: "JP3762600009"));
        var input = Input("share-8604", "line-8604", "8604", "JPY", "JP3762600009", "issuer-8604");
        input.MarketIdentifierCode = "XTKS";
        input.MarketCountryCode = "JP";
        input.ProvenSecurityId = held.Securities.Single().Id;

        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(input));

        DbContext.ChangeTracker.Clear();
        var stored = await DbContext
            .Set<EquitySecurity>()
            .SingleAsync(row => row.EquityIssuerId == held.Id);
        stored.Isin.Should().BeNull();
        (await DbContext.Set<EquityListing>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task MissingListingBindingCannotReassignAnActiveTicker()
    {
        await using var services = Services();
        var importer = Importer(services);
        await importer.ImportListing(Input());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            importer.ImportListing(Input("different-share", "different-counter"))
        );
        (await DbContext.Set<EquitySecurity>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityListingSourceIdentifier>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task RetiredSourceListingCannotBeSilentlyReactivated()
    {
        await using var services = Services();
        var importer = Importer(services);
        var id = await importer.ImportListing(Input());
        var listing = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == id);
        listing.Active = false;
        listing.DelistedOn = new(2025, 1, 1);
        await DbContext.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(Input()));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("share", null)]
    [InlineData(null, "counter")]
    [InlineData("", "counter")]
    public async Task MissingIsinRequiresBothAuthoritativeInstrumentIdentifiers(
        string security,
        string listing
    )
    {
        await using var services = Services();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Importer(services).ImportListing(Input(security, listing))
        );
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public void RollbackCannotDiscardInstrumentIdentityBindings()
    {
        var migration = new Equibles.Migrations.Migrations.AddSourceInstrumentIdentifiers();
        Assert.Throws<NotSupportedException>(() => migration.DownOperations);
    }

    [Fact]
    public async Task ConcurrentSourceReplaysCreateOneIdentityGraph()
    {
        await using var services = Services();
        var ids = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => Importer(services).ImportListing(Input()))
        );
        ids.Distinct().Should().ContainSingle();
        (await DbContext.Set<EquityIssuer>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquitySecuritySourceIdentifier>().CountAsync()).Should().Be(1);
        (await DbContext.Set<EquityListingSourceIdentifier>().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("replaced", "Industrial and Commercial Bank of China Limited")]
    [InlineData("unrelated", "Operator name")]
    [InlineData("sec", "中国工商银行股份有限公司")]
    public async Task OnlyTheSourceThatSuppliedTheNameReplacesIt(string variant, string expected)
    {
        await using var services = Services();
        var importer = Importer(services);
        var input = Input();
        input.IssuerName = "中国工商银行股份有限公司";
        var listingId = await importer.ImportListing(input);
        var issuer = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == listingId)
            .Select(row => row.Security.Issuer)
            .SingleAsync();
        if (variant == "unrelated")
            issuer.Name = "Operator name";
        if (variant == "sec")
            issuer.Cik = "0000000001";
        await DbContext.SaveChangesAsync();
        input.IssuerName = "Industrial and Commercial Bank of China Limited";
        input.IssuerNameAliases = ["中国工商银行股份有限公司"];
        input.ReplacedIssuerNames = ["中国工商银行股份有限公司"];

        (await importer.ImportListing(input)).Should().Be(listingId);

        DbContext.ChangeTracker.Clear();
        var renamed = await DbContext.Set<EquityIssuer>().SingleAsync(row => row.Id == issuer.Id);
        renamed.Name.Should().Be(expected);
        renamed.NameAliases.Should().Contain("中国工商银行股份有限公司");
    }
}
