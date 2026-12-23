using System.Net;
using System.Text.Json.Nodes;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Euronext;
using Equibles.Integrations.Gleif;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: Euronext's fund and note lines become verified listings through the product pass, FIRDS admitting each line
// and GLEIF confirming its issuer (by the ISIN, or by the LEI FIRDS states when GLEIF maps no ISIN), quoted in the list's
// currency, and a line whose list states no currency waits unverified; a fund Xetra already lists gains a second line on
// the same security, and each venue's reconcile withdraws only its own absent lines.
[Collection(ParadeDbCollection.Name)]
public class EuronextExchangeTradedProductImportTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Authority = "ESMA";
    private const string XetraList =
        "https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Tradable-Instruments-Xetra";

    // The ESMA FIRDS lines of 2026-12-05's full files for the recorded funds and note: ISIN, venue, CFI, LEI, notional
    // currency, relevant competent authority and relevant trading venue.
    private static readonly (
        string Isin,
        string Mic,
        string Cfi,
        string Lei,
        string Currency,
        string Rca,
        string Rtv
    )[] Firds =
    [
        ("LU1681043599", "XPAR", "CECGMS", "5493003BFED2MWDBYH64", "EUR", "FR", "XPAR"),
        ("LU1681043599", "XETA", "CECGMS", "5493003BFED2MWDBYH64", "EUR", "FR", "XPAR"),
        ("FR0013412020", "XPAR", "CEOJEU", "9695006GJ9V2W80TZM57", "EUR", "FR", "XPAR"),
        ("FR001400U5Q4", "XPAR", "CEOGEU", "969500102WKXMCKVTY25", "EUR", "FR", "XPAR"),
        ("FR0011871128", "XPAR", "CEOJEU", "969500YN7BOW09R4DK71", "EUR", "FR", "XPAR"),
        ("IE0002XZSHO1", "XPAR", "CEOGES", "52990042DJPUKWIHHB92", "EUR", "FR", "XPAR"),
        ("IE000VI9JH36", "XPAR", "CEOJXU", "213800IKJZBBSINJA871", "EUR", "FR", "XPAR"),
        ("DE000A3G9SE0", "XPAR", "EYAYFM", "529900RM243OV5SVNL95", "USD", "DE", "XETA"),
        ("IE000XZSV718", "XAMS", "CEOGES", "549300F1TODGOV4WQV40", "USD", "DE", "XETA"),
        ("IE000XZSV718", "XETA", "CEOGES", "549300F1TODGOV4WQV40", "USD", "DE", "XETA"),
        ("LU1437018838", "XAMC", "CECGMS", "222100QO3TG8Z3F0JO91", "EUR", "FR", "XPAR"),
        ("IE000K5XQD29", "XAMC", "CEOGLS", "2549003XCWHL3IHORC13", "CZK", "NL", "XAMC"),
        ("LU1681043599", "ETFP", "CECGMS", "5493003BFED2MWDBYH64", "EUR", "FR", "XPAR"),
        ("IE000XZSV718", "ETFP", "CEOGES", "549300F1TODGOV4WQV40", "USD", "DE", "XETA"),
        ("LU1437018838", "ETFP", "CECGMS", "222100QO3TG8Z3F0JO91", "EUR", "FR", "XPAR"),
        ("IE00B579F325", "ETFP", "EYAYFT", "635400BMHI1HQJRHYS23", "USD", "IE", "XMSM"),
        ("LU3425654848", "ETFP", "CEOGES", "254900H1RMX96Q4XKE39", "USD", "DE", "FRAA"),
        // The universe keeps no row of this class; it is seeded to show the class alone refuses the line.
        ("FR0014003IY1", "ETFP", "CIXGXX", "9695004S2YZ3JVO94R93", "EUR", "IT", "ETFP"),
    ];

    private static EquityMarket Paris => EquityMarketCatalog.TryGet("euronext-paris");
    private static EquityMarket Amsterdam => EquityMarketCatalog.TryGet("euronext-amsterdam");
    private static EquityMarket Milan => EquityMarketCatalog.TryGet("euronext-milan");
    private static EquityMarket Xetra => EquityMarketCatalog.TryGet("xetra");

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityIssuerRepository>()
            .AddScoped<EquityListingRepository>()
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<FirdsImportRunRepository>()
            .AddScoped<FirdsInstrumentRecordRepository>()
            .BuildServiceProvider();

    [Fact]
    public async Task EuronextFundLines_BecomeVerifiedBesideTheXetraLineOfTheSameFund()
    {
        await using var services = Services();
        var (importer, _, _) = await Arrange(services);

        var xetraPass = await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        var paris = await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        var amsterdam = await importer.ImportExchangeTradedProducts(
            Amsterdam,
            CancellationToken.None
        );

        (xetraPass.Imported, xetraPass.Failed).Should().Be((2, 0));
        // Paris's list holds ten own lines (its eleventh links to Amsterdam); three have no FIRDS line seeded here.
        (paris.Error, paris.Listings, paris.Imported, paris.Skipped, paris.Failed)
            .Should()
            .Be((null, 10, 7, 3, 0));
        (
            amsterdam.Error,
            amsterdam.Listings,
            amsterdam.Imported,
            amsterdam.Skipped,
            amsterdam.Failed
        )
            .Should()
            .Be((null, 6, 3, 3, 0));
        var lines = await Lines();
        lines
            .Select(line =>
                (
                    line.MarketIdentifierCode,
                    line.Ticker,
                    line.Security.Isin,
                    line.IdentityState,
                    line.TradingCurrency,
                    line.QuoteUnitMultiplier
                )
            )
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        "XETR",
                        "AMEW",
                        "LU1681043599",
                        EquityIdentityState.Verified,
                        "EUR",
                        (decimal?)1m
                    ),
                    ("XETR", "SPYL", "IE000XZSV718", EquityIdentityState.Verified, "EUR", 1m),
                    ("XPAR", "CW8", "LU1681043599", EquityIdentityState.Verified, "EUR", 1m),
                    ("XPAR", "PAEEM", "FR0013412020", EquityIdentityState.Verified, "EUR", 1m),
                    ("XPAR", "DCAM", "FR001400U5Q4", EquityIdentityState.Verified, "EUR", 1m),
                    ("XPAR", "PSP5", "FR0011871128", EquityIdentityState.Verified, "EUR", 1m),
                    ("XPAR", "WPEA", "IE0002XZSHO1", EquityIdentityState.Verified, "EUR", 1m),
                    // A note FIRDS states in dollars, quoted in euros on the list.
                    ("XPAR", "BMAC", "DE000A3G9SE0", EquityIdentityState.Verified, "EUR", 1m),
                    // Not traded yet, so the list states no currency and the line waits unverified.
                    ("XPAR", "USASH", "IE000VI9JH36", EquityIdentityState.Legacy, null, null),
                    ("XAMS", "SPYL", "IE000XZSV718", EquityIdentityState.Verified, "EUR", 1m),
                    // The list quotes it in dollars while FIRDS states a euro notional currency.
                    ("XAMC", "EPRU", "LU1437018838", EquityIdentityState.Verified, "USD", 1m),
                    ("XAMC", "BEEC", "IE000K5XQD29", EquityIdentityState.Verified, "CZK", 1m),
                }
            );
        lines.Should().OnlyContain(line => line.Active && line.IsDirectoryListed);
        lines
            .Where(line => line.Security.SecurityType != EquitySecurityKind.ExchangeTradedFund)
            .Select(line => (line.Ticker, line.Security.SecurityType))
            .Should()
            .Equal(("BMAC", EquitySecurityKind.ExchangeTradedNote));
        Line(lines, "XPAR", "CW8")
            .EquitySecurityId.Should()
            .Be(Line(lines, "XETR", "AMEW").EquitySecurityId);
        Line(lines, "XAMS", "SPYL")
            .EquitySecurityId.Should()
            .Be(Line(lines, "XETR", "SPYL").EquitySecurityId);
        // GLEIF maps no ISIN for these two; FIRDS's LEI, confirmed through GLEIF, names the fund.
        Line(lines, "XPAR", "CW8")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("5493003BFED2MWDBYH64");
        Line(lines, "XPAR", "WPEA")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("52990042DJPUKWIHHB92");
        Line(lines, "XPAR", "PSP5")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("969500YN7BOW09R4DK71");
        Line(lines, "XPAR", "BMAC")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("529900RM243OV5SVNL95");

        var parisAgain = await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        var xetraAgain = await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);

        // The unverified line is read again on every pass until its list states a currency.
        (parisAgain.Current, parisAgain.Imported, parisAgain.Failed)
            .Should()
            .Be((6, 1, 0));
        // An unchanged list is the same evidence, stored once however often it is read.
        (
            await DbContext
                .Set<EquityDirectorySourceRecord>()
                .CountAsync(record => record.Source == "euronext-paris-etf-list-v1")
        )
            .Should()
            .Be(1);
        (xetraAgain.Current, xetraAgain.Imported).Should().Be((2, 0));
        (await Lines()).Should().HaveCount(12).And.OnlyContain(line => line.Active);
    }

    [Fact]
    public async Task EachVenuesReconcile_WithdrawsOnlyItsOwnAbsentLines()
    {
        await using var services = Services();
        var (importer, http, xetra) = await Arrange(services);
        await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Amsterdam, CancellationToken.None);

        http.Bodies[Gateway(EuronextMarket.Paris)] = await ParisList(symbol => symbol != "PSP5");
        await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        xetra.Lines.RemoveAll(line => line.Symbol == "AMEW");
        await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);

        var lines = await Lines();
        lines
            .Where(line => !line.Active)
            .Select(line => (line.MarketIdentifierCode, line.Ticker, line.IsDirectoryListed))
            .Should()
            .BeEquivalentTo(new[] { ("XPAR", "PSP5", false), ("XETR", "AMEW", false) });
        var cw8 = Line(lines, "XPAR", "CW8");
        (cw8.Active, cw8.IsDirectoryListed, cw8.IdentityState)
            .Should()
            .Be((true, true, EquityIdentityState.Verified));
        Line(lines, "XAMS", "SPYL").Active.Should().BeTrue();
    }

    // A complete Paris list whose one line is Amsterdam's proves Paris lists none, so its last lines are withdrawn while
    // Amsterdam's and Xetra's stay; an empty capture no source vouches for is still refused.
    [Fact]
    public async Task AParisListOfOnlyAnotherMarketsLine_WithdrawsTheLastParisLines()
    {
        await using var services = Services();
        var (importer, http, _) = await Arrange(services);
        await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Amsterdam, CancellationToken.None);

        http.Bodies[Gateway(EuronextMarket.Paris)] = await ParisList(symbol => symbol == "V3PA");
        var paris = await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);

        (paris.Error, paris.Listings, paris.Excluded).Should().Be((null, 0, 0));
        var lines = await Lines();
        lines
            .Where(line => line.MarketIdentifierCode == "XPAR")
            .Should()
            .HaveCount(7)
            .And.OnlyContain(line => !line.Active && !line.IsDirectoryListed);
        lines
            .Where(line => line.MarketIdentifierCode != "XPAR")
            .Should()
            .HaveCount(5)
            .And.OnlyContain(line => line.Active && line.IsDirectoryListed);
        var unvouched = () =>
            new EquityDirectorySnapshotManager(
                services.GetRequiredService<IServiceScopeFactory>()
            ).Reconcile(
                new EquityDirectorySnapshotInput
                {
                    Source = EuronextExchangeTradedProductSource.Key,
                    EvidenceSource = "euronext-amsterdam-etf-list-v1",
                    SourceRecordKey = EuronextMarket.Amsterdam.ProductDirectoryUrl.AbsoluteUri,
                    PayloadJson = "{}",
                    ObservedAt = DateTime.UtcNow,
                    MarketCountryCode = Amsterdam.CountryCode,
                    MarketIdentifierCodes = Amsterdam.MarketIdentifierCodes,
                    ExchangeTradedProducts = true,
                }
            );
        await unvouched
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("A complete, unambiguous directory snapshot is required.");
        (await Lines())
            .Where(line => line.MarketIdentifierCode != "XPAR")
            .Should()
            .OnlyContain(line => line.Active);
    }

    // Milan's ETFplus lines: a fund Paris, Amsterdam and Xetra list gains a Milan line on the same security, a commodity
    // FIRDS files as a product is a note, and a line not yet traded waits unverified; the commodity FIRDS files as debt
    // (Amundi's GOLD, no product row) and the fund FIRDS classes as another collective investment are refused.
    [Fact]
    public async Task MilanEtfplusLines_JoinTheirFundsAndRefuseWhatFirdsDoesNotFileAsAProduct()
    {
        await using var services = Services();
        var (importer, _, _) = await Arrange(services);
        await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Paris, CancellationToken.None);
        await importer.ImportExchangeTradedProducts(Amsterdam, CancellationToken.None);

        var milan = await importer.ImportExchangeTradedProducts(Milan, CancellationToken.None);

        (milan.Error, milan.Listings, milan.Excluded, milan.Imported, milan.Skipped, milan.Failed)
            .Should()
            .Be((null, 7, 0, 5, 2, 0));
        var lines = await Lines();
        lines
            .Where(line => line.MarketIdentifierCode == "ETFP")
            .Select(line =>
                (
                    line.Ticker,
                    line.Security.Isin,
                    line.IdentityState,
                    line.TradingCurrency,
                    line.QuoteUnitMultiplier,
                    line.Security.SecurityType,
                    line.MarketCountryCode
                )
            )
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        "CW8",
                        "LU1681043599",
                        EquityIdentityState.Verified,
                        "EUR",
                        (decimal?)1m,
                        EquitySecurityKind.ExchangeTradedFund,
                        "IT"
                    ),
                    (
                        "SP5A",
                        "IE000XZSV718",
                        EquityIdentityState.Verified,
                        "EUR",
                        1m,
                        EquitySecurityKind.ExchangeTradedFund,
                        "IT"
                    ),
                    (
                        "EPRA",
                        "LU1437018838",
                        EquityIdentityState.Verified,
                        "EUR",
                        1m,
                        EquitySecurityKind.ExchangeTradedFund,
                        "IT"
                    ),
                    (
                        "SGLD",
                        "IE00B579F325",
                        EquityIdentityState.Verified,
                        "EUR",
                        1m,
                        EquitySecurityKind.ExchangeTradedNote,
                        "IT"
                    ),
                    (
                        "USRA",
                        "LU3425654848",
                        EquityIdentityState.Legacy,
                        null,
                        null,
                        EquitySecurityKind.ExchangeTradedFund,
                        "IT"
                    ),
                }
            );
        Line(lines, "ETFP", "CW8")
            .EquitySecurityId.Should()
            .Be(Line(lines, "XPAR", "CW8").EquitySecurityId);
        Line(lines, "ETFP", "SP5A")
            .EquitySecurityId.Should()
            .Be(Line(lines, "XAMS", "SPYL").EquitySecurityId);
        Line(lines, "ETFP", "EPRA")
            .EquitySecurityId.Should()
            .Be(Line(lines, "XAMC", "EPRU").EquitySecurityId);
        // GLEIF maps the commodity's ISIN to its issuer; it maps none for USRA, whose fund FIRDS's LEI names.
        Line(lines, "ETFP", "SGLD")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("635400BMHI1HQJRHYS23");
        Line(lines, "ETFP", "USRA")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("254900H1RMX96Q4XKE39");
        lines
            .Where(line => line.MarketIdentifierCode != "ETFP")
            .Should()
            .HaveCount(12)
            .And.OnlyContain(line => line.Active && line.IsDirectoryListed);
    }

    private async Task<(EquityMarketDirectoryImporter, RecordedHttp, XetraProducts)> Arrange(
        ServiceProvider services
    )
    {
        var now = DateTime.UtcNow;
        DbContext
            .Set<FirdsImportRun>()
            .AddRange(
                Run("FULINS_E_20261205_01of02.zip", now),
                Run("FULINS_C_20261205_01of01.zip", now)
            );
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Firds.Select(line => new FirdsInstrumentRecord
                {
                    Authority = Authority,
                    Isin = line.Isin,
                    Mic = line.Mic,
                    IssuerRequested = true,
                    Lei = line.Lei,
                    Cfi = line.Cfi,
                    Currency = line.Currency,
                    RelevantCompetentAuthority = line.Rca,
                    RelevantTradingVenue = line.Rtv,
                    ObservedAt = now,
                })
            );
        await DbContext.SaveChangesAsync();
        var http = new RecordedHttp(await RecordedBodies());
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var xetra = new XetraProducts();
        var importer = new EquityMarketDirectoryImporter(
            [],
            [
                new EuronextExchangeTradedProductSource(
                    new EuronextDirectoryClient(new HttpClient(http))
                ),
                xetra,
            ],
            new GleifIdentityClient(new HttpClient(http), NullLogger<GleifIdentityClient>()),
            new EquityDirectoryIdentityImporter(scopes),
            new EquityDirectorySnapshotManager(scopes),
            scopes,
            NullLogger<EquityMarketDirectoryImporter>()
        );
        return (importer, http, xetra);
    }

    private static FirdsImportRun Run(string fileName, DateTime now) =>
        new()
        {
            Authority = Authority,
            Kind = FirdsFileKind.Full,
            FileName = fileName,
            PublishedOn = new DateOnly(2026, 12, 5),
            ImportedAt = now,
        };

    private async Task<List<EquityListing>> Lines()
    {
        await using var db = Fixture.CreateDbContext();
        return await db.Set<EquityListing>()
            .Include(line => line.Security)
                .ThenInclude(security => security.Issuer)
            .ToListAsync();
    }

    private static EquityListing Line(
        IEnumerable<EquityListing> lines,
        string mic,
        string ticker
    ) => lines.Single(line => line.MarketIdentifierCode == mic && line.Ticker == ticker);

    private static string Asset(params string[] path) =>
        Path.Combine([AppContext.BaseDirectory, "TestAssets", .. path]);

    private static string Gateway(EuronextMarket market) =>
        "POST https://live.euronext.com" + market.ProductGatewayPath;

    // Every answer the passes may ask for, keyed as requested; anything else is an unrecorded request and fails.
    private static async Task<Dictionary<string, string>> RecordedBodies()
    {
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (
            var (market, folder) in new[]
            {
                (EuronextMarket.Paris, "Paris"),
                (EuronextMarket.Amsterdam, "Amsterdam"),
                (EuronextMarket.Milan, "Milan"),
            }
        )
        {
            bodies["GET " + market.ProductDirectoryUrl.AbsoluteUri] = await File.ReadAllTextAsync(
                Asset("Euronext", "Etfs", folder, "directory.html")
            );
            bodies[Gateway(market)] = await File.ReadAllTextAsync(
                Asset("Euronext", "Etfs", folder, "etfs.json")
            );
        }
        foreach (
            var file in Directory.GetFiles(
                Asset("EquityMarkets", "EuronextEtfs", "Gleif"),
                "*.json"
            )
        )
        {
            var name = Path.GetFileNameWithoutExtension(file).Split('_');
            var url = name[0] switch
            {
                "isin" => "https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D=" + name[1],
                "isins" =>
                    $"https://api.gleif.org/api/v1/lei-records/{name[1]}/isins?page%5Bsize%5D=200",
                _ => "https://api.gleif.org/api/v1/lei-records/" + name[1],
            };
            bodies["GET " + url] = await File.ReadAllTextAsync(file);
        }
        return bodies;
    }

    // A later Paris list holding only the recorded lines whose symbols pass, each kept as served.
    private static async Task<string> ParisList(Func<string, bool> keep)
    {
        var root = JsonNode.Parse(
            await File.ReadAllTextAsync(Asset("Euronext", "Etfs", "Paris", "etfs.json"))
        );
        var rows = root["aaData"].AsArray();
        foreach (var gone in rows.Where(row => !keep(row[2].GetValue<string>())).ToList())
            rows.Remove(gone);
        root["iTotalRecords"] = rows.Count;
        root["iTotalDisplayRecords"] = rows.Count;
        return root.ToJsonString();
    }

    private sealed class RecordedHttp(Dictionary<string, string> bodies) : HttpMessageHandler
    {
        public Dictionary<string, string> Bodies { get; } = bodies;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var key =
                request.Method == HttpMethod.Post
                    ? "POST " + request.RequestUri.GetLeftPart(UriPartial.Path)
                    : "GET " + request.RequestUri.AbsoluteUri;
            if (!Bodies.TryGetValue(key, out var body))
                throw new InvalidOperationException("Unrecorded request: " + key);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body),
                    RequestMessage = request,
                }
            );
        }
    }

    // Stands in for Xetra's product list with the two funds it trades under the tickers it lists them as.
    private sealed class XetraProducts : IExchangeTradedProductDirectorySource
    {
        public List<EquityMarketDirectoryRow> Lines { get; } =
        [
            Row("LU1681043599", "AMEW", "AMUNDI MSCI WORLD SWAP"),
            Row("IE000XZSV718", "SPYL", "State Street SPDR S&P 500 UCITS ETF"),
        ];

        public string SourceKey => XetraExchangeTradedProductSource.Key;

        public bool Supports(EquityMarket market) => market.Code == "xetra";

        public Task<EquityMarketDirectorySnapshot> CaptureProducts(
            EquityMarket market,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectorySnapshot
                {
                    EvidenceSource = "xetra-etp-test",
                    SourceUrl = new Uri(XetraList),
                    CapturedAt = DateTime.UtcNow,
                    PayloadJson =
                        "{\"symbols\":["
                        + string.Join(",", Lines.Select(line => $"\"{line.Symbol}\""))
                        + "]}",
                    Rows = [.. Lines],
                }
            );

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectoryProduct
                {
                    SourceIssuerIdentifier = firds.Lei,
                    Name = row.Name,
                    SourceUrl = row.SourceUrl,
                    ReportedCurrency = row.ReportedCurrency,
                    Evidence = new { row.Isin },
                }
            );

        private static EquityMarketDirectoryRow Row(string isin, string symbol, string name) =>
            new()
            {
                Isin = isin,
                MarketIdentifierCode = "XETR",
                Symbol = symbol,
                Name = name,
                ReportedCurrency = "EUR",
                SourceUrl = new Uri($"{XetraList}#{isin}-XETR"),
            };
    }
}
