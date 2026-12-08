using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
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

        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(1);
        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentations = await DbContext
            .Set<EquityIssuerPresentation>()
            .ToDictionaryAsync(row => row.EquityIssuerId, row => row.EquityListingId);
        presentations[stranded.Id].Should().Be(strandedLive.Id);
        presentations[filer.Id]
            .Should()
            .Be(filer.Presentation.EquityListingId, "the SEC sync owns a filer's presentation");
    }

    // Recorded 2026-12-08: Eiffage presented by its dollar line on a Paris segment beside its euro Paris line, and
    // Tetragon, whose Amsterdam line trades only in dollars. The nomination must pick exactly the company the rule moves.
    [Fact]
    public async Task TheRecurringReconcile_MovesALineQuotedOutsideItsMarketsCurrencyOnce()
    {
        var eiffage = new EquityIssuer { Name = "EIFFAGE" };
        var eiffageShare = new EquitySecurity { Issuer = eiffage, Isin = "FR0000130452" };
        eiffage.Securities.Add(eiffageShare);
        var dollars = VerifiedLine(eiffageShare, "FR", "XPMC", "FGRMC", "USD");
        var euros = VerifiedLine(eiffageShare, "FR", "XPAR", "FGR", "EUR");
        eiffage.Presentation = new EquityIssuerPresentation { Issuer = eiffage, Listing = dollars };
        var tetragon = new EquityIssuer { Name = "Tetragon Financial Group Limited" };
        var tetragonShare = new EquitySecurity { Issuer = tetragon, Isin = "GG00B1RMC548" };
        tetragon.Securities.Add(tetragonShare);
        var amsterdam = VerifiedLine(tetragonShare, "NL", "XAMS", "TFG", "USD");
        VerifiedLine(tetragonShare, "GB", "XLON", "TFGS", "GBP");
        tetragon.Presentation = new EquityIssuerPresentation
        {
            Issuer = tetragon,
            Listing = amsterdam,
        };
        DbContext.AddRange(eiffage, tetragon);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var reconciler = new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(1);
        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentations = await DbContext
            .Set<EquityIssuerPresentation>()
            .ToDictionaryAsync(row => row.EquityIssuerId, row => row.EquityListingId);
        presentations[eiffage.Id].Should().Be(euros.Id);
        presentations[tetragon.Id].Should().Be(amsterdam.Id);
    }

    // Recorded 2026-12-08: Konami presented by its yen line in London, Eutelsat by its euro line in London and Hammerson
    // by its sterling line in Dublin. None has a line of its market's currency in that country, so each moves to its
    // share's line in the ISIN's country (Hammerson's quoted in pence).
    [Fact]
    public async Task TheRecurringReconcile_MovesALineQuotedOutsideItsMarketsCurrencyToTheIsinCountry()
    {
        var konami = new EquityIssuer { Name = "コナミグループ株式会社" };
        var konamiShare = new EquitySecurity
        {
            Issuer = konami,
            Isin = "JP3300200007",
            SecurityType = EquitySecurityKind.OrdinaryShare,
        };
        konami.Securities.Add(konamiShare);
        var konamiLondon = VerifiedLine(konamiShare, "GB", "XLON", "KNM", "JPY");
        var konamiTokyo = VerifiedLine(konamiShare, "JP", "XTKS", "9766", "JPY");
        konami.Presentation = new EquityIssuerPresentation
        {
            Issuer = konami,
            Listing = konamiLondon,
        };
        var eutelsat = new EquityIssuer { Name = "EUTELSAT COMMUNICATIONS" };
        var eutelsatShare = new EquitySecurity { Issuer = eutelsat, Isin = "FR0010221234" };
        eutelsat.Securities.Add(eutelsatShare);
        var eutelsatLondon = VerifiedLine(eutelsatShare, "GB", "XLON", "ETL", "EUR");
        var eutelsatParis = VerifiedLine(eutelsatShare, "FR", "XPAR", "ETL", "EUR");
        eutelsat.Presentation = new EquityIssuerPresentation
        {
            Issuer = eutelsat,
            Listing = eutelsatLondon,
        };
        var hammerson = new EquityIssuer { Name = "HAMMERSON PLC" };
        var hammersonShare = new EquitySecurity { Issuer = hammerson, Isin = "GB00BRJQ8J25" };
        hammerson.Securities.Add(hammersonShare);
        var hammersonDublin = VerifiedLine(hammersonShare, "IE", "XMSM", "HMSO", "GBP");
        var hammersonLondon = VerifiedLine(hammersonShare, "GB", "XLON", "HMSO", "GBP");
        hammersonLondon.QuoteUnitMultiplier = 0.01m;
        hammerson.Presentation = new EquityIssuerPresentation
        {
            Issuer = hammerson,
            Listing = hammersonDublin,
        };
        DbContext.AddRange(konami, eutelsat, hammerson);
        await DbContext.SaveChangesAsync();
        await using var services = Services();
        var reconciler = new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(3);
        (await reconciler.Reconcile(["MTAH"], EquityMarketCatalog.MarketCurrencies)).Should().Be(0);

        DbContext.ChangeTracker.Clear();
        var presentations = await DbContext
            .Set<EquityIssuerPresentation>()
            .ToDictionaryAsync(row => row.EquityIssuerId, row => row.EquityListingId);
        presentations[konami.Id].Should().Be(konamiTokyo.Id);
        presentations[eutelsat.Id].Should().Be(eutelsatParis.Id);
        presentations[hammerson.Id].Should().Be(hammersonLondon.Id);
    }

    private static EquityListing VerifiedLine(
        EquitySecurity security,
        string country,
        string mic,
        string ticker,
        string currency
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            Ticker = ticker,
            MarketIdentifierCode = mic,
            MarketCountryCode = country,
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://live.euronext.com/en/markets",
            Active = true,
            IsDirectoryListed = true,
        };
        security.Listings.Add(listing);
        return listing;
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
