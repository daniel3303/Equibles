using System.Net;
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
using Equibles.Integrations.Lse;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

// Contract: where the registers name different issuers for one ISIN and GLEIF maps it to none, a London line joins the
// issuer its security is verified under when another register names that issuer. Recorded 2026-12-12: ESMA files
// iShares Physical Gold ETC (IE00B4ND3602) under iShares Physical Metals plc, the issuer its Xetra line is verified
// under, while FCA files it, and the plc's GBP-hedged gold ETC IGLG, under the LEI GLEIF registers as its Palladium ETC.
[Collection(ParadeDbCollection.Name)]
public class LseExchangeTradedCommodityImportTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Workbook =
        "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx";
    private const string XetraList =
        "https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Tradable-Instruments-Xetra";
    private const string Plc = "549300T2ISPWHQ8IPF83";
    private const string PalladiumEtc = "549300FFWKNV32902C16";

    // The live FIRDS lines production held on 2026-12-12 for the two products: authority, ISIN, venue, CFI, LEI,
    // notional currency, relevant competent authority and relevant trading venue.
    private static readonly (
        string Authority,
        string Isin,
        string Mic,
        string Cfi,
        string Lei,
        string Currency,
        string Rca,
        string Rtv
    )[] Firds =
    [
        ("ESMA", "IE00B4ND3602", "ETFP", "EYAYFT", Plc, "USD", "DE", "XETA"),
        ("ESMA", "IE00B4ND3602", "XETA", "EYAYFT", Plc, "USD", "DE", "XETA"),
        ("ESMA", "IE00B4ND3602", "XPAR", "EYAYFT", Plc, "USD", "DE", "XETA"),
        ("FCA", "IE00B4ND3602", "XLON", "EYAYFT", PalladiumEtc, "GBP", "GB", "XLON"),
        ("FCA", "IE000Q2P3ZQ3", "XLON", "EYAYFT", PalladiumEtc, "GBP", "GB", "XLON"),
    ];

    private static EquityMarket London => EquityMarketCatalog.TryGet("lse");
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
    public async Task ALineWhoseRegistersDisputeItsIssuer_JoinsTheIssuerItsSecurityIsVerifiedUnder()
    {
        await using var services = Services();
        var importer = await Arrange(services);

        var xetra = await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        var london = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);

        (xetra.Imported, xetra.Failed).Should().Be((1, 0));
        (london.Error, london.Listings, london.Imported, london.Skipped, london.Failed)
            .Should()
            .Be((null, 13, 3, 10, 0));
        var lines = await Lines();
        var ppfb = Line(lines, "XETR", "PPFB");
        ppfb.Security.Issuer.LegalEntityIdentifier.Should().Be(Plc);
        foreach (
            var (ticker, currency, multiplier) in new[]
            {
                ("EGLN", "EUR", 1m),
                ("SGLN", "GBP", 0.01m),
            }
        )
        {
            var line = Line(lines, "XLON", ticker);
            (
                line.EquitySecurityId,
                line.IdentityState,
                line.TradingCurrency,
                line.QuoteUnitMultiplier
            )
                .Should()
                .Be(
                    (
                        ppfb.EquitySecurityId,
                        EquityIdentityState.Verified,
                        currency,
                        (decimal?)multiplier
                    )
                );
        }
        // No other register disputes IGLG's issuer, so the LEI its own register files still names it.
        Line(lines, "XLON", "IGLG")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be(PalladiumEtc);

        var unchanged = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);

        (unchanged.Current, unchanged.Imported, unchanged.Failed).Should().Be((3, 0, 0));
    }

    private async Task<EquityMarketDirectoryImporter> Arrange(ServiceProvider services)
    {
        var now = DateTime.UtcNow;
        DbContext
            .Set<FirdsImportRun>()
            .AddRange(
                Run("FCA", "FULINS_E_20261212_01of01.zip", now),
                Run("FCA", "FULINS_C_20261212_01of01.zip", now),
                Run("ESMA", "FULINS_E_20261212_01of02.zip", now),
                Run("ESMA", "FULINS_C_20261212_01of01.zip", now)
            );
        DbContext
            .Set<FirdsInstrumentRecord>()
            .AddRange(
                Firds.Select(line => new FirdsInstrumentRecord
                {
                    Authority = line.Authority,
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
        var london = new WithGbpHedgedGold(
            new LseExchangeTradedCommodityAndNoteSource(
                new LseInstrumentListClient(new HttpClient(http)),
                new EquityDirectorySourceRecordRepository(Fixture.CreateDbContext())
            )
        );
        return new EquityMarketDirectoryImporter(
            [],
            [london, new XetraGold()],
            new GleifIdentityClient(new HttpClient(http), NullLogger<GleifIdentityClient>()),
            new EquityDirectoryIdentityImporter(scopes),
            new EquityDirectorySnapshotManager(scopes),
            scopes,
            NullLogger<EquityMarketDirectoryImporter>()
        );
    }

    private static FirdsImportRun Run(string authority, string fileName, DateTime now) =>
        new()
        {
            Authority = authority,
            Kind = FirdsFileKind.Full,
            FileName = fileName,
            PublishedOn = new DateOnly(2026, 12, 12),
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

    // Every answer the passes may ask for, keyed as requested; anything else is an unrecorded request and fails.
    private static async Task<Dictionary<string, byte[]>> RecordedBodies()
    {
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["GET https://docs.londonstockexchange.com/reports/instruments/latest.json"] =
                await File.ReadAllBytesAsync(Asset("EquityMarkets", "Lse", "latest.json")),
            ["GET " + Workbook] = await File.ReadAllBytesAsync(
                Asset("EquityMarkets", "Lse", "instrument-list.etcs-etns.trimmed.xlsx")
            ),
        };
        foreach (
            var file in Directory.GetFiles(Asset("EquityMarkets", "LseEtcs", "Gleif"), "*.json")
        )
        {
            var name = Path.GetFileNameWithoutExtension(file).Split('_');
            var url = name[0] switch
            {
                "isin" => "https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D=" + name[1],
                _ => "https://api.gleif.org/api/v1/lei-records/" + name[1],
            };
            bodies["GET " + url] = await File.ReadAllBytesAsync(file);
        }
        return bodies;
    }

    private sealed class RecordedHttp(Dictionary<string, byte[]> bodies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var key = request.Method.Method + " " + request.RequestUri.AbsoluteUri;
            if (!bodies.TryGetValue(key, out var body))
                throw new InvalidOperationException("Unrecorded request: " + key);
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new(
                key.EndsWith(".xlsx", StringComparison.Ordinal)
                    ? "binary/octet-stream"
                    : "application/json"
            );
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content,
                    RequestMessage = request,
                }
            );
        }
    }

    // The recorded ETC and ETN sheets with IGLG where production's list states it, right after EGLN, so the pass meets
    // the plc's lines both before and after its register's LEI first names an issuer.
    private sealed class WithGbpHedgedGold(LseExchangeTradedCommodityAndNoteSource inner)
        : IExchangeTradedProductDirectorySource
    {
        public string SourceKey => inner.SourceKey;

        public bool Supports(EquityMarket market) => inner.Supports(market);

        public async Task<EquityMarketDirectorySnapshot> CaptureProducts(
            EquityMarket market,
            CancellationToken cancellationToken
        )
        {
            var snapshot = await inner.CaptureProducts(market, cancellationToken);
            var egln = snapshot.Rows.FindIndex(row => row.Symbol == "EGLN");
            snapshot.Rows.Insert(
                egln + 1,
                new EquityMarketDirectoryRow
                {
                    Isin = "IE000Q2P3ZQ3",
                    MarketIdentifierCode = "XLON",
                    Symbol = "IGLG",
                    Name = "ISHARES PHYSICAL GOLD GBP HEDGED ETC",
                    ReportedCurrency = "GBP",
                    SourceUrl = new(snapshot.SourceUrl, "#IE000Q2P3ZQ3-XLON-GBP"),
                    SourceSecurityIdentifier = "IE000Q2P3ZQ3",
                    SourceListingIdentifier = "IE000Q2P3ZQ3-XLON-GBP",
                }
            );
            return snapshot;
        }

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) => inner.Resolve(market, row, firds, cancellationToken);
    }

    // Stands in for Xetra's product list with the one gold line it trades as PPFB.
    private sealed class XetraGold : IExchangeTradedProductDirectorySource
    {
        private static readonly Uri RowUrl = new($"{XetraList}#IE00B4ND3602-XETR");

        public string SourceKey => XetraExchangeTradedProductSource.Key;

        public bool Supports(EquityMarket market) => market.Code == "xetra";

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
                    PayloadJson = "{\"symbols\":[\"PPFB\"]}",
                    Rows =
                    [
                        new()
                        {
                            Isin = "IE00B4ND3602",
                            MarketIdentifierCode = "XETR",
                            Symbol = "PPFB",
                            Name = "iShares Physical Gold ETC",
                            ReportedCurrency = "EUR",
                            SourceUrl = RowUrl,
                        },
                    ],
                }
            );
    }
}
