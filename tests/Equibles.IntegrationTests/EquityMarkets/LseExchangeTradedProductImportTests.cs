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

// Contract: every currency line of a fund on London's ETF sheet becomes its own verified listing of the one fund security,
// quoted in the unit its row states (SWDA and CSP1 in pence, VUSA and VWRL in pounds, IWDA, CSPX, VUSD and VWRD in
// dollars), beside the Xetra line of the same fund. Each line keeps its identity across passes: an unchanged sheet
// re-verifies nothing, a line the sheet drops is withdrawn alone, a renamed mnemonic keeps its listing, and a line that
// comes back is the listing it was.
[Collection(ParadeDbCollection.Name)]
public class LseExchangeTradedProductImportTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Workbook =
        "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx";
    private const string XetraList =
        "https://www.cashmarket.deutsche-boerse.com/cash-en/trading/Tradable-Instruments-Xetra";

    // The FIRDS lines of 2026-12-05's full files for the four recorded funds: authority, ISIN, venue, CFI, LEI, notional
    // currency, relevant competent authority and relevant trading venue. FCA files one XLON line per fund, whatever its
    // currency lines; the three other funds on the trimmed sheet have no line seeded here.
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
        ("FCA", "IE00B4L5Y983", "XLON", "CEOGES", "549300QS4Q1IT6XCA514", "GBP", "GB", "XLON"),
        ("FCA", "IE00B5BMR087", "XLON", "CEOGES", "5493006ESS9BM09FB892", "GBP", "GB", "XLON"),
        ("FCA", "IE00B3XXRP09", "XLON", "CEOIES", "B8GS85IADJB33D8WL305", "GBP", "GB", "XLON"),
        ("FCA", "IE00B3RBWM25", "XLON", "CEOIES", "EEXSPYGY7X8YAH8ZJF49", "GBP", "GB", "XLON"),
        ("ESMA", "IE00B4L5Y983", "XETA", "CEOGES", "549300QS4Q1IT6XCA514", "USD", "DE", "XETA"),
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
    public async Task EachCurrencyLine_IsItsOwnListingOfTheOneFundAndKeepsItsIdentityAcrossPasses()
    {
        await using var services = Services();
        var (importer, london) = await Arrange(services);

        var xetraPass = await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);
        var first = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);

        (xetraPass.Imported, xetraPass.Failed).Should().Be((1, 0));
        (first.Error, first.Listings, first.Imported, first.Skipped, first.Failed, first.Excluded)
            .Should()
            .Be((null, 11, 8, 3, 0, 0));
        var lines = await Lines();
        lines
            .Where(line => line.MarketIdentifierCode == "XLON")
            .Select(line =>
                (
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
                    ("IWDA", "IE00B4L5Y983", EquityIdentityState.Verified, "USD", (decimal?)1m),
                    ("SWDA", "IE00B4L5Y983", EquityIdentityState.Verified, "GBP", 0.01m),
                    ("CSPX", "IE00B5BMR087", EquityIdentityState.Verified, "USD", 1m),
                    ("CSP1", "IE00B5BMR087", EquityIdentityState.Verified, "GBP", 0.01m),
                    ("VUSA", "IE00B3XXRP09", EquityIdentityState.Verified, "GBP", 1m),
                    ("VUSD", "IE00B3XXRP09", EquityIdentityState.Verified, "USD", 1m),
                    ("VWRL", "IE00B3RBWM25", EquityIdentityState.Verified, "GBP", 1m),
                    ("VWRD", "IE00B3RBWM25", EquityIdentityState.Verified, "USD", 1m),
                }
            );
        lines
            .Should()
            .OnlyContain(line =>
                line.Active
                && line.IsDirectoryListed
                && line.Security.SecurityType == EquitySecurityKind.ExchangeTradedFund
            );
        var eunl = Line(lines, "XETR", "EUNL");
        Line(lines, "XLON", "IWDA").EquitySecurityId.Should().Be(eunl.EquitySecurityId);
        Line(lines, "XLON", "SWDA").EquitySecurityId.Should().Be(eunl.EquitySecurityId);
        eunl.Security.Issuer.LegalEntityIdentifier.Should().Be("549300QS4Q1IT6XCA514");
        Line(lines, "XLON", "VUSA")
            .Security.Issuer.LegalEntityIdentifier.Should()
            .Be("B8GS85IADJB33D8WL305");
        var swda = Line(lines, "XLON", "SWDA").Id;
        var vusd = Line(lines, "XLON", "VUSD").Id;

        var unchanged = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);

        (unchanged.Current, unchanged.Imported, unchanged.Failed).Should().Be((8, 0, 0));
        (await Lines()).Should().HaveCount(9).And.OnlyContain(line => line.Active);
        (
            await DbContext
                .Set<EquityDirectorySourceRecord>()
                .CountAsync(record => record.Source == "lse-instrument-list-etfs-v1")
        )
            .Should()
            .Be(1, "an unchanged sheet is the same evidence, stored once");

        london.Edit = rows =>
            rows.Where(row => row.Symbol != "SWDA")
                .Select(row =>
                {
                    if (row.Symbol == "VUSD")
                        row.Symbol = "VUSX";
                    return row;
                })
                .ToList();
        var changed = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);
        var xetraAgain = await importer.ImportExchangeTradedProducts(Xetra, CancellationToken.None);

        (changed.Imported, changed.Failed).Should().Be((1, 0));
        xetraAgain.Current.Should().Be(1);
        lines = await Lines();
        lines
            .Where(line => !line.Active)
            .Select(line => (line.Id, line.Ticker, line.IsDirectoryListed))
            .Should()
            .Equal((swda, "SWDA", false));
        lines.Single(line => line.Id == vusd).Ticker.Should().Be("VUSX");
        Line(lines, "XLON", "IWDA").Active.Should().BeTrue();
        Line(lines, "XETR", "EUNL").Active.Should().BeTrue();

        london.Edit = rows => rows;
        var back = await importer.ImportExchangeTradedProducts(London, CancellationToken.None);

        (back.Imported, back.Failed).Should().Be((2, 0));
        lines = await Lines();
        lines.Should().HaveCount(9).And.OnlyContain(line => line.Active && line.IsDirectoryListed);
        Line(lines, "XLON", "SWDA").Id.Should().Be(swda);
        Line(lines, "XLON", "VUSD").Id.Should().Be(vusd);
    }

    private async Task<(EquityMarketDirectoryImporter, EditedSource)> Arrange(
        ServiceProvider services
    )
    {
        var now = DateTime.UtcNow;
        DbContext
            .Set<FirdsImportRun>()
            .AddRange(
                Run("FCA", "FULINS_E_20261205_01of01.zip", now),
                Run("FCA", "FULINS_C_20261205_01of01.zip", now),
                Run("ESMA", "FULINS_E_20261205_01of02.zip", now),
                Run("ESMA", "FULINS_C_20261205_01of01.zip", now)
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
        var london = new EditedSource(
            new LseExchangeTradedProductSource(
                new LseInstrumentListClient(new HttpClient(http)),
                new EquityDirectorySourceRecordRepository(Fixture.CreateDbContext())
            )
        );
        var importer = new EquityMarketDirectoryImporter(
            [],
            [london, new XetraFund()],
            new GleifIdentityClient(new HttpClient(http), NullLogger<GleifIdentityClient>()),
            new EquityDirectoryIdentityImporter(scopes),
            new EquityDirectorySnapshotManager(scopes),
            scopes,
            NullLogger<EquityMarketDirectoryImporter>()
        );
        return (importer, london);
    }

    private static FirdsImportRun Run(string authority, string fileName, DateTime now) =>
        new()
        {
            Authority = authority,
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

    // Every answer the passes may ask for, keyed as requested; anything else is an unrecorded request and fails.
    private static async Task<Dictionary<string, byte[]>> RecordedBodies()
    {
        var bodies = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["GET https://docs.londonstockexchange.com/reports/instruments/latest.json"] =
                await File.ReadAllBytesAsync(Asset("EquityMarkets", "Lse", "latest.json")),
            ["GET " + Workbook] = await File.ReadAllBytesAsync(
                Asset("EquityMarkets", "Lse", "instrument-list.etfs.trimmed.xlsx")
            ),
        };
        foreach (
            var file in Directory.GetFiles(Asset("EquityMarkets", "LseEtfs", "Gleif"), "*.json")
        )
        {
            var name = Path.GetFileNameWithoutExtension(file).Split('_');
            var url = name[0] switch
            {
                "isin" => "https://api.gleif.org/api/v1/lei-records?filter%5Bisin%5D=" + name[1],
                "isins" =>
                    $"https://api.gleif.org/api/v1/lei-records/{name[1]}/isins?page%5Bsize%5D=200",
                "umbrella" => $"https://api.gleif.org/api/v1/lei-records/{name[1]}/umbrella-fund",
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

    // The London source as recorded, with a pass's rows edited the way a later sheet would state them.
    private sealed class EditedSource(LseExchangeTradedProductSource inner)
        : IExchangeTradedProductDirectorySource
    {
        public Func<
            List<EquityMarketDirectoryRow>,
            List<EquityMarketDirectoryRow>
        > Edit { get; set; } = rows => rows;

        public string SourceKey => inner.SourceKey;

        public bool Supports(EquityMarket market) => inner.Supports(market);

        public async Task<EquityMarketDirectorySnapshot> CaptureProducts(
            EquityMarket market,
            CancellationToken cancellationToken
        )
        {
            var snapshot = await inner.CaptureProducts(market, cancellationToken);
            snapshot.Rows = Edit(snapshot.Rows);
            return snapshot;
        }

        public Task<EquityMarketDirectoryProduct> Resolve(
            EquityMarket market,
            EquityMarketDirectoryRow row,
            FirdsInstrumentRecord firds,
            CancellationToken cancellationToken
        ) => inner.Resolve(market, row, firds, cancellationToken);
    }

    // Stands in for Xetra's product list with the one fund line it trades as EUNL.
    private sealed class XetraFund : IExchangeTradedProductDirectorySource
    {
        private static readonly Uri RowUrl = new($"{XetraList}#IE00B4L5Y983-XETR");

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
                    PayloadJson = "{\"symbols\":[\"EUNL\"]}",
                    Rows =
                    [
                        new()
                        {
                            Isin = "IE00B4L5Y983",
                            MarketIdentifierCode = "XETR",
                            Symbol = "EUNL",
                            Name = "iShs Core MSCI World U.ETF USD (Acc)",
                            ReportedCurrency = "EUR",
                            SourceUrl = RowUrl,
                        },
                    ],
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
    }
}
