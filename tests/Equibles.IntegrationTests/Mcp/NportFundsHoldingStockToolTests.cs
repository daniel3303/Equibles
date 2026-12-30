using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Mcp;

public class NportFundsHoldingStockToolTests : IDisposable
{
    private const string HeldCusip = "037833100";

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly NportTools _tools;

    public NportFundsHoldingStockToolTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration()
        );
        _tools = new NportTools(
            new NportFilingRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            errorManager: null,
            NullLogger<NportTools>.Instance
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task GetFundsHoldingStock_StockWithoutCusipOrIsin_ReturnsNoIdentityMessage()
    {
        SeedStock("NOCU", cusip: null);

        var result = await _tools.GetFundsHoldingStock("NOCU");

        result.Should().Contain("No CUSIP or ISIN is on record for NOCU");
    }

    // A foreign-domiciled US listing: some filers state its CUSIP, others have none and state only
    // its ISIN, masked as zeros or left empty. Every form is the same position, counted once.
    [Fact]
    public async Task GetFundsHoldingStock_ForeignIsinUsListing_ReadsCusipAndIsinOnlyLinesOnce()
    {
        SeedStock("LIN", LinCusip, isin: LinIsin);
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");
        AddPosition(fund, "S000000001", "Cusip Fund", LinCusip, null, 5_000m);
        AddPosition(fund, "S000000002", "Masked Fund", "000000000", LinIsin, 4_000m);
        AddPosition(fund, "S000000003", "Empty Fund", null, LinIsin, 3_000m);
        AddPosition(fund, "S000000004", "Both Fund", LinCusip, LinIsin, 2_000m);
        // A real CUSIP of another security never rides in on this ISIN.
        AddPosition(fund, "S000000005", "Other Fund", "123456789", LinIsin, 1_000m);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("LIN");

        result.Should().Contain("4 current fund positions");
        result.Should().Contain("Cusip Fund");
        result.Should().Contain("Masked Fund");
        result.Should().Contain("Empty Fund");
        result.Should().Contain("Both Fund");
        result.Should().NotContain("Other Fund");
    }

    // A US listing whose security has no CUSIP on record is read by its ISIN alone, whatever
    // CUSIP a filer states beside it.
    [Fact]
    public async Task GetFundsHoldingStock_UsListingWithIsinOnly_ReadsEveryLineCarryingTheIsin()
    {
        SeedStock("LIN", cusip: null, isin: LinIsin);
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");
        AddPosition(fund, "S000000001", "Stated Fund", LinCusip, LinIsin, 5_000m);
        AddPosition(fund, "S000000002", "Masked Fund", "000000000", LinIsin, 4_000m);
        AddPosition(fund, "S000000003", "Cusip Only Fund", LinCusip, null, 3_000m);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("LIN");

        result.Should().Contain("2 current fund positions");
        result.Should().Contain("Stated Fund").And.Contain("Masked Fund");
        result.Should().NotContain("Cusip Only Fund");
    }

    // A company's closed line had the same ticker as the one it lists now, and another security.
    [Fact]
    public async Task GetFundsHoldingStock_ByListingId_ReadsThatLinesSecurityAlone()
    {
        const string closedCusip = "123456789";
        var stock = SeedStock("BACK", HeldCusip);
        var security = new EquitySecurity
        {
            Issuer = stock,
            EquityIssuerId = stock.Id,
            Cusip = closedCusip,
        };
        security.Listings.Add(
            new EquityListing
            {
                Security = security,
                EquitySecurityId = security.Id,
                Ticker = "BACK",
                MarketCountryCode = "US",
                Active = false,
                DelistedOn = new DateOnly(2009, 3, 2),
            }
        );
        _dbContext.Add(security);
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");
        AddPosition(fund, "S000000001", "Current Fund", HeldCusip, null, 5_000m);
        AddPosition(fund, "S000000002", "Closed Fund", closedCusip, null, 4_000m);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock($"{stock.Presentation.Listing.Id}");

        result.Should().Contain("Current Fund").And.NotContain("Closed Fund");
    }

    [Fact]
    public async Task GetFundsHoldingStock_NoFundHoldsTheStock_ReturnsEmptyMessage()
    {
        SeedStock("AAPL", HeldCusip);

        var result = await _tools.GetFundsHoldingStock("AAPL");

        result.Should().Contain("No current position in AAPL matched the ingested latest");
        result.Should().Contain("dataset coverage result, not evidence that no fund reports one");
    }

    [Fact]
    public async Task GetFundsHoldingStock_FundHoldsStockOnLatestReport_ReturnsThePosition()
    {
        SeedStock("AAPL", HeldCusip);
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");

        var filing = MakeFiling(fund.Id, "acc-current", RecentFilingDate);
        filing.Holdings.Add(MakeHolding(HeldCusip, 5_000_000m));
        _dbContext.Set<NportFiling>().Add(filing);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("AAPL");

        result.Should().Contain("VANGUARD INDEX FUNDS");
        result.Should().Contain("Vanguard 500 Index Fund");
        result.Should().Contain("1 current fund positions");
    }

    [Fact]
    public async Task GetFundsHoldingStock_PositionOnlyOnAnOlderReport_IsExcluded()
    {
        // The fund held the stock on an older report but not on its latest one — the
        // position was exited, so the reverse lookup must not show it as current.
        SeedStock("AAPL", HeldCusip);
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");

        var older = MakeFiling(fund.Id, "acc-older", RecentFilingDate.AddMonths(-7));
        older.Holdings.Add(MakeHolding(HeldCusip, 5_000_000m));
        _dbContext.Set<NportFiling>().Add(older);

        var latest = MakeFiling(fund.Id, "acc-latest", RecentFilingDate);
        latest.Holdings.Add(MakeHolding("XXXXXXXXX", 1_000_000m));
        _dbContext.Set<NportFiling>().Add(latest);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("AAPL");

        result.Should().Contain("No current position in AAPL matched the ingested latest");
        result.Should().Contain("dataset coverage result, not evidence that no fund reports one");
    }

    [Fact]
    public async Task GetFundsHoldingStock_PositionReportedUnderRetiredCusipAlias_IsResolved()
    {
        // The stock's issuer-level CUSIP changed: the current CUSIP is on the stock, the retired one
        // is recorded as a CommonStockCusipAlias. A fund still reports the position under the OLD CUSIP
        // (a laggard filer, and every historical report forever), so the reverse lookup must resolve it
        // through the alias — mirroring the 13F import-time alias union — instead of showing the fund
        // as having exited.
        EquityIssuer stock = SeedStock("BBUC", cusip: "113006100");
        _dbContext
            .Set<EquityIssuerCusipAlias>()
            .Add(new EquityIssuerCusipAlias { EquityIssuerId = stock.Id, Cusip = "11259V106" });
        _dbContext.SaveChanges();

        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");
        var filing = MakeFiling(fund.Id, "acc-current", RecentFilingDate);
        filing.Holdings.Add(MakeHolding("11259V106", 5_000_000m));
        _dbContext.Set<NportFiling>().Add(filing);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("BBUC");

        result.Should().Contain("VANGUARD INDEX FUNDS");
        result.Should().Contain("1 current fund positions");
    }

    [Fact]
    public async Task GetFundsHoldingStock_FlattensAndEscapesExternalMarkdownBoundaries()
    {
        EquityIssuer stock = SeedStock("AAPL", HeldCusip);
        stock.Name = "APPLE\n# SYNTHETIC | INC";
        EquityIssuer fund = SeedStock("VOO", cusip: null, cik: "0000036405");
        var filing = MakeFiling(fund.Id, "acc-current", RecentFilingDate);
        filing.RegistrantName = "VANGUARD\n# ROW | TRUST";
        filing.SeriesName = "INDEX\r\nFUND | EXTRA";
        var holding = MakeHolding(HeldCusip, 5_000_000m);
        holding.Units = "N|S\nEXTRA";
        holding.PayoffProfile = "Long\n# EXTRA | CELL";
        filing.Holdings.Add(holding);
        _dbContext.Add(filing);
        await _dbContext.SaveChangesAsync();

        var result = await _tools.GetFundsHoldingStock("AAPL");

        result.Should().Contain("Funds holding AAPL");
        result.Should().NotContain("SYNTHETIC");
        result.Should().Contain("VANGUARD # ROW \\| TRUST");
        result.Should().Contain("INDEX  FUND \\| EXTRA");
        result.Should().Contain("N\\|S EXTRA");
        result.Should().Contain("Long # EXTRA \\| CELL");
        result.Should().NotContain("\n# SYNTHETIC");
        result.Should().NotContain("\n# ROW");
    }

    [Fact]
    public async Task GetFundsHoldingStock_NoMatchFlattensAndEscapesCallerFilter()
    {
        SeedStock("AAPL", HeldCusip);

        var result = await _tools.GetFundsHoldingStock(
            "AAPL",
            registrantOrSeries: "BAD\n# FILTER | VALUE"
        );

        result.Should().Contain("BAD # FILTER \\| VALUE");
        result.Should().NotContain("\n# FILTER");
        result.Should().Contain("dataset coverage result");
    }

    [Fact]
    public async Task GetFundsHoldingStock_OffsetPagesAfterValueRanking_AndRejectsPastEnd()
    {
        SeedStock("AAPL", HeldCusip);
        EquityIssuer lowFund = SeedStock("LOWF", cusip: null, cik: "0000001001");
        EquityIssuer highFund = SeedStock("HIGHF", cusip: null, cik: "0000001002");
        var low = MakeFiling(lowFund.Id, "low", RecentFilingDate);
        low.SeriesId = "SLOW";
        low.SeriesName = "Low Value Fund";
        low.Holdings.Add(MakeHolding(HeldCusip, 1_000m));
        var high = MakeFiling(highFund.Id, "high", RecentFilingDate);
        high.SeriesId = "SHIGH";
        high.SeriesName = "High Value Fund";
        high.Holdings.Add(MakeHolding(HeldCusip, 2_000m));
        _dbContext.Set<NportFiling>().AddRange(low, high);
        await _dbContext.SaveChangesAsync();

        var page = await _tools.GetFundsHoldingStock("AAPL", maxResults: 1, offset: 1);
        var pastEnd = await _tools.GetFundsHoldingStock("AAPL", offset: 2);

        page.Should().Contain("Low Value Fund").And.NotContain("High Value Fund");
        page.Should().Contain("Showing results 2-2 of 2 (the last page)");
        pastEnd.Should().Contain("No results at offset 2 - only 2 current fund positions match");
    }

    private const string LinCusip = "G54950103";
    private const string LinIsin = "IE000S9YS762";

    private void AddPosition(
        EquityIssuer fund,
        string seriesId,
        string seriesName,
        string cusip,
        string isin,
        decimal valueUsd
    )
    {
        var filing = MakeFiling(fund.Id, $"acc-{seriesId}", RecentFilingDate);
        filing.SeriesId = seriesId;
        filing.SeriesName = seriesName;
        var holding = MakeHolding(cusip, valueUsd);
        holding.Isin = isin;
        filing.Holdings.Add(holding);
        _dbContext.Set<NportFiling>().Add(filing);
    }

    private EquityIssuer SeedStock(
        string ticker,
        string cusip,
        string cik = null,
        string isin = null
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker == "VOO" ? "Vanguard 500 Index Fund" : $"{ticker} Inc.",
            Cik: cik ?? $"00009430{Math.Abs(ticker.GetHashCode()) % 100:D2}",
            Cusip: cusip,
            Isin: isin
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        _dbContext.SaveChanges();
        return stock;
    }

    // Recent relative date: GetFundsHoldingStock now applies an 18-month recency floor
    // to "current" holders, so seeded reports must stay inside it as time passes.
    private static DateOnly RecentFilingDate =>
        DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-2);

    private static NportFiling MakeFiling(Guid stockId, string accession, DateOnly filingDate)
    {
        return new NportFiling
        {
            EquityIssuerId = stockId,
            AccessionNumber = accession,
            FilingDate = filingDate,
            IsAmendment = false,
            RegistrantName = "VANGUARD INDEX FUNDS",
            SeriesName = "Vanguard 500 Index Fund",
            SeriesId = "S000002277",
            ReportPeriodDate = filingDate.AddMonths(-1),
            ReportPeriodEnd = filingDate,
            TotalAssets = 1_200_000_000m,
            TotalLiabilities = 50_000_000m,
            NetAssets = 1_150_000_000m,
        };
    }

    private static NportHolding MakeHolding(string cusip, decimal valueUsd)
    {
        return new NportHolding
        {
            Name = "Apple Inc.",
            Cusip = cusip,
            Balance = valueUsd / 250m,
            Units = "NS",
            Currency = "USD",
            ValueUsd = valueUsd,
            PercentValue = 0.43m,
            PayoffProfile = "Long",
            AssetCategory = "EC",
            IssuerCategory = "CORP",
            InvestmentCountry = "US",
        };
    }
}
