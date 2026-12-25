using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.CommonStocks;

[Collection(ParadeDbCollection.Name)]
public class SourceDirectorySnapshotTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<EquityDailyStockPriceRepository>()
            .BuildServiceProvider();

    private static EquityDirectoryListingInput Listing(
        string isin = "PTALT0AE0002",
        string ticker = "SAME"
    ) =>
        new()
        {
            Source = "euronext",
            SourceIssuerIdentifier = isin,
            IssuerName = "Source issuer " + isin,
            Isin = isin,
            RelatedIsins = [isin],
            Ticker = ticker,
            MarketIdentifierCode = "XLIS",
            MarketCountryCode = "PT",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SourceUrl = $"https://live.euronext.com/en/product/equities/{isin}-XLIS",
            PayloadJson = JsonSerializer.Serialize(new { isin, ticker }),
        };

    private static EquityDirectorySnapshotInput Snapshot(
        int revision,
        params EquityDirectoryListingInput[] listings
    ) =>
        new()
        {
            Source = "euronext",
            EvidenceSource = "euronext-lisbon-directory-v1",
            SourceRecordKey = "https://live.euronext.com/en/markets/lisbon/equities/list",
            PayloadJson = JsonSerializer.Serialize(new { revision, listings }),
            ObservedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(revision),
            MarketCountryCode = "PT",
            MarketIdentifierCodes = ["XLIS", "ENXL", "ALXL"],
            Listings = listings
                .Select(row => new EquityDirectoryListingKey(
                    row.Isin,
                    row.MarketIdentifierCode,
                    row.Ticker
                ))
                .ToList(),
        };

    private static EquityDirectoryListingInput XetraLine(
        string isin,
        string ticker,
        EquitySecurityKind? kind = null
    ) =>
        new()
        {
            Source = kind == null ? "xetra" : "xetra-etp",
            SourceIssuerIdentifier = isin,
            IssuerName = "Source issuer " + isin,
            Isin = isin,
            RelatedIsins = [isin],
            Ticker = ticker,
            MarketIdentifierCode = "XETR",
            MarketCountryCode = "DE",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SecurityType = kind,
            SourceUrl = "https://www.xetra.com/instruments.csv",
            PayloadJson = JsonSerializer.Serialize(new { isin, ticker }),
        };

    private static EquityDirectorySnapshotInput XetraSnapshot(
        int revision,
        bool products,
        params EquityDirectoryListingInput[] listings
    ) =>
        new()
        {
            Source = products ? "xetra-etp" : "xetra",
            EvidenceSource = products ? "xetra-products-v1" : "xetra-shares-v1",
            SourceRecordKey = "https://www.xetra.com/instruments.csv",
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    revision,
                    products,
                    listings,
                }
            ),
            ObservedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(revision),
            MarketCountryCode = "DE",
            MarketIdentifierCodes = ["XETR"],
            ExchangeTradedProducts = products,
            Listings = listings
                .Select(row => new EquityDirectoryListingKey(
                    row.Isin,
                    row.MarketIdentifierCode,
                    row.Ticker
                ))
                .ToList(),
        };

    [Fact]
    public async Task AgreementOnAnotherIssuerWithdrawsOnlyTheProvisionallyAdmittedLine()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var provisional = Listing();
        provisional.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        provisional.ProvisionalIssuer = true;
        var id = await importer.ImportListing(provisional);
        var price = new EquityDailyStockPrice
        {
            EquityListingId = id,
            Date = new DateOnly(2026, 12, 21),
            Open = 4m,
            High = 5m,
            Low = 4m,
            Close = 5m,
            Volume = 123,
        };
        DbContext.Add(price);
        await DbContext.SaveChangesAsync();
        var otherVenue = Listing(ticker: "ALTA");
        otherVenue.MarketIdentifierCode = "XPAR";
        otherVenue.SourceUrl = "https://live.euronext.com/en/product/equities/PTALT0AE0002-XPAR";
        otherVenue.LegalEntityIdentifier = provisional.LegalEntityIdentifier;
        otherVenue.ConfirmedIssuerByBothSources = true;
        var otherId = await importer.ImportListing(otherVenue);

        var consensus = Listing();
        consensus.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        consensus.ConfirmedIssuerByBothSources = true;
        Assert.Equal(id, await importer.ImportListing(consensus));
        consensus.LegalEntityIdentifier = "213800U7SBKWW79CBG88";
        consensus.HomeListing = true;
        consensus.Source = "restored-directory";
        consensus.SourceUrl = "https://live.euronext.com/en/restored-directory";
        consensus.MarketIdentifierCode = "ENXL";
        consensus.Ticker = "MOVED";
        consensus.PayloadJson = JsonSerializer.Serialize(new { consensus.LegalEntityIdentifier });
        Assert.True(await importer.WithdrawDisprovedProvisionalIssuer(consensus));
        Assert.False(await importer.WithdrawDisprovedProvisionalIssuer(consensus));
        provisional.RejoinsWithdrawnLine = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(provisional));
        var fallback = Listing();
        fallback.LegalEntityIdentifier = provisional.LegalEntityIdentifier;
        fallback.RejoinsWithdrawnLine = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(fallback));
        Assert.Equal(
            id,
            await DbContext
                .Set<EquityDailyStockPrice>()
                .AsNoTracking()
                .Where(row => row.Id == price.Id)
                .Select(row => row.EquityListingId)
                .SingleAsync()
        );

        var lines = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .ToDictionaryAsync(line => line.Id);
        Assert.False(lines[id].Active);
        Assert.False(lines[id].IsDirectoryListed);
        Assert.Null(lines[id].DelistedOn);
        Assert.True(lines[otherId].Active);
        Assert.Equal(lines[id].EquitySecurityId, lines[otherId].EquitySecurityId);
        var issuer = await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .Include(row => row.Presentation)
            .SingleAsync();
        Assert.Equal(provisional.LegalEntityIdentifier, issuer.LegalEntityIdentifier);
        Assert.Equal(otherId, issuer.Presentation.EquityListingId);
    }

    [Fact]
    public async Task ARefusedInactiveIssuerWithoutAProvisionalClaimWritesNothing()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var refused = Listing();
        refused.HomeListing = true;
        refused.ConfirmedIssuerByBothSources = true;
        refused.LegalEntityIdentifier = "213800U7SBKWW79CBG88";

        Assert.False(await importer.WithdrawDisprovedProvisionalIssuer(refused));

        Assert.Empty(await DbContext.Set<EquityIssuer>().ToListAsync());
        Assert.Empty(await DbContext.Set<EquitySecurity>().ToListAsync());
        Assert.Empty(await DbContext.Set<EquityListing>().ToListAsync());
        Assert.Empty(await DbContext.Set<EquityDirectorySourceRecord>().ToListAsync());
    }

    [Fact]
    public async Task LaterActiveAgreementCreatesANewListingAndLeavesWithdrawnPricesInPlace()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var provisional = Listing();
        provisional.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        provisional.ProvisionalIssuer = true;
        var originalId = await importer.ImportListing(provisional);
        var price = new EquityDailyStockPrice
        {
            EquityListingId = originalId,
            Date = new DateOnly(2026, 12, 21),
            Open = 4m,
            High = 5m,
            Low = 4m,
            Close = 5m,
            Volume = 123,
        };
        DbContext.Add(price);
        await DbContext.SaveChangesAsync();

        var agreed = Listing();
        agreed.LegalEntityIdentifier = "213800U7SBKWW79CBG88";
        agreed.ConfirmedIssuerByBothSources = true;
        agreed.HomeListing = true;
        Assert.True(await importer.WithdrawDisprovedProvisionalIssuer(agreed));
        Assert.False(await importer.WithdrawDisprovedProvisionalIssuer(agreed));
        var newId = await importer.ImportListing(agreed);
        Assert.NotEqual(originalId, newId);
        Assert.Equal(newId, await importer.ImportListing(agreed));
        var retainedLei = agreed.LegalEntityIdentifier;
        agreed.LegalEntityIdentifier = "213800SNEJL2ZM642D98";
        var thirdClaim = await Assert.ThrowsAsync<InvalidDataException>(() =>
            importer.ImportListing(agreed)
        );
        Assert.Equal(
            "Directory source conflicts with the issuer's legal identity.",
            thirdClaim.Message
        );
        var lines = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Include(row => row.Security)
                .ThenInclude(row => row.Issuer)
            .ToDictionaryAsync(row => row.Id);
        Assert.False(lines[originalId].Active);
        Assert.Null(lines[originalId].Security.Isin);
        Assert.Equal(
            provisional.LegalEntityIdentifier,
            lines[originalId].Security.Issuer.LegalEntityIdentifier
        );
        Assert.True(lines[newId].Active);
        Assert.Equal(provisional.Isin, lines[newId].Security.Isin);
        Assert.Equal(retainedLei, lines[newId].Security.Issuer.LegalEntityIdentifier);
        Assert.Equal(
            originalId,
            await DbContext
                .Set<EquityDailyStockPrice>()
                .AsNoTracking()
                .Where(row => row.Id == price.Id)
                .Select(row => row.EquityListingId)
                .SingleAsync()
        );
    }

    [Fact]
    public async Task RegisterDisproofLeavesTheSecondLineAndItsSecurityWithTheirDirectory()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var home = Listing();
        home.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        home.SecurityType = EquitySecurityKind.OrdinaryShare;
        home.ProvisionalIssuer = true;
        var homeId = await importer.ImportListing(home);
        var securityId = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == homeId)
            .Select(row => row.EquitySecurityId)
            .SingleAsync();
        var second = XetraLine(home.Isin, "SECOND");
        second.SecondLine = true;
        second.ProvenSecurityId = securityId;
        second.LegalEntityIdentifier = home.LegalEntityIdentifier;
        second.SourceSecurityIdentifier = "xetra-share";
        second.SourceListingIdentifier = "xetra-line";
        var secondId = await importer.ImportListing(second);
        var price = new EquityDailyStockPrice
        {
            EquityListingId = secondId,
            Date = new DateOnly(2026, 12, 21),
            Open = 4m,
            High = 5m,
            Low = 4m,
            Close = 5m,
            Volume = 123,
        };
        DbContext.Add(price);
        await DbContext.SaveChangesAsync();

        var register = Listing();
        register.Source = EquityMarketCatalog.RegisterDirectorySource;
        register.SourceIssuerIdentifier = "213800U7SBKWW79CBG88";
        register.LegalEntityIdentifier = register.SourceIssuerIdentifier;
        register.ConfirmedIssuerByBothSources = true;
        register.SourceSecurityIdentifier = "register-share";
        register.SourceListingIdentifier = "register-home";
        var disproof = await Assert.ThrowsAsync<InvalidDataException>(() =>
            importer.ImportListing(register)
        );
        Assert.Equal(
            "A contradicting agreement withdrew the provisional issuer claim.",
            disproof.Message
        );
        var retry = await Assert.ThrowsAsync<InvalidDataException>(() =>
            importer.ImportListing(register)
        );
        Assert.Equal("The withdrawn share still has an independent security claim.", retry.Message);

        var lines = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Include(row => row.Security)
                .ThenInclude(row => row.Issuer)
            .ToDictionaryAsync(row => row.Id);
        Assert.Equal(2, lines.Count);
        Assert.False(lines[homeId].Active);
        Assert.True(lines[secondId].Active);
        Assert.True(lines[secondId].IsDirectoryListed);
        Assert.True(lines[secondId].IsSecondLine);
        Assert.Equal("XETR", lines[secondId].MarketIdentifierCode);
        Assert.Equal(second.Ticker, lines[secondId].Ticker);
        Assert.Equal(home.Isin, lines[secondId].SecondLineIsin);
        Assert.Equal(securityId, lines[secondId].EquitySecurityId);
        Assert.Equal(home.Isin, lines[secondId].Security.Isin);
        Assert.Equal(
            home.LegalEntityIdentifier,
            lines[secondId].Security.Issuer.LegalEntityIdentifier
        );
        var claim = await DbContext.Set<EquityListingSourceIdentifier>().SingleAsync();
        Assert.Equal(second.Source, claim.Source);
        Assert.True(claim.IsDirectoryListed);
        Assert.Equal(secondId, claim.EquityListingId);
        Assert.Equal(
            secondId,
            await DbContext
                .Set<EquityDailyStockPrice>()
                .Where(row => row.Id == price.Id)
                .Select(row => row.EquityListingId)
                .SingleAsync()
        );
    }

    [Fact]
    public async Task DisproofRevokesTheProvisionalClaimButKeepsAnIndependentlyBoundListing()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var provisional = Listing();
        provisional.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        provisional.ProvisionalIssuer = true;
        provisional.SourceSecurityIdentifier = "provisional-security";
        provisional.SourceListingIdentifier = "provisional-listing";
        var id = await importer.ImportListing(provisional);
        Assert.Empty(await DbContext.Set<EquityIssuerSourceIdentifier>().ToListAsync());
        Assert.Empty(await DbContext.Set<EquitySecuritySourceIdentifier>().ToListAsync());
        Assert.Empty(await DbContext.Set<EquityListingSourceIdentifier>().ToListAsync());

        var independent = Listing();
        independent.Source = "independent-directory";
        independent.LegalEntityIdentifier = provisional.LegalEntityIdentifier;
        independent.SourceSecurityIdentifier = "verified-security";
        independent.SourceListingIdentifier = "verified-listing";
        Assert.Equal(id, await importer.ImportListing(independent));

        var consensus = Listing();
        consensus.LegalEntityIdentifier = "213800U7SBKWW79CBG88";
        consensus.ConfirmedIssuerByBothSources = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(consensus));
        var claim = await DbContext.Set<EquityListingSourceIdentifier>().SingleAsync();
        Assert.Equal(independent.Source, claim.Source);
        Assert.True(claim.IsDirectoryListed);
        Assert.True(
            await DbContext
                .Set<EquityListing>()
                .Where(row => row.Id == id)
                .Select(row => row.Active)
                .SingleAsync()
        );
        Assert.True(
            await DbContext
                .Set<EquityDirectorySourceRecord>()
                .AnyAsync(row =>
                    row.Source == "firds-provisional-issuer-withdrawal"
                    && row.SourceRecordKey == id.ToString()
                )
        );
    }

    [Fact]
    public async Task AProvisionalSiblingCannotSupplyTheIssuerForAnAgreedShare()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var provisional = Listing();
        provisional.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        provisional.IssuerNameAliases = ["Provisional alias"];
        provisional.ProvisionalIssuer = true;
        await importer.ImportListing(provisional);
        var agreed = Listing("GRS487003006", "TRASTOR");
        agreed.LegalEntityIdentifier = "213800U7SBKWW79CBG88";
        agreed.RelatedIsins = [agreed.Isin, provisional.Isin];
        agreed.ConfirmedIssuerByBothSources = true;
        await importer.ImportListing(agreed);
        var entities = await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.LegalEntityIdentifier);
        Assert.Equal(2, entities.Count);
        Assert.DoesNotContain(
            "Provisional alias",
            entities[provisional.LegalEntityIdentifier].NameAliases
        );
    }

    [Fact]
    public async Task AgreementOnAnotherIssuerLeavesAnEarlierAgreedLineActive()
    {
        await using var services = Services();
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var agreed = Listing();
        agreed.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        var id = await importer.ImportListing(agreed);
        var provisional = Listing();
        provisional.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        provisional.ProvisionalIssuer = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(provisional));
        var consensus = Listing();
        consensus.ConfirmedIssuerByBothSources = true;
        consensus.LegalEntityIdentifier = "213800U7SBKWW79CBG88";
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(consensus));

        var listing = await DbContext.Set<EquityListing>().AsNoTracking().SingleAsync();
        Assert.Equal(id, listing.Id);
        Assert.True(listing.Active);
        Assert.True(listing.IsDirectoryListed);
    }

    [Fact]
    public async Task ANewRegisterIsin_TakesTheCompanyPageWithoutRenumberingTheOldSecurity()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var importer = new EquityDirectoryIdentityImporter(factory);
        var original = RegisterLine();
        var originalId = await importer.ImportListing(original);
        var foreign = Listing(original.Isin, original.Ticker);
        var foreignId = await importer.ImportListing(foreign);
        var end = RegisterEnd(original);
        var snapshots = new EquityDirectorySnapshotManager(factory);
        (await snapshots.WithdrawRegisterClaim(end, (_, _) => Task.FromResult(end.EffectiveEnd)))
            .Should()
            .BeTrue();

        var successor = RegisterLine("DE0007236101", "NEW");
        var successorId = await importer.ImportListing(successor);

        successorId.Should().NotBe(originalId);
        (await Active(originalId)).Should().BeFalse();
        (await Active(foreignId)).Should().BeTrue();
        (await CurrentPresentation(successorId)).Should().Be(successorId);
        var old = await DbContext
            .Set<EquityListing>()
            .Include(row => row.Security)
            .SingleAsync(row => row.Id == originalId);
        old.Security.Isin.Should().Be(original.Isin);
    }

    [Fact]
    public async Task RegisterLine_ReusesTheClaimAcrossSegmentsAndReturnsAfterAnEffectiveEnd()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var importer = new EquityDirectoryIdentityImporter(factory);
        var original = RegisterLine("AT0000652011", "EBS");
        original.MarketCountryCode = "AT";
        original.MarketIdentifierCode = "WBAH";
        var id = await importer.ImportListing(original);
        original.MarketIdentifierCode = "WBDM";

        (await importer.ImportListing(original)).Should().Be(id);

        var end = RegisterEnd(original);
        var snapshots = new EquityDirectorySnapshotManager(factory);
        (await snapshots.WithdrawRegisterClaim(end, (_, _) => Task.FromResult<DateOnly?>(null)))
            .Should()
            .BeFalse();
        (await Active(id)).Should().BeTrue();
        (await snapshots.WithdrawRegisterClaim(end, (_, _) => Task.FromResult(end.EffectiveEnd)))
            .Should()
            .BeTrue();
        (await Active(id)).Should().BeFalse();

        (await importer.ImportListing(original)).Should().Be(id);
        var listed = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == id);
        listed.Active.Should().BeTrue();
        listed.DelistedOn.Should().BeNull();
        listed.MarketIdentifierCode.Should().Be("WBDM");
    }

    [Fact]
    public async Task RegisterTickerCanPassToAnotherIsinOnlyAfterTheOldLineIsSuspended()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var importer = new EquityDirectoryIdentityImporter(factory);
        var original = RegisterLine();
        var id = await importer.ImportListing(original);
        var proposed = RegisterLine("DE0007236101");
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportListing(proposed));

        await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.IdentityState, EquityIdentityState.Legacy)
            );
        proposed.TakeSuspendedRegisterTicker = true;
        var replacement = await importer.ImportListing(proposed);

        replacement.Should().NotBe(id);
        (await Active(id)).Should().BeFalse();
        (await Active(replacement)).Should().BeTrue();
        var end = RegisterEnd(original);
        var snapshots = new EquityDirectorySnapshotManager(factory);
        (await snapshots.WithdrawRegisterClaim(end, (_, _) => Task.FromResult(end.EffectiveEnd)))
            .Should()
            .BeTrue();
        var ended = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == id);
        ended.DelistedOn.Should().Be(end.EffectiveEnd);
        (await Active(replacement)).Should().BeTrue();
    }

    [Fact]
    public async Task RegisterEnd_PreservesAnOfficialClaimToTheSameListing()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var importer = new EquityDirectoryIdentityImporter(factory);
        var register = RegisterLine();
        var id = await importer.ImportListing(register);
        var official = XetraLine(register.Isin, register.Ticker);
        official.Source = "official-test";
        official.SourceListingIdentifier = "official-line";
        official.SourceSecurityIdentifier = "official-share";
        (await importer.ImportListing(official)).Should().Be(id);

        var withdrawal = RegisterEnd(register);
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var end = () =>
            snapshots.WithdrawRegisterClaim(
                withdrawal,
                (_, _) => Task.FromResult(withdrawal.EffectiveEnd)
            );
        (await end()).Should().BeTrue();
        (await end()).Should().BeFalse();

        var listing = await DbContext
            .Set<EquityListing>()
            .Include(row => row.SourceIdentifiers)
            .SingleAsync(row => row.Id == id);
        listing.Active.Should().BeTrue();
        listing.DelistedOn.Should().BeNull();
        listing
            .SourceIdentifiers.Should()
            .ContainSingle(row => row.IsDirectoryListed)
            .Which.Source.Should()
            .Be(official.Source);
    }

    private static EquityDirectoryWithdrawalInput RegisterEnd(EquityDirectoryListingInput line) =>
        new()
        {
            Source = line.Source,
            SourceRecordKey = line.SourceUrl,
            PayloadJson = JsonSerializer.Serialize(new { ended = line.Isin }),
            MarketCountryCode = line.MarketCountryCode,
            MarketIdentifierCode = line.MarketIdentifierCode,
            Isin = line.Isin,
            Ticker = line.Ticker,
            ListingIdentifier = line.SourceListingIdentifier,
            EffectiveEnd = new DateOnly(2026, 12, 19),
        };

    private static EquityDirectoryListingInput RegisterLine(
        string isin = "DE0007164600",
        string ticker = "OLD"
    )
    {
        var line = XetraLine(isin, ticker);
        line.Source = EquityMarketCatalog.RegisterDirectorySource;
        line.SourceIssuerIdentifier = "register-issuer";
        line.SourceListingIdentifier = $"register:{isin}";
        line.SourceSecurityIdentifier = $"register:{isin}";
        line.ListedOn = new DateOnly(2026, 1, 7);
        line.HomeListing = true;
        return line;
    }

    [Fact]
    public async Task ShareAndProductCapturesOfOneVenue_WithdrawOnlyTheirOwnAbsentees()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var share = XetraLine("DE0007164600", "SAP");
        share.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(0, false, share));
        var shareId = await importer.ImportListing(share);
        var fund = XetraLine("IE00B5BMR087", "SXR8", EquitySecurityKind.ExchangeTradedFund);
        fund.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(0, true, fund));
        var fundId = await importer.ImportListing(fund);

        // Each capture omits the other half of the venue, which must stay listed.
        await snapshots.Reconcile(XetraSnapshot(1, false, share));
        await snapshots.Reconcile(XetraSnapshot(1, true, fund));
        (await Active(shareId)).Should().BeTrue();
        (await Active(fundId)).Should().BeTrue();

        // A product capture that no longer states the fund withdraws it, and only it.
        await snapshots.Reconcile(
            XetraSnapshot(
                2,
                true,
                XetraLine("IE00B4L5Y983", "EUNL", EquitySecurityKind.ExchangeTradedFund)
            )
        );
        (await Active(fundId)).Should().BeFalse();
        (await Active(shareId)).Should().BeTrue();
    }

    // One source can capture a venue's shares and its exchange-traded products separately; each capture states only its
    // own half, so it must leave the other half's per-line listed flags as they are.
    [Fact]
    public async Task ShareAndProductCapturesOfOneSource_KeepTheOtherHalfsLinesListed()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var share = SourceLine("share", "VALE3", EquitySecurityKind.OrdinaryShare);
        var fund = SourceLine("fund", "BOVA11", EquitySecurityKind.ExchangeTradedFund);
        share.DirectorySnapshotId = await snapshots.Reconcile(SourceSnapshot(0, false, share));
        await importer.ImportListing(share);
        fund.DirectorySnapshotId = await snapshots.Reconcile(SourceSnapshot(0, true, fund));
        await importer.ImportListing(fund);

        await snapshots.Reconcile(SourceSnapshot(1, false, share));
        await snapshots.Reconcile(SourceSnapshot(1, true, fund));

        var flags = await DbContext
            .Set<EquityListingSourceIdentifier>()
            .AsNoTracking()
            .Where(row => row.Source == "official-directory")
            .ToDictionaryAsync(row => row.Identifier, row => row.IsDirectoryListed);
        flags.Should().Equal(new Dictionary<string, bool> { ["share"] = true, ["fund"] = true });

        // A product capture that drops the fund unlists its line and leaves the share's.
        await snapshots.Reconcile(
            SourceSnapshot(
                2,
                true,
                SourceLine("other-fund", "IVVB11", EquitySecurityKind.ExchangeTradedFund)
            )
        );
        (
            await DbContext
                .Set<EquityListingSourceIdentifier>()
                .AsNoTracking()
                .Where(row => row.Source == "official-directory")
                .ToDictionaryAsync(row => row.Identifier, row => row.IsDirectoryListed)
        )
            .Should()
            .Equal(new Dictionary<string, bool> { ["share"] = true, ["fund"] = false });
    }

    // A market whose prices are unproven stores its directory with a stated unit and still never verifies a line, so no
    // venue reader serves one; the same line read again is unchanged, not imported every pass.
    [Fact]
    public async Task LineOfAMarketAwaitingPrices_StaysUnverifiedAndReadsUnchanged()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var importer = new EquityDirectoryIdentityImporter(factory);
        var line = SourceLine("share", "AAA", EquitySecurityKind.OrdinaryShare);
        line.MarketCountryCode = "ID";
        line.MarketIdentifierCode = "XIDX";
        line.TradingCurrency = "IDR";

        var id = await importer.ImportListing(line);

        var stored = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == id);
        stored.Active.Should().BeTrue();
        stored.IdentityState.Should().Be(EquityIdentityState.Legacy);
        (stored.TradingCurrency, stored.QuoteUnitMultiplier).Should().Be(("IDR", 1m));
        (await importer.ReadUnchanged([line])).Should().ContainKey(line);
    }

    private static EquityDirectoryListingInput SourceLine(
        string id,
        string ticker,
        EquitySecurityKind kind
    ) =>
        new()
        {
            Source = "official-directory",
            SourceIssuerIdentifier = "issuer-" + id,
            IssuerName = "Source issuer " + id,
            SourceSecurityIdentifier = "security-" + id,
            SourceListingIdentifier = id,
            Ticker = ticker,
            MarketCountryCode = "BR",
            MarketIdentifierCode = "BVMF",
            TradingCurrency = "BRL",
            QuoteUnitMultiplier = 1m,
            SecurityType = kind,
            SourceUrl = "https://example.org/instruments/" + id,
            PayloadJson = JsonSerializer.Serialize(new { id, ticker }),
        };

    private static EquityDirectorySnapshotInput SourceSnapshot(
        int revision,
        bool products,
        params EquityDirectoryListingInput[] listings
    ) =>
        new()
        {
            Source = "official-directory",
            EvidenceSource = "official-directory-snapshot",
            SourceRecordKey = products
                ? "https://example.org/products"
                : "https://example.org/shares",
            PayloadJson = JsonSerializer.Serialize(new { revision, products }),
            ObservedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(revision),
            MarketCountryCode = "BR",
            MarketIdentifierCodes = ["BVMF"],
            ExchangeTradedProducts = products,
            Listings = listings
                .Select(row => new EquityDirectoryListingKey(
                    row.Isin,
                    row.MarketIdentifierCode,
                    row.Ticker,
                    row.TradingCurrency,
                    row.SourceSecurityIdentifier,
                    row.SourceListingIdentifier
                ))
                .ToList(),
        };

    private async Task<bool> Active(Guid listingId) =>
        (
            await DbContext
                .Set<EquityListing>()
                .AsNoTracking()
                .SingleAsync(row => row.Id == listingId)
        ).Active;

    [Fact]
    public async Task ReassignedSymbolRevokesOldCaptureBeforeNewProductImportAndKeepsItsPrices()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var old = Listing();
        old.DirectorySnapshotId = await snapshots.Reconcile(Snapshot(0, old));
        var oldId = await importer.ImportListing(old);
        var us = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SAME", Name: "U.S. issuer");
        DbContext.Add(us);
        var price = new EquityDailyStockPrice
        {
            EquityListingId = oldId,
            SourceTicker = "SAME",
            Date = new DateOnly(2026, 8, 31),
            Open = 12m,
            High = 12m,
            Low = 12m,
            Close = 12m,
            AdjustedClose = 12m,
            Volume = 100,
        };
        DbContext.Add(price);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var replacement = Listing("PTEDP0AM0009");
        replacement.DirectorySnapshotId = await snapshots.Reconcile(Snapshot(1, replacement));
        var beforeImport = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .SingleAsync(row => row.Id == oldId);
        beforeImport.Active.Should().BeFalse();
        beforeImport.IsDirectoryListed.Should().BeFalse();
        beforeImport
            .DelistedOn.Should()
            .BeNull("absence does not establish an effective delisting date");
        var newId = await importer.ImportListing(replacement);
        newId.Should().NotBe(oldId);
        var stale = () => importer.ImportListing(old);
        await stale.Should().ThrowAsync<InvalidDataException>();
        var rows = await DbContext.Set<EquityDailyStockPrice>().AsNoTracking().ToListAsync();
        rows.Should().ContainSingle();
        rows[0].Id.Should().Be(price.Id);
        rows[0].EquityListingId.Should().Be(oldId);
        rows[0].Close.Should().Be(12m);
        (
            await DbContext
                .Set<EquityListing>()
                .AsNoTracking()
                .SingleAsync(row => row.Id == us.Presentation.EquityListingId)
        )
            .Active.Should()
            .BeTrue();
        (await DbContext.Set<EquityListing>().AsNoTracking().SingleAsync(row => row.Id == newId))
            .Active.Should()
            .BeTrue();
    }

    [Fact]
    public async Task SameSecurityReappearingWithoutAnEffectiveRetirementKeepsItsListingIdentity()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var original = Listing();
        original.DirectorySnapshotId = await snapshots.Reconcile(Snapshot(0, original));
        var id = await importer.ImportListing(original);
        var other = Listing("PTEDP0AM0009", "OTHER");
        await snapshots.Reconcile(Snapshot(1, other));
        original.DirectorySnapshotId = await snapshots.Reconcile(Snapshot(2, original, other));
        (await importer.ImportListing(original)).Should().Be(id);
        (await importer.ImportListing(original)).Should().Be(id);
        (await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == id))
            .Active.Should()
            .BeTrue();
    }

    [Fact]
    public async Task OlderOrConflictingSnapshotCannotReverseCurrentEligibility()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var original = Listing();
        var currentId = await snapshots.Reconcile(Snapshot(2, original));
        var stale = () => snapshots.Reconcile(Snapshot(1, original));
        await stale.Should().ThrowAsync<InvalidDataException>();
        var conflicting = () => snapshots.Reconcile(Snapshot(2, Listing("PTEDP0AM0009")));
        await conflicting.Should().ThrowAsync<InvalidDataException>();
        (await DbContext.Set<EquityDirectorySnapshotState>().SingleAsync())
            .SourceRecordId.Should()
            .Be(currentId);
        (await DbContext.Set<EquityDirectorySourceRecord>().CountAsync()).Should().Be(1);
    }

    // One company's two Xetra shares, as Commerzbank's old and new ISINs are: both carry its source identifier and LEI.
    private static EquityDirectoryListingInput CompanyLine(string isin, string ticker)
    {
        var line = XetraLine(isin, ticker);
        line.SourceIssuerIdentifier = "company";
        line.IssuerName = "Source company";
        line.LegalEntityIdentifier = "213800AKSTYRLHY3X497";
        line.RelatedIsins = ["DE000A41YE64", "DE000CBK1001"];
        return line;
    }

    private async Task<Guid?> CurrentPresentation(Guid listingId)
    {
        DbContext.ChangeTracker.Clear();
        var issuerId = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == listingId)
            .Select(row => row.Security.EquityIssuerId)
            .SingleAsync();
        return await new EquityIssuerRepository(DbContext)
            .GetCurrentDirectory()
            .Where(issuer => issuer.Id == issuerId)
            .Select(issuer => (Guid?)issuer.Presentation.EquityListingId)
            .SingleOrDefaultAsync();
    }

    [Fact]
    public async Task ACaptureThatWithdrawsThePresentedLine_KeepsTheCompanyUnderItsRemainingLine()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var old = CompanyLine("DE000A41YE64", "CBK0");
        old.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(0, false, old));
        var oldId = await importer.ImportListing(old);
        var current = CompanyLine("DE000CBK1001", "CBK");
        current.DirectorySnapshotId = await snapshots.Reconcile(
            XetraSnapshot(1, false, old, current)
        );
        var currentId = await importer.ImportListing(current);
        (await CurrentPresentation(oldId))
            .Should()
            .Be(oldId, "a healthy presented line is never displaced");

        await snapshots.Reconcile(XetraSnapshot(2, false, current));

        (await Active(oldId)).Should().BeFalse();
        (await CurrentPresentation(oldId)).Should().Be(currentId);
    }

    [Fact]
    public async Task ALineImportedAfterThePresentedLineWasWithdrawn_TakesThePresentation()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var old = CompanyLine("DE000A41YE64", "CBK");
        old.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(0, false, old));
        var oldId = await importer.ImportListing(old);
        // The venue renumbers the share: the same ticker now trades under a new ISIN.
        var reissued = CompanyLine("DE000CBK1001", "CBK");
        reissued.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(1, false, reissued));
        (await CurrentPresentation(oldId))
            .Should()
            .BeNull("nothing can present the company until its new line is written");

        var reissuedId = await importer.ImportListing(reissued);

        (await CurrentPresentation(oldId)).Should().Be(reissuedId);
    }

    [Fact]
    public async Task TheRecurringReconcile_MovesAStrandedPresentationOnce()
    {
        var stranded = StrandedIssuer(cik: null, out var strandedLive);
        var filer = StrandedIssuer(cik: "0009990001", out _);
        DbContext.AddRange(stranded, filer);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var reconciler = new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        (await reconciler.Reconcile(["MTAH"])).Should().Be(1);
        (await reconciler.Reconcile(["MTAH"])).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentations = await DbContext
            .Set<EquityIssuerPresentation>()
            .ToDictionaryAsync(row => row.EquityIssuerId, row => row.EquityListingId);
        presentations[stranded.Id].Should().Be(strandedLive.Id);
        presentations[filer.Id]
            .Should()
            .Be(filer.Presentation.EquityListingId, "the SEC sync owns a filer's presentation");
    }

    [Fact]
    public async Task TheRecurringReconcile_HandsAThinLineToTheBusiestLineOfItsMarketOnce()
    {
        // Eiffage, read 2026-12-09: presented by its dollar line XPMC:FGRMC, which traded 1,035 shares in 30 days
        // while XPAR:FGR traded 4.68 million.
        var issuer = new EquityIssuer { Name = "Eiffage" };
        var security = new EquitySecurity { Issuer = issuer, Isin = "FR0000130452" };
        issuer.Securities.Add(security);
        EquityListing Line(string mic, string ticker, string currency)
        {
            var listing = new EquityListing
            {
                Security = security,
                Ticker = ticker,
                MarketIdentifierCode = mic,
                MarketCountryCode = "FR",
                TradingCurrency = currency,
                QuoteUnitMultiplier = 1m,
                IdentityState = EquityIdentityState.Verified,
                IdentitySourceUrl = "https://live.euronext.com/en/markets/paris/equities/list",
                Active = true,
                IsDirectoryListed = true,
            };
            security.Listings.Add(listing);
            return listing;
        }
        var dollars = Line("XPMC", "FGRMC", "USD");
        var paris = Line("XPAR", "FGR", "EUR");
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = dollars };
        DbContext.Add(issuer);
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        EquityDailyStockPrice Bar(EquityListing line, long volume) =>
            new()
            {
                EquityListingId = line.Id,
                SourceTicker = line.Ticker,
                Date = yesterday,
                Open = 140m,
                High = 140m,
                Low = 140m,
                Close = 140m,
                AdjustedClose = 140m,
                Volume = volume,
            };
        DbContext.AddRange(Bar(dollars, 1_035), Bar(paris, 4_680_161));
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var reconciler = new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        (await reconciler.Reconcile(["MTAH"])).Should().Be(1);
        (await reconciler.Reconcile(["MTAH"])).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentation = await DbContext
            .Set<EquityIssuerPresentation>()
            .SingleAsync(row => row.EquityIssuerId == issuer.Id);
        presentation.EquityListingId.Should().Be(paris.Id);
        presentation.PreviousEquityListingId.Should().Be(dollars.Id);
    }

    // A US line that never traded gives its company to the trading home listing once, whatever the CIK and wherever SEC lists
    // the line. One SEC first listed this week has no history yet, and one that traded last month is not silent.
    [Theory]
    [InlineData("OTC", 200, null, true)]
    [InlineData("OTC", 200, 100, true)]
    [InlineData("Nasdaq", 200, 100, true)]
    [InlineData("Nasdaq", 200, null, true)]
    [InlineData("Nasdaq", 5, null, false)]
    [InlineData("OTC", 5, null, false)]
    [InlineData("OTC", 200, 30, false)]
    public async Task TheRecurringReconcile_HandsASilentUsLinesCompanyToItsHomeListingOnce(
        string exchange,
        int firstListedDaysAgo,
        int? usTradedDaysAgo,
        bool moves
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ABCDF",
            Name: "Home Listed Corp",
            Cik: "2073972"
        );
        issuer.StateOfIncorporation = "A1";
        var us = issuer.Presentation.Listing;
        var security = new EquitySecurity
        {
            Issuer = issuer,
            SecurityType = EquitySecurityKind.OrdinaryShare,
        };
        var home = new EquityListing
        {
            Security = security,
            Ticker = "ABCD",
            MarketIdentifierCode = "XTSE",
            MarketCountryCode = "CA",
            TradingCurrency = "CAD",
            QuoteUnitMultiplier = 1m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://example.org/directory",
            IsDirectoryListed = true,
        };
        security.Listings.Add(home);
        issuer.Securities.Add(security);
        DbContext.Add(issuer);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        SecTickerDirectoryObservation Observed(string cik, string ticker, int daysAgo) =>
            new()
            {
                Cik = cik,
                Ticker = ticker,
                Exchange = exchange,
                FirstObservedOn = today.AddDays(-daysAgo),
                LastObservedOn = today,
            };
        // The directory's first capture, which dates every line found on it only as "that day or earlier".
        DbContext.Add(Observed("320193", "AAPL", 200));
        DbContext.Add(Observed("2073972", "ABCDF", firstListedDaysAgo));
        void Bar(EquityListing line, int daysAgo) =>
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = line.Id,
                    SourceTicker = line.Ticker,
                    Date = today.AddDays(-daysAgo),
                    Open = 2m,
                    High = 2m,
                    Low = 2m,
                    Close = 2m,
                    AdjustedClose = 2m,
                    Volume = 100,
                }
            );
        Bar(home, 1);
        if (usTradedDaysAgo is { } days)
            Bar(us, days);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var reconciler = new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        Task<int> Pass() =>
            reconciler.Reconcile(
                EquityMarketCatalog.ExtendedSessionCodes,
                EquityMarketCatalog.MarketCurrencies,
                EquityMarketCatalog.OrdinaryPresentedCodes
            );

        (await Pass()).Should().Be(moves ? 1 : 0);
        (await Pass()).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentation = await DbContext.Set<EquityIssuerPresentation>().SingleAsync();
        presentation.EquityListingId.Should().Be(moves ? home.Id : us.Id);
        presentation.PreviousEquityListingId.Should().Be(moves ? us.Id : null);
    }

    // The nominating query and the rule must agree: an issuer nominated but never moved would hold a place in every batch.
    [Fact]
    public async Task TheRecurringReconcile_MovesAPreferredPresentationToItsOrdinaryLineOnce()
    {
        EquityIssuer Company(
            string name,
            string country,
            string mic,
            string cik = null,
            int ordinaryLines = 1
        )
        {
            var issuer = new EquityIssuer { Name = name, Cik = cik };
            EquityListing Line(string ticker, EquitySecurityKind kind)
            {
                var security = new EquitySecurity
                {
                    Issuer = issuer,
                    SecurityType = kind,
                    SharesOutstanding = 1_000,
                    MarketCapitalization = 5_000,
                };
                var listing = new EquityListing
                {
                    Security = security,
                    Ticker = ticker,
                    MarketIdentifierCode = mic,
                    MarketCountryCode = country,
                    TradingCurrency = country == "KR" ? "KRW" : "BRL",
                    QuoteUnitMultiplier = 1m,
                    IdentityState = EquityIdentityState.Verified,
                    IdentitySourceUrl = "https://example.org/directory",
                    Active = true,
                    IsDirectoryListed = true,
                };
                security.Listings.Add(listing);
                issuer.Securities.Add(security);
                return listing;
            }
            var preferred = Line(name + "P", EquitySecurityKind.PreferredShare);
            for (var line = 0; line < ordinaryLines; line++)
                Line(name + "O" + line, EquitySecurityKind.OrdinaryShare);
            issuer.Presentation = new EquityIssuerPresentation
            {
                Issuer = issuer,
                Listing = preferred,
            };
            return issuer;
        }
        var moving = Company("MOVE", "KR", "XKRX");
        EquityIssuer[] staying =
        [
            Company("NONE", "KR", "XKRX", ordinaryLines: 0),
            Company("TWO", "KR", "XKRX", ordinaryLines: 2),
            Company("FILER", "KR", "XKRX", cik: "0009990002"),
            Company("ELSE", "BR", "BVMF"),
        ];
        DbContext.Add(moving);
        DbContext.AddRange(staying.Cast<object>());
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        DbContext.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = moving.Presentation.Listing.Id,
                SourceTicker = "MOVEP",
                Date = yesterday,
                Open = 5m,
                High = 5m,
                Low = 5m,
                Close = 5m,
                AdjustedClose = 5m,
                Volume = 1_000_000,
            }
        );
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var reconciler = new EquityPresentationReconciler(factory);
        var preferredId = moving.Presentation.Listing.Id;
        var ordinaryId = moving
            .Securities.Single(row => row.SecurityType == EquitySecurityKind.OrdinaryShare)
            .Listings.Single()
            .Id;
        Task<int> Pass() =>
            reconciler.Reconcile(
                EquityMarketCatalog.ExtendedSessionCodes,
                EquityMarketCatalog.MarketCurrencies,
                EquityMarketCatalog.OrdinaryPresentedCodes
            );

        await using (var scope = factory.CreateAsyncScope())
            (
                await scope
                    .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
                    .GetReplaceablePresentationIssuerIds(
                        EquityMarketCatalog.ExtendedSessionCodes,
                        EquityMarketCatalog.MarketCurrencies,
                        EquityMarketCatalog.OrdinaryPresentedCodes
                    )
                    .ToListAsync()
            )
                .Should()
                .Equal(moving.Id);
        // Only the preferred line trades, so the first pass also asks the busier rule to move the company back.
        (await Pass())
            .Should()
            .Be(1);
        (await Pass()).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentations = await DbContext
            .Set<EquityIssuerPresentation>()
            .ToDictionaryAsync(row => row.EquityIssuerId);
        presentations[moving.Id].EquityListingId.Should().Be(ordinaryId);
        presentations[moving.Id].PreviousEquityListingId.Should().Be(preferredId);
        foreach (var issuer in staying)
            presentations[issuer.Id]
                .EquityListingId.Should()
                .Be(issuer.Presentation.EquityListingId, issuer.Name);
        var pairs = await DbContext
            .Set<EquitySecurity>()
            .Select(row => new
            {
                row.EquityIssuerId,
                row.SharesOutstanding,
                row.MarketCapitalization,
            })
            .ToListAsync();
        pairs
            .Should()
            .AllSatisfy(row =>
                (row.SharesOutstanding == 0 && row.MarketCapitalization == 0)
                    .Should()
                    .Be(row.EquityIssuerId == moving.Id)
            );
    }

    private static EquityIssuer StrandedIssuer(string cik, out EquityListing live)
    {
        var issuer = new EquityIssuer { Name = "Stranded " + (cik ?? "company"), Cik = cik };
        EquityListing Line(string isin, string ticker, bool active)
        {
            var security = new EquitySecurity { Issuer = issuer, Isin = isin };
            var listing = new EquityListing
            {
                Security = security,
                Ticker = ticker,
                MarketIdentifierCode = "XETR",
                MarketCountryCode = "DE",
                TradingCurrency = "EUR",
                QuoteUnitMultiplier = 1m,
                IdentityState = EquityIdentityState.Verified,
                IdentitySourceUrl = "https://www.xetra.com/instruments.csv",
                Active = active,
                IsDirectoryListed = active,
            };
            security.Listings.Add(listing);
            issuer.Securities.Add(security);
            return listing;
        }
        var withdrawn =
            cik == null ? Line("DE000A41YE64", "CBK0", false) : Line("DE0007164600", "SAP0", false);
        live = cik == null ? Line("DE000CBK1001", "CBK", true) : Line("DE0007236101", "SIE", true);
        issuer.Presentation = new EquityIssuerPresentation { Issuer = issuer, Listing = withdrawn };
        return issuer;
    }

    // London moved a share from pence to euros under the same symbol. The pence line ends and a euro line opens,
    // so no price in one unit is ever read in the other; the next capture finds the euro line again.
    [Fact]
    public async Task ALineTheVenueRequotesInAnotherUnit_EndsAndItsSuccessorOpens()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var importer = new EquityDirectoryIdentityImporter(factory);
        var pence = CompanyLine("DE000CBK1001", "CBK");
        pence.TradingCurrency = "GBP";
        pence.QuoteUnitMultiplier = 0.01m;
        pence.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(0, false, pence));
        var penceId = await importer.ImportListing(pence);
        var euros = CompanyLine("DE000CBK1001", "CBK");
        euros.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(1, false, euros));

        var euroId = await importer.ImportListing(euros);

        euroId.Should().NotBe(penceId);
        (await Active(penceId)).Should().BeFalse();
        (await Active(euroId)).Should().BeTrue();
        (await CurrentPresentation(euroId)).Should().Be(euroId);
        euros.DirectorySnapshotId = await snapshots.Reconcile(XetraSnapshot(2, false, euros));
        (await importer.ImportListing(euros)).Should().Be(euroId);
        (await Active(penceId)).Should().BeFalse();
    }

    // A second source's empty proven capture speaks only for itself: a line the first source's own identifier still
    // lists stays, or one source listing nothing would unlist another's whole market.
    [Fact]
    public async Task AnEmptyProvenCapture_KeepsTheLinesAnotherSourceStillLists()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var fund = SourceLine("fund", "BOVA11", EquitySecurityKind.ExchangeTradedFund);
        fund.DirectorySnapshotId = await snapshots.Reconcile(SourceSnapshot(0, true, fund));
        var fundId = await new EquityDirectoryIdentityImporter(factory).ImportListing(fund);
        var other = SourceSnapshot(1, true);
        other.Source = "second-directory";
        other.EvidenceSource = "second-directory-snapshot";
        other.SourceRecordKey = "https://example.org/second/products";
        other.ProvesNoListing = true;

        await snapshots.Reconcile(other);

        (await Active(fundId)).Should().BeTrue();
    }

    [Fact]
    public async Task EmptySnapshotCannotWithdrawEveryListing()
    {
        await using var services = Services();
        var snapshots = new EquityDirectorySnapshotManager(
            services.GetRequiredService<IServiceScopeFactory>()
        );
        var empty = () => snapshots.Reconcile(Snapshot(0));
        await empty.Should().ThrowAsync<InvalidDataException>();
        (await DbContext.Set<EquityDirectorySnapshotState>().CountAsync()).Should().Be(0);
    }

    // An empty capture withdraws every listed line of its half on the venue, while a source keyed on its own listing
    // identifiers withdraws only its own claims, so it cannot prove its market lists none.
    [Fact]
    public async Task AnEmptyCaptureFromASourceKeyedOnItsOwnListings_CannotProveTheMarketListsNone()
    {
        await using var services = Services();
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var snapshots = new EquityDirectorySnapshotManager(factory);
        var fund = SourceLine("fund", "BOVA11", EquitySecurityKind.ExchangeTradedFund);
        fund.DirectorySnapshotId = await snapshots.Reconcile(SourceSnapshot(0, true, fund));
        var fundId = await new EquityDirectoryIdentityImporter(factory).ImportListing(fund);
        var proven = SourceSnapshot(1, true);
        proven.ProvesNoListing = true;

        var reconcile = () => snapshots.Reconcile(proven);

        await reconcile
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage(
                "A source keyed on its own listing identifiers cannot prove its market lists none."
            );
        (await Active(fundId)).Should().BeTrue();
        (
            await DbContext
                .Set<EquityDirectorySnapshotState>()
                .AsNoTracking()
                .SingleAsync(row => row.Source == "official-directory")
        )
            .ObservedAt.Should()
            .Be(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
    }
}
