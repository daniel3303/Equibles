using System.Net;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services;
using Equibles.Integrations.Gleif.Models;
using Equibles.Integrations.Lse;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.EquityMarkets;

// London's ETF sheet over a trimmed real capture: every currency line of a fund is its own row, keyed by ISIN, venue and
// the currency the sheet states, and carries the quotation unit that currency resolves to.
public class LseExchangeTradedProductSourceTests
{
    private const string Workbook =
        "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx";

    private static EquityMarket London => EquityMarketCatalog.TryGet("lse");

    [Fact]
    public async Task Capture_ListsEveryCurrencyLineOfAFundAsItsOwnRow()
    {
        using var db = Database();
        var source = Source(await Fixture("instrument-list.etfs.trimmed.xlsx"), db);
        source
            .SourceKey.Should()
            .NotBe(London.DirectorySource, "funds reconcile apart from shares");
        source.Supports(London).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("xetra")).Should().BeFalse();

        var snapshot = await source.CaptureProducts(London, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("lse-instrument-list-etfs-v1");
        snapshot.SourceUrl.Should().Be(LseInstrumentListClient.PublisherPage);
        snapshot.Excluded.Should().Be(0);
        snapshot
            .Rows.Select(row =>
                (row.Symbol, row.Isin, row.ReportedCurrency, row.SourceListingIdentifier)
            )
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("IWDA", "IE00B4L5Y983", "USD", "IE00B4L5Y983-XLON-USD"),
                    ("SWDA", "IE00B4L5Y983", "GBX", "IE00B4L5Y983-XLON-GBX"),
                    ("CSPX", "IE00B5BMR087", "USD", "IE00B5BMR087-XLON-USD"),
                    ("CSP1", "IE00B5BMR087", "GBX", "IE00B5BMR087-XLON-GBX"),
                    ("VUSA", "IE00B3XXRP09", "GBP", "IE00B3XXRP09-XLON-GBP"),
                    ("VUSD", "IE00B3XXRP09", "USD", "IE00B3XXRP09-XLON-USD"),
                    ("VWRL", "IE00B3RBWM25", "GBP", "IE00B3RBWM25-XLON-GBP"),
                    ("VWRD", "IE00B3RBWM25", "USD", "IE00B3RBWM25-XLON-USD"),
                    ("GDX", "IE00BQQP9F84", "USD", "IE00BQQP9F84-XLON-USD"),
                    ("FAAA", "LU2785470191", "EUR", "LU2785470191-XLON-EUR"),
                    ("S5UH", "IE00BD4TXW66", "HKD", "IE00BD4TXW66-XLON-HKD"),
                }
            );
        snapshot
            .Rows.Should()
            .AllSatisfy(row =>
            {
                row.MarketIdentifierCode.Should().Be("XLON");
                row.SourceSecurityIdentifier.Should().Be(row.Isin);
                row.SourceUrl.Fragment.Should().Be("#" + row.SourceListingIdentifier);
            });
        snapshot
            .Rows.Single(row => row.Symbol == "SWDA")
            .Name.Should()
            .Be("ISHRS CORE MSCI WORLD ETF USD (ACC)", "the fund, not its umbrella company");
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload.RootElement.GetProperty("AsAt").GetString().Should().Be("2026-11-30");
        payload.RootElement.GetProperty("Funds").GetArrayLength().Should().Be(11);
        payload
            .RootElement.TryGetProperty("CapturedAt", out _)
            .Should()
            .BeFalse("an unchanged list is stored once");
    }

    // The units come from each line's own row of the real sheet: SWDA and CSP1 are pence lines, while VUSA and VWRL are
    // pound lines of the same kind of fund, so no sterling line is assumed to be quoted in pence.
    [Theory]
    [InlineData("IWDA", "USD", 1)]
    [InlineData("SWDA", "GBP", 0.01)]
    [InlineData("CSPX", "USD", 1)]
    [InlineData("CSP1", "GBP", 0.01)]
    [InlineData("VUSA", "GBP", 1)]
    [InlineData("VUSD", "USD", 1)]
    [InlineData("VWRL", "GBP", 1)]
    [InlineData("VWRD", "USD", 1)]
    [InlineData("FAAA", "EUR", 1)]
    [InlineData("S5UH", "HKD", 1)]
    public async Task EachCurrencyLine_IsAnInputQuotedInTheUnitItsRowStates(
        string symbol,
        string currency,
        double multiplier
    )
    {
        using var db = Database();
        var source = Source(await Fixture("instrument-list.etfs.trimmed.xlsx"), db);
        var snapshot = await source.CaptureProducts(London, CancellationToken.None);
        var row = snapshot.Rows.Single(line => line.Symbol == symbol);
        var firds = Firds(row.Isin);

        var input = EquityMarketDirectoryImporter.CreateInput(
            London,
            source.SourceKey,
            row,
            await source.Resolve(London, row, firds, CancellationToken.None),
            firds,
            Issuer(row.Isin),
            exchangeTradedProduct: true
        );

        (input.TradingCurrency, input.QuoteUnitMultiplier)
            .Should()
            .Be((currency, (decimal?)(decimal)multiplier));
        (input.SourceSecurityIdentifier, input.SourceListingIdentifier, input.Ticker)
            .Should()
            .Be((row.Isin, row.SourceListingIdentifier, symbol));
        input.SecurityType.Should().Be(EquitySecurityKind.ExchangeTradedFund);
        input.LegalEntityIdentifier.Should().Be(firds.Lei);
        input.SourceUrl.Should().Be(row.SourceUrl.AbsoluteUri);
        // The snapshot checks a bound line against the currency its key states, which must be the input's own.
        EquityMarketDirectoryImporter
            .ListingKey(row)
            .Should()
            .Be(
                new EquityDirectoryListingKey(
                    row.Isin,
                    "XLON",
                    symbol,
                    currency,
                    row.Isin,
                    row.SourceListingIdentifier
                )
            );
    }

    [Fact]
    public async Task AFundStatedTwiceInOneCurrency_LeavesBothLinesOutAndCountsThem()
    {
        using var db = Database();
        var source = Source(
            await Fixture("instrument-list.etfs.repeated-currency-line.derived.xlsx"),
            db
        );

        var snapshot = await source.CaptureProducts(London, CancellationToken.None);

        snapshot.Excluded.Should().Be(2);
        snapshot.Rows.Should().HaveCount(9);
        snapshot.Rows.Should().NotContain(row => row.Isin == "IE00B4L5Y983");
    }

    [Fact]
    public async Task ASheetThatGivesTwoLinesOneSymbol_IsRefused()
    {
        using var db = Database();
        var source = Source(
            await Fixture("instrument-list.etfs.symbol-collision.derived.xlsx"),
            db
        );

        var capture = () => source.CaptureProducts(London, CancellationToken.None);

        await capture.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("lse-etp", "2026-12-31", false)]
    [InlineData("lse-etp", "2026-11-30", true)]
    [InlineData("lse", "2026-12-31", true)]
    public async Task AWorkbookOlderThanTheCommittedFundList_IsRefused(
        string committedSource,
        string committedAsAt,
        bool captures
    )
    {
        using var db = Database();
        var previous = new EquityDirectorySourceRecord
        {
            Source = "lse-instrument-list-etfs-v1",
            SourceRecordKey = LseInstrumentListClient.PublisherPage.AbsoluteUri,
            PayloadHash = "test",
            PayloadJson = $"{{\"AsAt\":\"{committedAsAt}\"}}",
        };
        db.Add(
            new EquityDirectorySnapshotState
            {
                Source = committedSource,
                SourceRecordKey = previous.SourceRecordKey,
                SourceRecordId = previous.Id,
                SourceRecord = previous,
                ObservedAt = DateTime.UtcNow,
            }
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var source = Source(await Fixture("instrument-list.etfs.trimmed.xlsx"), db);

        var capture = () => source.CaptureProducts(London, CancellationToken.None);

        if (captures)
            (await capture())
                .Rows.Should()
                .HaveCount(11, "only the fund list's own edition guards it");
        else
            await capture
                .Should()
                .ThrowAsync<InvalidDataException>()
                .WithMessage("*older than the committed 2026-12-31*");
    }

    [Fact]
    public async Task Resolve_NamesTheFundByTheLeiFirdsStates()
    {
        using var db = Database();
        var source = Source([], db);
        var row = new EquityMarketDirectoryRow
        {
            Isin = "IE00B4L5Y983",
            MarketIdentifierCode = "XLON",
            Symbol = "SWDA",
            Name = "ISHRS CORE MSCI WORLD ETF USD (ACC)",
            ReportedCurrency = "GBX",
            SourceUrl = new(LseInstrumentListClient.PublisherPage, "#IE00B4L5Y983-XLON-GBX"),
            SourceSecurityIdentifier = "IE00B4L5Y983",
            SourceListingIdentifier = "IE00B4L5Y983-XLON-GBX",
        };

        var product = await source.Resolve(London, row, Firds(row.Isin), CancellationToken.None);

        product.SourceIssuerIdentifier.Should().Be("549300QS4Q1IT6XCA514");
        (product.SourceUrl, product.ReportedCurrency).Should().Be((row.SourceUrl, "GBX"));
        var withoutLei = () =>
            source.Resolve(London, row, Firds(row.Isin, lei: null), CancellationToken.None);
        await withoutLei.Should().ThrowAsync<InvalidDataException>();
    }

    // A line keyed on the currency its row states may not take another from its product confirmation.
    [Fact]
    public void AnIdentifiedLineWhoseProductQuotesAnotherCurrency_IsRefused()
    {
        var row = new EquityMarketDirectoryRow
        {
            Isin = "IE00B4L5Y983",
            MarketIdentifierCode = "XLON",
            Symbol = "SWDA",
            Name = "ISHRS CORE MSCI WORLD ETF USD (ACC)",
            ReportedCurrency = "GBX",
            SourceUrl = new(LseInstrumentListClient.PublisherPage, "#IE00B4L5Y983-XLON-GBX"),
            SourceSecurityIdentifier = "IE00B4L5Y983",
            SourceListingIdentifier = "IE00B4L5Y983-XLON-GBX",
        };
        var product = new EquityMarketDirectoryProduct
        {
            SourceIssuerIdentifier = "549300QS4Q1IT6XCA514",
            SourceUrl = row.SourceUrl,
            ReportedCurrency = "USD",
            Evidence = new { },
        };

        var create = () =>
            EquityMarketDirectoryImporter.CreateInput(
                London,
                LseExchangeTradedProductSource.Key,
                row,
                product,
                Firds(row.Isin),
                Issuer(row.Isin),
                exchangeTradedProduct: true
            );

        create.Should().Throw<InvalidDataException>().WithMessage("*disagree*");
    }

    // The FCA FIRDS XLON lines of 2026-12-05's full files for the recorded funds: one line per ISIN, whatever its
    // currency lines, each naming the fund's own LEI.
    private static readonly Dictionary<string, (string Cfi, string Lei)> FcaLines = new()
    {
        ["IE00B4L5Y983"] = ("CEOGES", "549300QS4Q1IT6XCA514"),
        ["IE00B5BMR087"] = ("CEOGES", "5493006ESS9BM09FB892"),
        ["IE00B3XXRP09"] = ("CEOIES", "B8GS85IADJB33D8WL305"),
        ["IE00B3RBWM25"] = ("CEOIES", "EEXSPYGY7X8YAH8ZJF49"),
        ["IE00BQQP9F84"] = ("CEOGES", "549300SOSNCUUE5M4Y22"),
        ["LU2785470191"] = ("CECIMS", "213800KXK457TWGVGC28"),
        ["IE00BD4TXW66"] = ("CEOGMS", "549300UX2MQRL8NB9615"),
    };

    private static FirdsInstrumentRecord Firds(string isin, string lei = "") =>
        new()
        {
            Authority = "FCA",
            Isin = isin,
            Mic = "XLON",
            Cfi = FcaLines[isin].Cfi,
            Lei = lei == "" ? FcaLines[isin].Lei : lei,
            Currency = "GBP",
            RelevantCompetentAuthority = "GB",
            RelevantTradingVenue = "XLON",
        };

    private static GleifIssuerIdentity Issuer(string isin) =>
        new()
        {
            RequestedIsin = isin,
            LegalEntityIdentifier = FcaLines[isin].Lei,
            LegalName = "Fund " + isin,
            EntityStatus = "ACTIVE",
            RegistrationStatus = "ISSUED",
            RelatedIsins = [isin],
        };

    private static LseExchangeTradedProductSource Source(
        byte[] workbook,
        EquiblesFinancialDbContext db
    ) =>
        new(
            new LseInstrumentListClient(
                new HttpClient(
                    new LseInstrumentListTestHandler(
                        new Dictionary<string, (HttpStatusCode, string, byte[])>
                        {
                            [LseInstrumentListClient.ReportIndex.AbsoluteUri] = (
                                HttpStatusCode.OK,
                                "application/json",
                                File.ReadAllBytes(Asset("latest.json"))
                            ),
                            [Workbook] = (HttpStatusCode.OK, "binary/octet-stream", workbook),
                        }
                    )
                )
            ),
            new EquityDirectorySourceRecordRepository(db)
        );

    private static EquiblesFinancialDbContext Database() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

    private static Task<byte[]> Fixture(string name) => File.ReadAllBytesAsync(Asset(name));

    private static string Asset(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Lse", name);
}
