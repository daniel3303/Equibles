using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.EquityMarkets;

public partial class EquitySecondLineImportTests
{
    private const string ThreeD = "US88554D2053";
    private const string ThreeDLei = "5493003HHDOCCW4OP744";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Milan_LosingOneRegisterOrDirectoryLine_KeepsTheOtherAndBothHistories(
        bool registerWithdrawal
    )
    {
        await using var services = Services();
        var milan = EquityMarketCatalog.TryGet("euronext-milan");
        var company = Company("3D Systems Corp", null, null, (ThreeD, "88554D205"));
        AddLine(company, "US", null, "DDD", "USD");
        DbContext.Add(company);
        foreach (var mic in new[] { "BGEM", "ETLX" })
            DbContext.Add(
                new FirdsInstrumentRecord
                {
                    Authority = "ESMA",
                    Isin = ThreeD,
                    Mic = mic,
                    Lei = ThreeDLei,
                    Cfi = "ESVUFR",
                    Currency = "USD",
                    RelevantTradingVenue = "FRAB",
                    IssuerRequested = false,
                    ObservedAt = DateTime.UtcNow,
                }
            );
        await SeedRegister();
        var before = await Companies("BGEM", "ETLX");
        var bgem = MilanRow("BGEM", "1DDD");
        var etlx = MilanRow("ETLX", "4DDD");
        var both = new MilanRows([etlx, bgem, MilanRow("MTAH", "2DDD")]);

        var first = await Import(services, milan, both, ThreeDLei);

        (first.Imported, first.SecondLines, first.Skipped, first.Failed).Should().Be((2, 2, 1, 0));
        var lines = await DbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(line => line.MarketCountryCode == "IT")
            .ToDictionaryAsync(line => line.MarketIdentifierCode);
        lines.Keys.Should().BeEquivalentTo("BGEM", "ETLX");
        var held = company.Securities.Single().Id;
        foreach (var row in new[] { bgem, etlx })
        {
            var line = lines[row.MarketIdentifierCode];
            (line.EquitySecurityId, line.Ticker, line.IsSecondLine, line.TradingCurrency)
                .Should()
                .Be((held, row.Symbol, true, "EUR"));
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = line.Id,
                    SourceTicker = row.Symbol + ".MI",
                    Date = TradedOn,
                    Close = row == bgem ? 3m : 4m,
                }
            );
        }
        await DbContext.SaveChangesAsync();
        (await Companies("BGEM", "ETLX")).Should().Be(before);

        if (registerWithdrawal)
            await DbContext
                .Set<FirdsInstrumentRecord>()
                .Where(line => line.Isin == ThreeD && line.Mic == "ETLX")
                .ExecuteDeleteAsync();
        var next = await Import(
            services,
            milan,
            registerWithdrawal ? both : new MilanRows([bgem]),
            ThreeDLei
        );

        (next.Current, next.SecondLines, next.Failed).Should().Be((1, 1, 0));
        var kept = await Line(lines["BGEM"].Id);
        var ended = await Line(lines["ETLX"].Id);
        (kept.Active, kept.Listed, ended.Active, ended.Listed)
            .Should()
            .Be((true, true, false, false));
        var prices = await DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .ToDictionaryAsync(price => price.EquityListingId, price => price.Close);
        prices[kept.Id].Should().Be(3m);
        prices[ended.Id].Should().Be(4m);
        (await Companies("BGEM", "ETLX")).Should().Be(before);
    }

    private static EquityMarketDirectoryRow MilanRow(string mic, string symbol) =>
        new()
        {
            Isin = ThreeD,
            MarketIdentifierCode = mic,
            Symbol = symbol,
            Name = "3D SYSTEMS",
            ReportedCurrency = "EUR",
            SourceUrl = new Uri($"https://live.euronext.com/en/product/equities/{ThreeD}-{mic}"),
        };

    private sealed class MilanRows(List<EquityMarketDirectoryRow> rows)
        : IEquityMarketDirectorySource
    {
        public string SourceKey => "euronext";

        public bool Supports(EquityMarket market) => market.Code == "euronext-milan";

        public Task<EquityMarketDirectorySnapshot> Capture(
            EquityMarket market,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new EquityMarketDirectorySnapshot
                {
                    EvidenceSource = "euronext-milan-directory-v1",
                    SourceUrl = new Uri("https://live.euronext.com/en/markets/milan/equities/list"),
                    CapturedAt = DateTime.UtcNow,
                    PayloadJson = JsonSerializer.Serialize(rows),
                    Rows = rows,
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
                    SourceIssuerIdentifier = ThreeDLei,
                    Name = row.Name,
                    SourceUrl = row.SourceUrl,
                    ReportedCurrency = row.ReportedCurrency,
                    Evidence = new
                    {
                        row.Isin,
                        row.Symbol,
                        row.MarketIdentifierCode,
                    },
                }
            );
    }
}
