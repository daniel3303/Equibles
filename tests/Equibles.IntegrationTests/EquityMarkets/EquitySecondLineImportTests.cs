using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Gleif;
using Equibles.Integrations.Gleif.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: a quotation the company never requested joins the security that holds its exact ISIN on another market as a
// second line, and changes nothing else of the company. Rows and register lines are Xetra's file and ESMA's register as
// recorded on 2026-12-22; the companies are held as production held them then.
[Collection(ParadeDbCollection.Name)]
public partial class EquitySecondLineImportTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string List =
        "https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Tradable-Instruments-Xetra";
    private const string Amazon = "US0231351067";
    private const string Berkshire = "US0846707026";
    private const string Rio = "GB0007188757";
    private const string Nokia = "FI0009000681";
    private const string Carlsberg = "DK0010181759";
    private const string Accenture = "IE00B4BNMY34";
    private const string Nestle = "CH0038863350";
    private const string Bawag = "AT0000BAWAG2";
    private const string DestinyTech = "US25063F1075";

    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");

    private static readonly EquityMarketDirectoryRow[] Rows =
    [
        Row(Amazon, "AMZ", "AMAZON.COM INC.    DL-,01", "XNAS"),
        Row(Berkshire, "BRYN", "BERKSH. H.B NEW DL-,00333", "XNYS"),
        Row(Rio, "RIO1", "RIO TINTO PLC      LS-,10", "XLON"),
        Row(Nokia, "NOA3", "NOKIA OYJ EO-,06", "XHEL"),
        Row(Carlsberg, "CBGB", "CARLSBERG A/S NAM. B DK20", "XCSE"),
        Row(Accenture, "CSA", "ACCENTURE A   DL-,0000225", "XNYS"),
        Row(Nestle, "NESR", "NESTLE NAM.        SF-,10", "XSWX"),
        Row(Bawag, "0B2", "BAWAG GROUP AG", "XWBO"),
        Row(DestinyTech, "W8K", "DESTINY TECH100 INC.", "XNYS"),
    ];

    // ESMA's live XETB lines, none requested by its company: LEI, CFI, notional currency and relevant trading venue. ESMA
    // files no line for Destiny Tech100, and names another LEI for Nestlé than the one it is held under.
    private static readonly Dictionary<
        string,
        (string Lei, string Cfi, string Currency, string Venue)
    > Register = new(StringComparer.Ordinal)
    {
        [Amazon] = ("ZXTILKJKG63JELOEG630", "ESVUFR", "USD", "MUNB"),
        [Berkshire] = ("5493000C01ZX7D35SD85", "ESVUFR", "USD", "XETB"),
        [Rio] = ("213800YOEO5OQ72G2R82", "ESVUFR", "GBP", "MUNB"),
        [Nokia] = ("549300A0JPRWG1KI7U06", "ESVUFR", "EUR", "DHEL"),
        [Carlsberg] = ("5299001O0WJQYB5GYZ19", "ESEUFN", "DKK", "XCSE"),
        [Accenture] = ("5493000EWHDSR3MZWH98", "ESVUFR", "USD", "MUNB"),
        [Nestle] = ("549300PZN3NFSOUXLC42", "ESVTFR", "CHF", "STUB"),
        [Bawag] = ("529900S9YO2JHTIIDG38", "ESVUFB", "EUR", "WBAH"),
        [AlphabetA] = ("5493006MHB84DD0ZWV18", "ESVUFR", "USD", "MUNB"),
        [AlphabetC] = ("5493006MHB84DD0ZWV18", "ESNUFR", "USD", "MUNB"),
    };

    private static readonly string[] Admitted = ["AMZ", "BRYN", "CBGB", "NOA3", "RIO1"];

    [Fact]
    public async Task HeldShares_GainASecondLineAndTheirCompaniesStayAsTheyWere()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        var before = await Companies();

        var first = await Import(services, Xetra);

        (first.Error, first.Imported, first.SecondLines, first.Requested, first.Failed)
            .Should()
            .Be((null, 5, 5, 0, 0));
        first.Skipped.Should().Be(4, "not held by CUSIP, another LEI, not held, not registered");
        (await Companies()).Should().Be(before);
        var lines = await XetraLines();
        lines.Select(line => line.Ticker).Should().Equal(Admitted);
        lines
            .Should()
            .OnlyContain(line =>
                line.Active
                && line.IsSecondLine
                && line.IsDirectoryListed
                && line.IdentityState == EquityIdentityState.Verified
                && line.TradingCurrency == "EUR"
                && line.MarketCountryCode == "DE"
            );
        lines.Single(line => line.Ticker == "AMZ").Security.Isin.Should().Be(Amazon);

        // Amazon still has no LEI and no company the name Xetra states, which never makes a second line due again.
        var second = await Import(services, Xetra);

        (second.Current, second.Imported, second.SecondLines, second.Skipped, second.Failed)
            .Should()
            .Be((5, 0, 5, 4, 0));
        (await Companies()).Should().Be(before);
    }

    [Fact]
    public async Task ASecondLine_NeverPresentsItsCompanyEvenWithNoOtherLineLeft()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        var before = await Presentations();
        // Copenhagen and Helsinki stop listing the shares: Carlsberg's only healthy lines are its second lines.
        await DbContext
            .Set<EquityListing>()
            .Where(line =>
                line.MarketIdentifierCode == "XCSE" || line.MarketIdentifierCode == "XHEL"
            )
            .ExecuteUpdateAsync(set =>
                set.SetProperty(line => line.Active, false)
                    .SetProperty(line => line.IsDirectoryListed, false)
            );

        var moved = await new EquityPresentationReconciler(
            services.GetRequiredService<IServiceScopeFactory>()
        ).Reconcile(
            EquityMarketCatalog.ExtendedSessionCodes,
            EquityMarketCatalog.MarketCurrencies,
            EquityMarketCatalog.OrdinaryPresentedCodes
        );

        moved.Should().Be(0);
        (await Presentations()).Should().Be(before);

        // The next pass withdraws the two lines whose share no other market holds any more, and keeps the rest.
        var next = await Import(services, Xetra);

        (next.Current, next.Imported).Should().Be((3, 0));
        (await XetraLines())
            .Where(line => line.Active)
            .Select(line => line.Ticker)
            .Should()
            .Equal("AMZ", "BRYN", "RIO1");
        (await Presentations()).Should().Be(before);
    }

    [Fact]
    public async Task AMarketTakenOffTheList_LosesItsSecondLinesOnTheNextPass()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        var before = await Companies();

        var off = await Import(services, Xetra with { SecondLineCodes = [] });

        (off.SecondLines, off.Imported, off.Skipped).Should().Be((0, 0, 9));
        (await XetraLines()).Should().OnlyContain(line => !line.Active && !line.IsDirectoryListed);
        (await Companies()).Should().Be(before);

        // Listed again, each line comes back as the same row with its history.
        var ids = (await XetraLines()).Select(line => line.Id).ToList();
        (await Import(services, Xetra)).Imported.Should().Be(5);
        var back = await XetraLines();
        back.Should().OnlyContain(line => line.Active && line.IsSecondLine);
        back.Select(line => line.Id).Should().Equal(ids);
    }

    // Once the company requests the line it is a full line of the company, written as every requested line is.
    [Fact]
    public async Task ASecondLineTheCompanyRequests_LosesTheMarker()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await Import(services, Xetra);
        await DbContext
            .Set<FirdsInstrumentRecord>()
            .Where(line => line.Isin == Nokia)
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.IssuerRequested, true));

        var next = await Import(services, Xetra);

        (next.Requested, next.SecondLines, next.Imported, next.Current).Should().Be((1, 4, 1, 4));
        var line = (await XetraLines()).Single(row => row.Ticker == "NOA3");
        (line.Active, line.IsSecondLine).Should().Be((true, false));
        line.Security.Issuer.NameAliases.Should().Contain("NOKIA OYJ EO-,06");
        (await Import(services, Xetra)).Current.Should().Be(5);
    }

    [Fact]
    public async Task AShareHeldOnlyThroughAnotherSecondLine_IsRefused()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        await DbContext
            .Set<EquityListing>()
            .Where(line => line.MarketIdentifierCode == "XHEL")
            .ExecuteUpdateAsync(set => set.SetProperty(line => line.IsSecondLine, true));

        await Import(services, Xetra);

        (await XetraLines())
            .Select(line => line.Ticker)
            .Should()
            .Equal(Admitted.Where(symbol => symbol != "NOA3"));
    }

    // The gate reads the store before the write's transaction, so the write asks again under its locks.
    [Fact]
    public async Task AWriteWhoseShareNoOtherMarketHoldsAnyMore_IsRefused()
    {
        await using var services = Services();
        await SeedHeld();
        await SeedRegister();
        var before = await Companies();
        var rio = await DbContext.Set<EquitySecurity>().SingleAsync(row => row.Isin == Rio);
        var accenture = await DbContext
            .Set<EquitySecurity>()
            .SingleAsync(row => row.Isin == Accenture);
        var importer = new EquityDirectoryIdentityImporter(
            services.GetRequiredService<IServiceScopeFactory>()
        );

        var unheld = () => importer.ImportListing(Input(Accenture, "CSA", accenture.Id));
        var wrongShare = () => importer.ImportListing(Input(Rio, "RIO1", accenture.Id));
        var otherLei = () =>
            importer.ImportListing(Input(Rio, "RIO1", rio.Id, lei: Register[Accenture].Lei));

        await unheld.Should().ThrowAsync<InvalidDataException>();
        await wrongShare.Should().ThrowAsync<InvalidDataException>();
        await otherLei.Should().ThrowAsync<InvalidDataException>();
        (await XetraLines()).Should().BeEmpty();
        (await Companies()).Should().Be(before);
    }

    private static EquityDirectoryListingInput Input(
        string isin,
        string symbol,
        Guid securityId,
        string lei = null
    ) =>
        new()
        {
            Source = "xetra",
            SourceIssuerIdentifier = Register[isin].Lei,
            IssuerName = symbol,
            LegalEntityIdentifier = lei ?? Register[isin].Lei,
            RelatedIsins = [isin],
            Isin = isin,
            ProvenSecurityId = securityId,
            SecondLine = true,
            Ticker = symbol,
            MarketIdentifierCode = "XETR",
            MarketCountryCode = "DE",
            TradingCurrency = "EUR",
            QuoteUnitMultiplier = 1m,
            SourceUrl = $"{List}#{isin}-XETR",
            PayloadJson = "{}",
        };

    private static EquityMarketDirectoryRow Row(
        string isin,
        string symbol,
        string name,
        string primaryMarket
    ) =>
        new()
        {
            Isin = isin,
            MarketIdentifierCode = "XETR",
            Symbol = symbol,
            Name = name,
            ReportedCurrency = "EUR",
            StatedPrimaryMarketIdentifierCode = primaryMarket,
            SourceUrl = new Uri($"{List}#{isin}-XETR"),
        };

    private async Task SeedHeld()
    {
        // The US shares: Amazon records its own CUSIP, Berkshire's B share only the claim on its ticker, and Accenture's
        // Irish ISIN embeds no CUSIP, so no US rule holds it.
        var amazon = Company("Amazon Com Inc", "1018724", null, (Amazon, "023135106"));
        AddLine(amazon, "US", null, "AMZN", "USD");
        var berkshire = Company("Berkshire Hathaway Inc", "1067983", null, (Berkshire, null));
        AddLine(berkshire, "US", null, "BRK-B", "USD");
        var accenture = Company("Accenture plc", "1467373", null, (Accenture, "G1151C101"));
        AddLine(accenture, "US", null, "ACN", "USD");
        var rio = Company("Rio Tinto PLC", "863064", Register[Rio].Lei, (Rio, null));
        AddLine(rio, "GB", "XLON", "RIO", "GBP");
        AddLine(rio, "US", null, "RTPPF", "USD");
        // Presented in New York, held in Helsinki: an EEA share, whose line in any EEA market would read as home.
        var nokia = Company("Nokia Corp", "924613", Register[Nokia].Lei, (Nokia, null));
        AddLine(nokia, "US", null, "NOK", "USD");
        AddLine(nokia, "FI", "XHEL", "NOKIA", "EUR");
        var carlsberg = Company("CARLSBERG A/S", null, Register[Carlsberg].Lei, (Carlsberg, null));
        AddLine(carlsberg, "DK", "XCSE", "CARL-B", "DKK");
        var nestle = Company("Nestlé AG", null, "KY37LUS27QQX7BB93L28", (Nestle, null));
        AddLine(nestle, "CH", "XSWX", "NESN", "CHF");
        var destiny = Company("Destiny Tech100 Inc.", "1843974", null, (DestinyTech, "25063F107"));
        AddLine(destiny, "US", null, "DXYZ", "USD");
        DbContext
            .Set<EquityIssuer>()
            .AddRange(amazon, berkshire, accenture, rio, nokia, carlsberg, nestle, destiny);
        DbContext
            .Set<EquityListingCusipEvidence>()
            .Add(
                new EquityListingCusipEvidence
                {
                    Issuer = berkshire,
                    ListedTicker = "BRK-B",
                    Cusip = "084670702",
                }
            );
        await DbContext.SaveChangesAsync();
    }

    private static EquityIssuer Company(
        string name,
        string cik,
        string lei,
        (string Isin, string Cusip) share
    )
    {
        var issuer = new EquityIssuer
        {
            Name = name,
            Cik = cik,
            LegalEntityIdentifier = lei,
        };
        issuer.Securities.Add(
            new EquitySecurity
            {
                Issuer = issuer,
                Isin = share.Isin,
                Cusip = share.Cusip,
            }
        );
        return issuer;
    }

    // The first line added presents the company.
    private static void AddLine(
        EquityIssuer issuer,
        string country,
        string mic,
        string ticker,
        string currency
    )
    {
        var security = issuer.Securities.Single();
        var listing = new EquityListing
        {
            Security = security,
            Ticker = ticker,
            MarketCountryCode = country,
            MarketIdentifierCode = mic,
            // No US listing is ever verified.
            IdentityState =
                country == "US" ? EquityIdentityState.Legacy : EquityIdentityState.Verified,
            TradingCurrency = currency,
            QuoteUnitMultiplier = 1m,
            IdentitySourceUrl = "https://example.org/venue/" + ticker,
            IsDirectoryListed = true,
        };
        security.Listings.Add(listing);
        issuer.Presentation ??= new EquityIssuerPresentation { Issuer = issuer, Listing = listing };
    }

    private async Task SeedRegister()
    {
        var now = DateTime.UtcNow;
        DbContext
            .Set<FirdsImportRun>()
            .Add(
                new FirdsImportRun
                {
                    Authority = "ESMA",
                    Kind = FirdsFileKind.Full,
                    FileName = "FULINS_E_20261219_01of02.zip",
                    PublishedOn = new DateOnly(2026, 12, 19),
                    ImportedAt = now,
                }
            );
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Register.Select(line => new FirdsInstrumentRecord
                {
                    Authority = "ESMA",
                    Isin = line.Key,
                    Mic = "XETB",
                    Lei = line.Value.Lei,
                    Cfi = line.Value.Cfi,
                    Currency = line.Value.Currency,
                    RelevantCompetentAuthority = "DE",
                    RelevantTradingVenue = line.Value.Venue,
                    IssuerRequested = false,
                    ObservedAt = now,
                })
            );
        await DbContext.SaveChangesAsync();
    }

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDailyStockPriceRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<FirdsImportRunRepository>()
            .AddScoped<FirdsInstrumentRecordRepository>()
            .BuildServiceProvider();

    private static Task<EquityMarketDirectoryImportResult> Import(
        ServiceProvider services,
        EquityMarket market,
        params EquityMarketDirectoryRow[] rows
    ) => Import(services, market, new XetraRows(rows is { Length: > 0 } ? rows : Rows));

    private static Task<EquityMarketDirectoryImportResult> Import(
        ServiceProvider services,
        EquityMarket market,
        IEquityMarketDirectorySource source,
        string lei = null
    )
    {
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        return new EquityMarketDirectoryImporter(
            [source],
            [],
            new RegisterGleif(lei),
            new EquityDirectoryIdentityImporter(scopes),
            new EquityDirectorySnapshotManager(scopes),
            scopes,
            NullLogger<EquityMarketDirectoryImporter>()
        ).Import(market, CancellationToken.None);
    }

    private async Task<List<EquityListing>> XetraLines()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListing>()
            .Include(line => line.Security)
                .ThenInclude(security => security.Issuer)
            .Where(line => line.MarketIdentifierCode == "XETR")
            .OrderBy(line => line.Ticker)
            .ToListAsync();
    }

    // Everything of the companies and their shares except the listings under test.
    private async Task<string> Companies(params string[] excluded)
    {
        if (excluded.Length == 0)
            excluded = ["XETR"];
        await using var db = Fixture.CreateDbContext();
        var issuers = await db.Set<EquityIssuer>()
            .AsNoTracking()
            .OrderBy(issuer => issuer.Name)
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Name,
                issuer.NameAliases,
                issuer.Cik,
                issuer.LegalEntityIdentifier,
                issuer.IdentitySourceUrl,
                Presented = issuer.Presentation.EquityListingId,
                Previous = issuer.Presentation.PreviousEquityListingId,
                Securities = issuer
                    .Securities.Select(security => new
                    {
                        security.Id,
                        security.Isin,
                        security.Cusip,
                        security.SecurityType,
                        Lines = security
                            .Listings.Where(line => !excluded.Contains(line.MarketIdentifierCode))
                            .OrderBy(line => line.Ticker)
                            .Select(line => new
                            {
                                line.Id,
                                line.Ticker,
                                line.Active,
                                line.IsSecondLine,
                                line.IsDirectoryListed,
                            })
                            .ToList(),
                    })
                    .ToList(),
            })
            .ToListAsync();
        var identifiers = await db.Set<EquityIssuerSourceIdentifier>().CountAsync();
        return JsonSerializer.Serialize(new { issuers, identifiers });
    }

    private async Task<string> Presentations()
    {
        await using var db = Fixture.CreateDbContext();
        return JsonSerializer.Serialize(
            await db.Set<EquityIssuerPresentation>()
                .OrderBy(row => row.EquityIssuerId)
                .Select(row => new { row.EquityIssuerId, row.EquityListingId })
                .ToListAsync()
        );
    }

    // GLEIF maps each ISIN to the company its register line names.
    private sealed class RegisterGleif(string lei = null)
        : GleifIdentityClient(new HttpClient(), NullLogger<GleifIdentityClient>())
    {
        public override Task<GleifIssuerIdentity> GetIssuerForIsin(
            string isin,
            CancellationToken cancellationToken = default
        ) =>
            Task.FromResult(
                new GleifIssuerIdentity
                {
                    RequestedIsin = isin,
                    LegalEntityIdentifier = lei ?? Register[isin].Lei,
                    LegalName = "Legal name of " + isin,
                    EntityStatus = "ACTIVE",
                    RegistrationStatus = "ISSUED",
                    RelatedIsins = [isin],
                    SourceUrl = new Uri("https://api.gleif.org/"),
                }
            );
    }

    private sealed class XetraRows(EquityMarketDirectoryRow[] rows) : IEquityMarketDirectorySource
    {
        private readonly XetraEquityMarketDirectorySource _source = new(null);

        public string SourceKey => XetraEquityMarketDirectorySource.Key;

        public bool Supports(EquityMarket market) => _source.Supports(market);

        public Task<EquityMarketDirectorySnapshot> Capture(
            EquityMarket market,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectorySnapshot
                {
                    EvidenceSource = "xetra-all-tradable-instruments-v1",
                    SourceUrl = new Uri(List),
                    CapturedAt = DateTime.UtcNow,
                    PayloadJson = JsonSerializer.Serialize(rows),
                    Rows = [.. rows],
                }
            );

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) => _source.Resolve(market, row, firds, cancellationToken);
    }
}
