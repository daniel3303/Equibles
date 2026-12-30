using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the reprocess manager's RELATIONAL replace branch — the transaction + set-based
/// ExecuteDelete that production runs — against real Postgres with lazy-loading proxies enabled,
/// exactly the configuration whose Include/lazy-load of a six-figure schedule once OOM-killed the
/// worker. The in-memory suite can only ever exercise the tracker-based fallback.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class NportFilingReprocessManagerRelationalTests : ParadeDbMcpTestBase
{
    public NportFilingReprocessManagerRelationalTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Run_FilingWithExistingHoldings_ReplacesScheduleThroughTheRelationalBranch()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BTEC",
            Name: "Big Tech Index ETF",
            Cik: "0001771146"
        );
        var filing = new NportFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            AccessionNumber = "0001104659-26-000099",
            FilingDate = new DateOnly(2026, 3, 30),
            ReportPeriodDate = new DateOnly(2026, 2, 28),
            ReportPeriodEnd = new DateOnly(2026, 2, 28),
            ParserVersion = 1,
        };
        DbContext.Add(stock);
        DbContext.Add(filing);
        // A schedule left by the previous parser version — the relational branch must delete it
        // set-based and land the reparsed rows in the same committed transaction.
        DbContext.Add(
            new NportHolding
            {
                Id = Guid.NewGuid(),
                NportFilingId = filing.Id,
                Name = "Stale Holding Corp",
                Cusip = "STALE0001",
                Balance = 1m,
                ValueUsd = 1m,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        await using var runCtx = Fixture.CreateDbContext();
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(filing.AccessionNumber, Arg.Any<string>())
            .Returns(ValidNportSubmission);
        var errorReporter = new ErrorReporter(
            ServiceScopeSubstitute.Create(
                (typeof(ErrorManager), new ErrorManager(new ErrorRepository(runCtx)))
            ),
            NullLogger<ErrorReporter>()
        );
        var manager = new NportFilingReprocessManager(
            new NportFilingRepository(runCtx),
            new EquityIssuerRepository(runCtx),
            secClient,
            runCtx,
            errorReporter,
            NullLogger<NportFilingReprocessManager>()
        );

        var result = await manager.Run();

        result.Processed.Should().Be(1);
        result.HoldingsAdded.Should().Be(2);
        result.Failed.Should().Be(0);

        var reprocessed = await DbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
        reprocessed.Holdings.Should().HaveCount(2);
        reprocessed.Holdings.Should().NotContain(h => h.Name == "Stale Holding Corp");
        reprocessed.Holdings.Should().Contain(h => h.Name == "Microsoft Corp");
        reprocessed.ReportedHoldingCount.Should().Be(2);
    }

    // The recorded ProShares UltraPro QQQ report read twice over a schedule stored without its
    // contracts: the set-based delete must take the first pass's contract rows with it, or the
    // second would leave orphans or collide with them.
    [Fact]
    public async Task Run_DerivativeSchedule_ReplacesContractRowsWithTheirHoldings()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "TQQQ",
            Name: "ProShares Trust",
            Cik: "0001174610"
        );
        var filing = new NportFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            AccessionNumber = "0002071691-26-025355",
            FilingDate = new DateOnly(2026, 10, 29),
            ReportPeriodDate = new DateOnly(2026, 8, 31),
            ReportPeriodEnd = new DateOnly(2027, 5, 31),
            ParserVersion = 1,
        };
        DbContext.Add(stock);
        DbContext.Add(filing);
        DbContext.Add(new NportHolding { NportFilingId = filing.Id, ValueUsd = 827542074.16m });
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var submission = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Sec",
                "Nport",
                "nport-p-0002071691-26-025355-excerpt.txt"
            )
        );

        for (var pass = 0; pass < 2; pass++)
        {
            await DbContext
                .Set<NportFiling>()
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.ParserVersion, 1));
            await using var runCtx = Fixture.CreateDbContext();
            var result = await CreateManager(runCtx, filing.AccessionNumber, submission).Run();

            result.Processed.Should().Be(1);
            result.Failed.Should().Be(0);
        }

        var holdings = await DbContext
            .Set<NportHolding>()
            .AsNoTracking()
            .Include(h => h.Derivatives)
            .ToListAsync();
        holdings.Should().HaveCount(12);
        var contracts = await DbContext.Set<NportDerivative>().AsNoTracking().ToListAsync();
        contracts.Should().HaveCount(11);
        contracts.Sum(c => c.NotionalAmount).Should().BeApproximately(94_525_517_362.96m, 0.01m);
        contracts
            .Where(c => c.Category == "SWP")
            .Should()
            .HaveCount(10)
            .And.OnlyContain(c =>
                c.ReceiveAmount == 0m
                && c.ReceiveCurrency == "USD"
                && c.PayAmount == 0m
                && c.PayCurrency == "USD"
                && c.UpfrontPaymentAmount == 0m
                && c.UpfrontPaymentCurrency == "USD"
                && c.UpfrontReceiptAmount == 0m
                && c.UpfrontReceiptCurrency == "USD"
            );
        holdings
            .Where(h => h.Derivatives.Count > 0)
            .Should()
            .HaveCount(11)
            .And.OnlyContain(h => h.Cusip == null && h.Isin == null);
    }

    // The recorded report read over a schedule stored before debt sections were: the old row's
    // unknown state must go with it, and the new rows carry what the report states.
    [Fact]
    public async Task Run_ScheduleStoredBeforeDebtTerms_ReplacesUnreadRowsWithReadOnes()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "PFRL",
            Name: "PGIM ETF Trust",
            Cik: "0001727074"
        );
        var filing = new NportFiling
        {
            EquityIssuerId = stock.Id,
            AccessionNumber = "0000940400-26-028365",
            FilingDate = new DateOnly(2026, 7, 28),
            ReportPeriodDate = new DateOnly(2026, 5, 29),
            ReportPeriodEnd = new DateOnly(2026, 8, 31),
            ParserVersion = 1,
        };
        DbContext.Add(stock);
        DbContext.Add(filing);
        DbContext.Add(
            new NportHolding
            {
                NportFilingId = filing.Id,
                Name = "Davis-Standard",
                ValueUsd = 85231.88m,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<NportHolding>().AsNoTracking().SingleAsync())
            .DebtSectionStated.Should()
            .BeNull("a writer that does not know the column leaves the row unread");
        var submission = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "Sec",
                "Nport",
                "nport-p-0000940400-26-028365-excerpt.txt"
            )
        );

        await using var runCtx = Fixture.CreateDbContext();
        var result = await CreateManager(runCtx, filing.AccessionNumber, submission).Run();

        result.Processed.Should().Be(1);
        result.Failed.Should().Be(0);
        var holdings = await DbContext.Set<NportHolding>().AsNoTracking().ToListAsync();
        holdings.Should().HaveCount(4).And.OnlyContain(h => h.DebtSectionStated != null);
        holdings
            .Where(h => h.DebtSectionStated == true)
            .Select(h => (h.DebtMaturityDate, h.DebtAnnualizedRate, h.DebtInterestPaidInKind))
            .Should()
            .BeEquivalentTo([
                ((DateOnly?)new DateOnly(2031, 1, 31), (decimal?)10.88m, (bool?)false),
                (null, 6.125m, false),
                (new DateOnly(2030, 3, 25), 9.25m, true),
            ]);
    }

    private static NportFilingReprocessManager CreateManager(
        Equibles.Data.EquiblesFinancialDbContext context,
        string accessionNumber,
        string submission
    )
    {
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient.GetDocumentContent(accessionNumber, Arg.Any<string>()).Returns(submission);
        return new NportFilingReprocessManager(
            new NportFilingRepository(context),
            new EquityIssuerRepository(context),
            secClient,
            context,
            new ErrorReporter(
                ServiceScopeSubstitute.Create(
                    (typeof(ErrorManager), new ErrorManager(new ErrorRepository(context)))
                ),
                NullLogger<ErrorReporter>()
            ),
            NullLogger<NportFilingReprocessManager>()
        );
    }

    // A trimmed NPORT-P submission with two holdings, laid out as real EDGAR filings are.
    private const string ValidNportSubmission = """
        <SEC-DOCUMENT>0001104659-26-000099.txt : 20260330
        <DOCUMENT>
        <TYPE>NPORT-P
        <TEXT>
        <XML>
        <?xml version="1.0" encoding="UTF-8"?>
        <edgarSubmission xmlns="http://www.sec.gov/edgar/nport">
          <headerData>
            <submissionType>NPORT-P</submissionType>
          </headerData>
          <formData>
            <genInfo>
              <regName>ETF Opportunities Trust</regName>
              <seriesName>Big Tech Index ETF</seriesName>
              <seriesId>S000087771</seriesId>
              <repPdEnd>2026-08-31</repPdEnd>
              <repPdDate>2026-02-28</repPdDate>
              <isFinalFiling>N</isFinalFiling>
            </genInfo>
            <fundInfo>
              <totAssets>287467294.33</totAssets>
              <totLiabs>193875501.04</totLiabs>
              <netAssets>93591793.29</netAssets>
            </fundInfo>
            <invstOrSecs>
              <invstOrSec>
                <name>AT&amp;T Inc</name>
                <cusip>00206R102</cusip>
                <balance>112500.00000000</balance>
                <units>NS</units>
                <curCd>USD</curCd>
                <valUSD>1794375.00000000</valUSD>
                <pctVal>1.92000000</pctVal>
                <assetCat>EC</assetCat>
                <issuerCat>CORP</issuerCat>
                <invCountry>US</invCountry>
              </invstOrSec>
              <invstOrSec>
                <name>Microsoft Corp</name>
                <cusip>594918104</cusip>
                <balance>5000.00000000</balance>
                <units>NS</units>
                <curCd>USD</curCd>
                <valUSD>2100000.00000000</valUSD>
                <pctVal>2.24000000</pctVal>
                <assetCat>EC</assetCat>
                <issuerCat>CORP</issuerCat>
                <invCountry>US</invCountry>
              </invstOrSec>
            </invstOrSecs>
          </formData>
        </edgarSubmission>
        </XML>
        </TEXT>
        </DOCUMENT>
        </SEC-DOCUMENT>
        """;
}
