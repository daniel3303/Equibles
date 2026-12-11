using System.Net;
using System.Text.Json;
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

// London's ETC and ETN sheets over a trimmed real capture: every currency line is its own row, whichever sheet states
// it, and the kind comes from FIRDS alone, so a line FCA files as debt is refused by the gate.
public class LseExchangeTradedCommodityAndNoteSourceTests
{
    private const string Workbook =
        "https://docs.londonstockexchange.com/reports/instruments/Instrument%20list.xlsx";

    private static EquityMarket London => EquityMarketCatalog.TryGet("lse");

    [Fact]
    public async Task Capture_ListsEveryCurrencyLineOfBothSheetsAsItsOwnRow()
    {
        using var db = Database();
        var source = Source(db);
        source.SourceKey.Should().NotBe(LseExchangeTradedProductSource.Key);
        source.Supports(London).Should().BeTrue();
        source.Supports(EquityMarketCatalog.TryGet("xetra")).Should().BeFalse();

        var snapshot = await source.CaptureProducts(London, CancellationToken.None);

        snapshot.EvidenceSource.Should().Be("lse-instrument-list-etcs-etns-v1");
        snapshot.Excluded.Should().Be(0);
        snapshot
            .Rows.Select(row => (row.Symbol, row.ReportedCurrency, row.SourceListingIdentifier))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    ("SGLD", "USD", "IE00B579F325-XLON-USD"),
                    ("EGLN", "EUR", "IE00B4ND3602-XLON-EUR"),
                    ("SGLN", "GBX", "IE00B4ND3602-XLON-GBX"),
                    ("SSLN", "GBX", "IE00B4NCWG09-XLON-GBX"),
                    ("PHAU", "USD", "JE00B1VS3770-XLON-USD"),
                    ("PHGP", "GBX", "JE00B1VS3770-XLON-GBX"),
                    ("3GOL", "USD", "IE00B8HGT870-XLON-USD"),
                    ("XGDP", "GBP", "DE000A2T0VU5-XLON-GBP"),
                    ("BTCE", "GBP", "DE000A27Z304-XLON-GBP"),
                    ("2TSE", "EUR", "IE00BK5BZY66-XLON-EUR"),
                    ("3LGO", "GBX", "IE00B8HGT870-XLON-GBX"),
                    ("3LUS", "GBX", "IE00B7Y34M31-XLON-GBX"),
                }
            );
        snapshot
            .Rows.Should()
            .AllSatisfy(row =>
            {
                row.MarketIdentifierCode.Should().Be("XLON");
                row.SourceSecurityIdentifier.Should().Be(row.Isin);
            });
        using var payload = JsonDocument.Parse(snapshot.PayloadJson);
        payload.RootElement.GetProperty("AsAt").GetString().Should().Be("2026-11-30");
        payload.RootElement.GetProperty("Products").GetArrayLength().Should().Be(12);
    }

    // Each line's unit comes from its own row: SGLN is a pence line, XGDP and BTCE are pound lines, and EGLN is the euro
    // line of SGLN's own product; the kind is the note FIRDS states (CFI EY), never the sheet's title.
    [Theory]
    [InlineData("SGLN", "GBP", 0.01)]
    [InlineData("EGLN", "EUR", 1)]
    [InlineData("SGLD", "USD", 1)]
    [InlineData("XGDP", "GBP", 1)]
    [InlineData("BTCE", "GBP", 1)]
    [InlineData("2TSE", "EUR", 1)]
    public async Task EachAdmittedLine_IsANoteQuotedInTheUnitItsRowStates(
        string symbol,
        string currency,
        double multiplier
    )
    {
        using var db = Database();
        var source = Source(db);
        var snapshot = await source.CaptureProducts(London, CancellationToken.None);
        var row = snapshot.Rows.Single(line => line.Symbol == symbol);
        var firds = Firds(row.Isin);
        EquityMarketDirectoryGate.IsExchangeTradedProductLine(London, row, firds).Should().BeTrue();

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
        input.SecurityType.Should().Be(EquitySecurityKind.ExchangeTradedNote);
        (input.Source, input.SourceListingIdentifier)
            .Should()
            .Be((LseExchangeTradedCommodityAndNoteSource.Key, row.SourceListingIdentifier));
    }

    // PHAU and 3LUS sit on the ETC and ETN sheets, but the register files them as debt (CFI DA): the gate refuses them,
    // and FIRDS's universe never loads that class, so in a pass they have no product record at all.
    [Theory]
    [InlineData("PHAU", "DAZSPR")]
    [InlineData("3LUS", "DAZSGR")]
    public async Task ALineTheRegisterFilesAsDebt_IsRefusedByTheGate(string symbol, string cfi)
    {
        using var db = Database();
        var snapshot = await Source(db).CaptureProducts(London, CancellationToken.None);
        var row = snapshot.Rows.Single(line => line.Symbol == symbol);
        var debt = new FirdsInstrumentRecord
        {
            Authority = "FCA",
            Isin = row.Isin,
            Mic = "XLON",
            Cfi = cfi,
            Lei = "213800QFA5KMBW5CVX71",
            RelevantTradingVenue = "XLON",
        };

        EquityMarketDirectoryGate.IsExchangeTradedProductLine(London, row, debt).Should().BeFalse();
        EquityMarketDirectoryGate.IsExchangeTradedProductLine(London, row, null).Should().BeFalse();
    }

    // The FCA FIRDS XLON lines production held on 2026-12-11 for the recorded admitted products.
    private static readonly Dictionary<string, (string Cfi, string Lei)> FcaLines = new()
    {
        ["IE00B4ND3602"] = ("EYAYFT", "549300FFWKNV32902C16"),
        ["IE00B579F325"] = ("EYAYFT", "635400BMHI1HQJRHYS23"),
        ["DE000A2T0VU5"] = ("EYAYFT", "549300FXP9JMVJDIO346"),
        ["DE000A27Z304"] = ("EYAYFM", "875500BTZPKWM4X8R658"),
        ["IE00BK5BZY66"] = ("EYAYFS", "635400TLFJSNHVSOFH59"),
    };

    private static FirdsInstrumentRecord Firds(string isin) =>
        new()
        {
            Authority = "FCA",
            Isin = isin,
            Mic = "XLON",
            Cfi = FcaLines[isin].Cfi,
            Lei = FcaLines[isin].Lei,
            Currency = "GBP",
            RelevantCompetentAuthority = "GB",
            RelevantTradingVenue = "XLON",
        };

    private static GleifIssuerIdentity Issuer(string isin) =>
        new()
        {
            RequestedIsin = isin,
            LegalEntityIdentifier = FcaLines[isin].Lei,
            LegalName = "Issuer " + isin,
            EntityStatus = "ACTIVE",
            RegistrationStatus = "ISSUED",
            RelatedIsins = [isin],
        };

    private static LseExchangeTradedCommodityAndNoteSource Source(EquiblesFinancialDbContext db) =>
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
                            [Workbook] = (
                                HttpStatusCode.OK,
                                "binary/octet-stream",
                                File.ReadAllBytes(Asset("instrument-list.etcs-etns.trimmed.xlsx"))
                            ),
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

    private static string Asset(string name) =>
        Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Lse", name);
}
