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

    private async Task<Guid> RecordSnapshot(string source)
    {
        var record = new EquityDirectorySourceRecord
        {
            Source = source,
            SourceRecordKey = "snapshot",
            PayloadJson = "{}",
            PayloadHash = new string('a', 64),
        };
        DbContext.Add(record);
        DbContext.Add(
            new EquityDirectorySnapshotState
            {
                Source = source,
                SourceRecordKey = "snapshot",
                SourceRecord = record,
                ObservedAt = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return record.Id;
    }

    private static EquityDirectoryListingInput CanadianInput(
        string ticker,
        string issuerKey,
        string securityKey,
        string listingKey,
        Guid? provenSecurityId,
        DateOnly listedOn,
        Guid? snapshotId = null,
        Guid? expectedFormerIssuerId = null
    ) =>
        new()
        {
            Source = "canadian-equity-directory",
            DirectorySnapshotId = snapshotId,
            SourceIssuerIdentifier = issuerKey,
            SourceSecurityIdentifier = securityKey,
            SourceListingIdentifier = listingKey,
            ProvenSecurityId = provenSecurityId,
            ExpectedFormerIssuerId = expectedFormerIssuerId,
            IssuerName = ticker + " Corp.",
            ListedOn = listedOn,
            Ticker = ticker,
            MarketIdentifierCode = "XTSE",
            MarketCountryCode = "CA",
            TradingCurrency = "CAD",
            QuoteUnitMultiplier = 1m,
            SourceUrl = "https://www.tsx.com/listings/" + ticker,
            PayloadJson = JsonConvert.SerializeObject(
                new
                {
                    ticker,
                    issuerKey,
                    listedOn,
                }
            ),
        };

    [Fact]
    public async Task RestatedAdmissionDate_NearRecordedSuccession_PreservesOriginalListedOn()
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
        var importer = Importer(services);
        var originalDate = new DateOnly(2009, 9, 10);
        var listingId = await importer.ImportListing(
            CanadianInput(
                "BIP",
                "tmx:BRO0028",
                "figi:share-bip",
                "figi:line-bip",
                securityId,
                originalDate
            )
        );
        DbContext.Add(
            new EquityIssuerSuccession
            {
                EquityIssuerId = us.Id,
                PredecessorCik = "1406234",
                SuccessorCik = "0002155396",
                Ticker = "BIP",
                HandoverOn = new DateOnly(2026, 11, 20),
                ReleasedCusip = "G16252101",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Both a venue date shortly after HandoverOn and one shortly before it (SEC lag) are accepted.
        var afterHandover = CanadianInput(
            "BIP",
            "tmx:X-1738",
            "figi:share-bip",
            "figi:line-bip",
            securityId,
            new DateOnly(2026, 11, 23)
        );
        (await importer.ImportListing(afterHandover)).Should().Be(listingId);

        var beforeHandover = CanadianInput(
            "BIP",
            "tmx:X-1738",
            "figi:share-bip",
            "figi:line-bip",
            securityId,
            new DateOnly(2026, 11, 18)
        );
        (await importer.ImportListing(beforeHandover)).Should().Be(listingId);

        DbContext.ChangeTracker.Clear();
        var listing = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == listingId);
        listing.ListedOn.Should().Be(originalDate);
        (
            await DbContext
                .Set<EquityIssuerSourceIdentifier>()
                .SingleAsync(row =>
                    row.Source == "canadian-equity-directory" && row.Identifier == "tmx:X-1738"
                )
        )
            .EquityIssuerId.Should()
            .Be(us.Id);
    }

    [Fact]
    public async Task RestatedAdmissionDate_RefusedWhenSuccessionDoesNotProveContinuation()
    {
        var us = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BIP",
            Name: "Brookfield Infrastructure Partners Inc.",
            Cusip: "11275T101"
        );
        us.Cik = "2155396";
        var sibling = new EquitySecurity
        {
            Issuer = us,
            IdentitySourceUrl = "https://example.org/pref",
        };
        us.Securities.Add(sibling);
        DbContext.Add(us);
        await DbContext.SaveChangesAsync();
        var presentationSecurityId = us.Presentation.Listing.EquitySecurityId;
        await using var services = Services();
        var importer = Importer(services);
        var originalDate = new DateOnly(2009, 9, 10);
        await importer.ImportListing(
            CanadianInput(
                "BIP",
                "tmx:BRO0028",
                "figi:share-bip",
                "figi:line-bip",
                presentationSecurityId,
                originalDate
            )
        );
        await importer.ImportListing(
            CanadianInput(
                "BIP.PR.A",
                "tmx:BRO0028",
                "figi:share-pref",
                "figi:line-pref",
                sibling.Id,
                originalDate
            )
        );

        // No succession yet: refused.
        var restated = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP",
                    "tmx:BRO0028",
                    "figi:share-bip",
                    "figi:line-bip",
                    presentationSecurityId,
                    new DateOnly(2026, 11, 23)
                )
            );
        await restated.Should().ThrowAsync<InvalidDataException>().WithMessage("*admission date*");

        // Record a succession with a different CIK first: refused.
        DbContext.Add(
            new EquityIssuerSuccession
            {
                EquityIssuerId = us.Id,
                PredecessorCik = "1406234",
                SuccessorCik = "9999999",
                Ticker = "BIP",
                HandoverOn = new DateOnly(2026, 11, 20),
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await restated.Should().ThrowAsync<InvalidDataException>().WithMessage("*admission date*");

        // Succession HandoverOn on or before the recorded admission date: refused.
        var storedSuccession = await DbContext.Set<EquityIssuerSuccession>().SingleAsync();
        storedSuccession.SuccessorCik = "2155396";
        storedSuccession.HandoverOn = originalDate;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var nearOldHandover = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP",
                    "tmx:BRO0028",
                    "figi:share-bip",
                    "figi:line-bip",
                    presentationSecurityId,
                    originalDate.AddDays(3)
                )
            );
        await nearOldHandover
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*admission date*");

        // Restore valid HandoverOn, then test outside 30-day window, earlier date, missing ProvenSecurityId, and sibling security.
        storedSuccession = await DbContext.Set<EquityIssuerSuccession>().SingleAsync();
        storedSuccession.HandoverOn = new DateOnly(2026, 11, 20);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var outsideWindow = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP",
                    "tmx:BRO0028",
                    "figi:share-bip",
                    "figi:line-bip",
                    presentationSecurityId,
                    new DateOnly(2026, 12, 21)
                )
            );
        await outsideWindow
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*admission date*");

        var earlierDate = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP",
                    "tmx:BRO0028",
                    "figi:share-bip",
                    "figi:line-bip",
                    presentationSecurityId,
                    new DateOnly(2008, 1, 1)
                )
            );
        await earlierDate
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*admission date*");

        var withoutProvenSecurity = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP",
                    "tmx:BRO0028",
                    "figi:share-bip",
                    "figi:line-bip",
                    provenSecurityId: null,
                    new DateOnly(2026, 11, 23)
                )
            );
        await withoutProvenSecurity
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*admission date*");

        var nonPresentationSecurity = () =>
            importer.ImportListing(
                CanadianInput(
                    "BIP.PR.A",
                    "tmx:BRO0028",
                    "figi:share-pref",
                    "figi:line-pref",
                    sibling.Id,
                    new DateOnly(2026, 11, 23)
                )
            );
        await nonPresentationSecurity
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*admission date*");
    }

    [Fact]
    public async Task ExpectedFormerIssuerId_ReassignsSourceKeyWithoutMergingIssuers()
    {
        var former = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "VBNK",
            Name: "VersaBank",
            Cusip: "92512J106"
        );
        former.Cik = "1690639";
        former.Presentation.Listing.Active = false;
        former.Presentation.Listing.DelistedOn = new DateOnly(2026, 11, 17);
        var successor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "VRSA",
            Name: "Versa Bancorp",
            Cusip: "92511X106"
        );
        successor.Cik = "2100848";
        DbContext.AddRange(former, successor);
        await DbContext.SaveChangesAsync();
        var oldEvidence = new EquityDirectorySourceRecord
        {
            Source = "canadian-equity-directory",
            SourceRecordKey = "old",
            PayloadJson = "{}",
            PayloadHash = new string('b', 64),
        };
        DbContext.Add(oldEvidence);
        DbContext.Add(
            new EquityIssuerSourceIdentifier
            {
                EquityIssuerId = former.Id,
                Source = "canadian-equity-directory",
                Identifier = "tmx:PAC0028",
                SourceRecord = oldEvidence,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var snapshotId = await RecordSnapshot("canadian-equity-directory");
        var successorSecurityId = successor.Presentation.Listing.EquitySecurityId;
        await using var services = Services();
        var importer = Importer(services);

        var listingId = await importer.ImportListing(
            CanadianInput(
                "VRSA",
                "tmx:PAC0028",
                "figi:share-vrsa",
                "figi:line-vrsa",
                successorSecurityId,
                new DateOnly(2013, 8, 27),
                snapshotId,
                expectedFormerIssuerId: former.Id
            )
        );

        DbContext.ChangeTracker.Clear();
        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
            .SingleAsync(row => row.Id == listingId);
        listing.Security.EquityIssuerId.Should().Be(successor.Id);
        listing.ListedOn.Should().Be(new DateOnly(2013, 8, 27));
        var binding = await DbContext
            .Set<EquityIssuerSourceIdentifier>()
            .SingleAsync(row =>
                row.Source == "canadian-equity-directory" && row.Identifier == "tmx:PAC0028"
            );
        binding.EquityIssuerId.Should().Be(successor.Id);
        binding.SourceRecordId.Should().NotBe(oldEvidence.Id);
        var formerAfter = await new EquityIssuerRepository(DbContext).Get(former.Id);
        formerAfter.Name.Should().Be("VersaBank");
        formerAfter.Cik.Should().Be("1690639");
        formerAfter.Securities.Should().ContainSingle().Which.Cusip.Should().Be("92512J106");
        (await DbContext.Set<EquityIssuerSuccession>().CountAsync()).Should().Be(0);

        // Next pass without ExpectedFormerIssuerId is read as unchanged on the successor.
        var nextPass = CanadianInput(
            "VRSA",
            "tmx:PAC0028",
            "figi:share-vrsa",
            "figi:line-vrsa",
            successorSecurityId,
            new DateOnly(2013, 8, 27),
            snapshotId
        );
        var unchanged = await importer.ReadUnchanged([nextPass]);
        unchanged.Should().ContainKey(nextPass);
        unchanged[nextPass].Should().Be(successor.Id);
    }

    [Fact]
    public async Task ExpectedFormerIssuerId_RefusedAndRolledBack_WhenAnyGuardFails()
    {
        var former = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "VBNK",
            Name: "VersaBank",
            Cusip: "92512J106"
        );
        var successor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "VRSA",
            Name: "Versa Bancorp",
            Cusip: "92511X106"
        );
        var noCusipSuccessor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NOCU",
            Name: "No Cusip Corp",
            Cusip: null
        );
        DbContext.AddRange(former, successor, noCusipSuccessor);
        await DbContext.SaveChangesAsync();
        var oldEvidence = new EquityDirectorySourceRecord
        {
            Source = "canadian-equity-directory",
            SourceRecordKey = "old",
            PayloadJson = "{}",
            PayloadHash = new string('c', 64),
        };
        DbContext.Add(oldEvidence);
        DbContext.Add(
            new EquityIssuerSourceIdentifier
            {
                EquityIssuerId = former.Id,
                Source = "canadian-equity-directory",
                Identifier = "tmx:PAC0028",
                SourceRecord = oldEvidence,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var successorSecurityId = successor.Presentation.Listing.EquitySecurityId;
        var noCusipSecurityId = noCusipSuccessor.Presentation.Listing.EquitySecurityId;
        await using var services = Services();
        var importer = Importer(services);

        // Missing DirectorySnapshotId or ConfirmedIssuerByBothSources fails input validation before any write.
        var missingSnapshot = () =>
            importer.ImportListing(
                CanadianInput(
                    "VRSA",
                    "tmx:PAC0028",
                    "figi:share-vrsa",
                    "figi:line-vrsa",
                    successorSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId: null,
                    expectedFormerIssuerId: former.Id
                )
            );
        await missingSnapshot.Should().ThrowAsync<InvalidDataException>();

        var confirmedWithReassignment = CanadianInput(
            "VRSA",
            "tmx:PAC0028",
            "figi:share-vrsa",
            "figi:line-vrsa",
            successorSecurityId,
            new DateOnly(2013, 8, 27),
            snapshotId: Guid.NewGuid(),
            expectedFormerIssuerId: former.Id
        );
        confirmedWithReassignment.ConfirmedIssuerByBothSources = true;
        var confirmedReassignment = () => importer.ImportListing(confirmedWithReassignment);
        await confirmedReassignment.Should().ThrowAsync<InvalidDataException>();

        // Random DirectorySnapshotId with no SnapshotState in DB is refused.
        var unrecordedSnapshot = () =>
            importer.ImportListing(
                CanadianInput(
                    "VRSA",
                    "tmx:PAC0028",
                    "figi:share-vrsa",
                    "figi:line-vrsa",
                    successorSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId: Guid.NewGuid(),
                    expectedFormerIssuerId: former.Id
                )
            );
        await unrecordedSnapshot
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        var snapshotId = await RecordSnapshot("canadian-equity-directory");

        // Omitting ExpectedFormerIssuerId still refuses an inferred merge.
        var withoutExpected = () =>
            importer.ImportListing(
                CanadianInput(
                    "VRSA",
                    "tmx:PAC0028",
                    "figi:share-vrsa",
                    "figi:line-vrsa",
                    successorSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId,
                    expectedFormerIssuerId: null
                )
            );
        await withoutExpected
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        // Former issuer still has an active listing on US market: refused.
        var formerStillActive = () =>
            importer.ImportListing(
                CanadianInput(
                    "VRSA",
                    "tmx:PAC0028",
                    "figi:share-vrsa",
                    "figi:line-vrsa",
                    successorSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId,
                    expectedFormerIssuerId: former.Id
                )
            );
        await formerStillActive
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        // Deactivate former issuer's listing, then test stale ExpectedFormerIssuerId and no-CUSIP successor.
        var formerListing = await DbContext
            .Set<EquityListing>()
            .SingleAsync(row => row.Id == former.Presentation.EquityListingId);
        formerListing.Active = false;
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var staleFormer = () =>
            importer.ImportListing(
                CanadianInput(
                    "VRSA",
                    "tmx:PAC0028",
                    "figi:share-vrsa",
                    "figi:line-vrsa",
                    successorSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId,
                    expectedFormerIssuerId: Guid.NewGuid()
                )
            );
        await staleFormer
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        var noCusip = () =>
            importer.ImportListing(
                CanadianInput(
                    "NOCU",
                    "tmx:PAC0028",
                    "figi:share-nocu",
                    "figi:line-nocu",
                    noCusipSecurityId,
                    new DateOnly(2013, 8, 27),
                    snapshotId,
                    expectedFormerIssuerId: former.Id
                )
            );
        await noCusip
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        // Another candidate (ProvenIssuerId) pointing to a third issuer refuses.
        var thirdCandidate = CanadianInput(
            "VRSA",
            "tmx:PAC0028",
            "figi:share-vrsa",
            "figi:line-vrsa",
            successorSecurityId,
            new DateOnly(2013, 8, 27),
            snapshotId,
            expectedFormerIssuerId: former.Id
        );
        thirdCandidate.ProvenIssuerId = noCusipSuccessor.Id;
        var conflictingCandidate = () => importer.ImportListing(thirdCandidate);
        await conflictingCandidate
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*conflicting issuers*");

        // Binding remained untouched on the former issuer across all refusals.
        DbContext.ChangeTracker.Clear();
        var binding = await DbContext
            .Set<EquityIssuerSourceIdentifier>()
            .SingleAsync(row =>
                row.Source == "canadian-equity-directory" && row.Identifier == "tmx:PAC0028"
            );
        binding.EquityIssuerId.Should().Be(former.Id);
        binding.SourceRecordId.Should().Be(oldEvidence.Id);
    }
}
