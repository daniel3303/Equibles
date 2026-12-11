using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The fund-owner read of a US listing with both a CUSIP and an ISIN joins each identity leg to
/// the latest reports on its own and concatenates them; PostgreSQL must run that shape, count,
/// filter and page it as one list.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class NportFundsHoldingStockPostgresTests : ParadeDbMcpTestBase
{
    private const string LinCusip = "G54950103";
    private const string LinIsin = "IE000S9YS762";

    public NportFundsHoldingStockPostgresTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetFundsHoldingStock_CusipAndIsinLegs_CountFilterAndPageAsOneList()
    {
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "LIN",
                Name: "Linde",
                Cik: "0001707925",
                Cusip: LinCusip,
                Isin: LinIsin
            )
        );
        AddPosition("S000000001", "Cusip Fund", LinCusip, null, 5_000m);
        AddPosition("S000000002", "Masked Fund", "000000000", LinIsin, 4_000m);
        AddPosition("S000000003", "Empty Fund", null, LinIsin, 3_000m);
        AddPosition("S000000004", "Both Fund", LinCusip, LinIsin, 2_000m);
        AddPosition("S000000005", "Other Fund", "123456789", LinIsin, 1_000m);
        await DbContext.SaveChangesAsync();
        var tools = new NportTools(
            new NportFilingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            ErrorManager,
            NullLogger<NportTools>()
        );

        var all = await tools.GetFundsHoldingStock("LIN");
        var page = await tools.GetFundsHoldingStock("LIN", maxResults: 2, offset: 1);
        var filtered = await tools.GetFundsHoldingStock("LIN", registrantOrSeries: "empty");

        all.Should().Contain("4 current fund positions");
        all.Should().NotContain("Other Fund");
        page.Should().Contain("Masked Fund").And.Contain("Empty Fund");
        page.Should().NotContain("Cusip Fund").And.NotContain("Both Fund");
        filtered.Should().Contain("1 current fund positions").And.Contain("Empty Fund");
    }

    private void AddPosition(
        string seriesId,
        string seriesName,
        string cusip,
        string isin,
        decimal valueUsd
    )
    {
        var filingDate = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-2);
        var filing = new NportFiling
        {
            RegistrantCik = "36405",
            RegistrantName = "Series Trust",
            AccessionNumber = $"acc-{seriesId}",
            FilingDate = filingDate,
            SeriesId = seriesId,
            SeriesName = seriesName,
            ReportPeriodDate = filingDate.AddMonths(-1),
            ReportPeriodEnd = filingDate,
            ParserVersion = NportFiling.CurrentParserVersion,
        };
        filing.Holdings.Add(
            new NportHolding
            {
                NportFilingId = filing.Id,
                Name = "Linde",
                Cusip = cusip,
                Isin = isin,
                Balance = valueUsd / 100,
                Units = "NS",
                ValueUsd = valueUsd,
                PercentValue = 1m,
                PayoffProfile = "Long",
            }
        );
        DbContext.Add(filing);
    }
}
