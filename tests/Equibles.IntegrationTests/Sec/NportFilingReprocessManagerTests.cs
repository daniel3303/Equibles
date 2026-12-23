using System.Diagnostics;
using System.Net;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

public class NportFilingReprocessManagerTests
{
    [Fact]
    public async Task Run_StaleFilingWithNoHoldings_FetchesReparsesAndStampsVersion()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        // A filing imported before holdings were parsed correctly: version 0, zero holdings.
        var filing = SeedFiling(dbContext, stock, parserVersion: 0);
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        var result = await manager.Run();

        result.Total.Should().Be(1);
        result.Processed.Should().Be(1);
        result.HoldingsAdded.Should().Be(2);
        result.Failed.Should().Be(0);
        await secClient
            .Received()
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );

        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
        reprocessed.Holdings.Should().HaveCount(2);
        reprocessed.Holdings.Should().Contain(h => h.Name == "AT&T Inc" && h.Cusip == "00206R102");
        reprocessed.ReportedHoldingCount.Should().Be(2);
        reprocessed.NetAssets.Should().Be(93591793.29m);
    }

    [Fact]
    public async Task Run_FilingWithExistingHoldings_ReplacesTheStoredSchedule()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        var filing = SeedFiling(dbContext, stock, parserVersion: 1);
        // A schedule left by the previous parser version — reprocess must replace it, not append
        // to it or keep it.
        dbContext.Add(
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
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        var result = await manager.Run();

        result.Processed.Should().Be(1);
        result.HoldingsAdded.Should().Be(2);
        result.Failed.Should().Be(0);

        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
        reprocessed.Holdings.Should().HaveCount(2);
        reprocessed.Holdings.Should().NotContain(h => h.Name == "Stale Holding Corp");
        reprocessed.Holdings.Should().Contain(h => h.Name == "Microsoft Corp");
    }

    [Fact]
    public async Task Run_EdgarRequestTimeout_BurnsAnAttemptInsteadOfAbortingTheRun()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        SeedFiling(dbContext, stock, parserVersion: 0);
        // The EDGAR client's HttpClient timeout surfaces as TaskCanceledException while the run's
        // own token stays live — it must burn an attempt like any other fetch failure, not escape
        // and abort the run (which would re-select the same slow filing first, forever).
        secClient
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromException<string>(
                    new TaskCanceledException("HttpClient.Timeout of 120 seconds elapsed")
                )
            );

        var result = await manager.Run();

        result.Processed.Should().Be(0);
        result.Failed.Should().Be(1);
        var filing = await dbContext.Set<NportFiling>().SingleAsync();
        filing.ReprocessAttempts.Should().Be(1);
        filing.ParserVersion.Should().Be(0);
    }

    [Fact]
    public async Task Run_FilingAlreadyAtCurrentVersion_IsLeftUntouched()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        SeedFiling(dbContext, stock, parserVersion: NportFiling.CurrentParserVersion);

        var result = await manager.Run();

        result.Total.Should().Be(0);
        result.Processed.Should().Be(0);
        // A current-version filing is never re-fetched.
        await secClient
            .DidNotReceive()
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Run_FilingWithEmptyHoldings_StampsVersionWithNoHoldings()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        SeedFiling(dbContext, stock, parserVersion: 0);
        secClient
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(EmptyHoldingsSubmission);

        var result = await manager.Run();

        result.Processed.Should().Be(1);
        result.HoldingsAdded.Should().Be(0);
        result.Failed.Should().Be(0);

        // A legitimately empty filing still advances, so it doesn't re-select itself forever.
        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
        reprocessed.Holdings.Should().BeEmpty();
    }

    // The stored schedule is still the older reading, so no number of failures may mark it as read.
    [Fact]
    public async Task Run_FetchKeepsFailing_KeepsItsVersionAndIsReadWhenEdgarAnswers()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        SeedFiling(dbContext, stock, parserVersion: 0);
        AnswerWith(secClient, "");

        for (
            var attempt = 1;
            attempt <= NportFilingReprocessManager.MaxReprocessAttempts + 2;
            attempt++
        )
        {
            (await manager.Run()).Failed.Should().Be(1);
            var failing = await dbContext.Set<NportFiling>().AsNoTracking().SingleAsync();
            failing.ReprocessAttempts.Should().Be(attempt);
            failing.ParserVersion.Should().Be(0);
        }

        AnswerWith(secClient, ValidNportSubmission);
        (await manager.Run()).Processed.Should().Be(1);
        var read = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        read.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
        read.ReprocessAttempts.Should().Be(0);
        read.Holdings.Should().HaveCount(2);
    }

    [Fact]
    public async Task Run_SeveralFilings_ReadsTheNewestFirstAndFailedOnesLast()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        SeedFiling(dbContext, stock, 0, "0001104659-24-000001", new DateOnly(2024, 1, 30));
        SeedFiling(dbContext, stock, 0, "0001104659-26-000002", new DateOnly(2026, 11, 30));
        SeedFiling(dbContext, stock, 0, "0001104659-25-000003", new DateOnly(2025, 6, 30));
        SeedFiling(dbContext, stock, 0, "0001104659-26-000004", new DateOnly(2026, 12, 1), 1);
        AnswerWith(secClient, ValidNportSubmission);

        await manager.Run();

        Requested(secClient)
            .Should()
            .Equal(
                "0001104659-26-000002",
                "0001104659-25-000003",
                "0001104659-24-000001",
                "0001104659-26-000004"
            );
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Run_SecRefuses_SendsNoFurtherRequestAndSaysWhy(HttpStatusCode status)
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        for (var i = 1; i <= 3; i++)
            SeedFiling(dbContext, stock, 0, $"0001104659-26-00000{i}", new DateOnly(2026, i, 1));
        secClient
            .GetDocumentContentForReplay("0001104659-26-000003", "0001771146", default)
            .Returns(ValidNportSubmission);
        secClient
            .GetDocumentContentForReplay("0001104659-26-000002", "0001771146", default)
            .Returns<string>(_ => throw new SecRefusedException(status, "Too many", "url"));

        var result = await manager.Run();

        result.Processed.Should().Be(1);
        result.StoppedBecause.Should().Be($"SEC answered {(int)status}: Too many");
        Requested(secClient).Should().Equal("0001104659-26-000003", "0001104659-26-000002");
        // The next run starts with the filing never tried, so one refused filing cannot stop them all.
        secClient.ClearReceivedCalls();
        await manager.Run();
        Requested(secClient).Should().Equal("0001104659-26-000001", "0001104659-26-000002");
    }

    [Fact]
    public async Task Run_EveryDownloadFails_StopsAfterAFewInARow()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        var limit = NportFilingReprocessManager.MaxFailuresInARow;
        for (var i = 0; i < limit + 5; i++)
            SeedFiling(dbContext, stock, 0, $"0001104659-26-0001{i:00}");
        AnswerWith(secClient, "");

        var result = await manager.Run();

        result.Failed.Should().Be(limit);
        result.StoppedBecause.Should().Contain("in a row");
        Requested(secClient).Should().HaveCount(limit);
    }

    [Fact]
    public async Task Run_ManyUnreadableFilings_TriesABoundedNumberLeastTriedFirst()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        var limit = NportFilingReprocessManager.MaxUnreadablePerRun;
        for (var i = 0; i < limit + 10; i++)
            SeedFiling(dbContext, stock, 0, $"0001104659-26-0001{i:00}", attempts: 3 + i);
        AnswerWith(secClient, ValidNportSubmission);

        var result = await manager.Run();

        result.Processed.Should().Be(limit);
        Requested(secClient)
            .Should()
            .Equal(Enumerable.Range(0, limit).Select(i => $"0001104659-26-0001{i:00}"));
    }

    [Fact]
    public async Task Run_SeveralFilings_PausesBetweenDownloads()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        manager.RequestInterval.Should().Be(TimeSpan.Zero);
        manager.RequestInterval = TimeSpan.FromMilliseconds(200);
        var stock = SeedStock(dbContext);
        var starts = new List<long>();
        for (var i = 1; i <= 3; i++)
            SeedFiling(dbContext, stock, 0, $"0001104659-26-00000{i}");
        secClient
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                starts.Add(Stopwatch.GetTimestamp());
                return ValidNportSubmission;
            });

        await manager.Run();

        starts.Should().HaveCount(3);
        starts
            .Zip(starts.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a, b))
            .Should()
            .OnlyContain(gap => gap >= TimeSpan.FromMilliseconds(190));
    }

    [Fact]
    public async Task Run_FullFidelitySeries_KeepsTheWholeScheduleInsteadOfNarrowing()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        // No tracked stock carries either CUSIP in the submission, so the narrowing a sweep-
        // discovered filing normally gets would leave the schedule empty.
        var filing = SeedSweepFiling(dbContext, parserVersion: 0);
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        var result = await manager.Run(SeriesSet("S000087771"));

        result.HoldingsAdded.Should().Be(2);
        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.Holdings.Should().HaveCount(2);
        reprocessed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);
    }

    [Fact]
    public async Task Run_SweepFilingOfAnUnlistedSeries_IsStillNarrowed()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var filing = SeedSweepFiling(dbContext, parserVersion: 0);
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        // An opt-in for some other series must not widen this one.
        var result = await manager.Run(SeriesSet("S000030003"));

        result.HoldingsAdded.Should().Be(0);
        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed.Holdings.Should().BeEmpty();
    }

    // Re-narrowing keeps what the sweep keeps: a US-listed security's lines stated by ISIN alone,
    // never a security listed only abroad or a real CUSIP we do not track beside a tracked ISIN.
    [Fact]
    public async Task Run_SweepFiling_KeepsIsinOnlyLinesOfAUsListedSecurity()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        dbContext.AddRange(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "LIN",
                Name: "Linde",
                Cusip: "G54950103",
                Isin: "IE000S9YS762"
            ),
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "1AMCR",
                Name: "Amcor",
                Isin: "JE00BV7DQ550",
                MarketCountryCode: "IT",
                MarketIdentifierCode: "XMIL"
            )
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        var filing = SeedSweepFiling(dbContext, parserVersion: 0);
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(IsinOnlySubmission);

        var result = await manager.Run(SeriesSet());

        result.HoldingsAdded.Should().Be(2);
        var reprocessed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        reprocessed
            .Holdings.Select(h => h.Name)
            .Should()
            .BeEquivalentTo(["Linde Masked", "Linde Empty"]);
    }

    [Fact]
    public async Task Run_OptedInFilingStillNarrowed_IsReenrolledAndHealed()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        // Already at the current parser version, so the version-driven pass would never select it —
        // but its stored schedule is one row against the two the filing reported, the fingerprint of
        // a filing persisted while the series was still being narrowed.
        var filing = SeedSweepFiling(
            dbContext,
            parserVersion: NportFiling.CurrentParserVersion,
            reportedHoldingCount: 2
        );
        SeedHolding(dbContext, filing, "AT&T Inc", "00206R102");
        secClient
            .GetDocumentContentForReplay(
                filing.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        var result = await manager.Run(SeriesSet("S000087771"));

        result.Processed.Should().Be(1);
        var healed = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        healed.Holdings.Should().HaveCount(2);
        healed.ParserVersion.Should().Be(NportFiling.CurrentParserVersion);

        // Self-clearing: a healed filing matches its reported count, so a second pass leaves it be.
        dbContext.ChangeTracker.Clear();
        secClient.ClearReceivedCalls();
        var second = await manager.Run(SeriesSet("S000087771"));

        second.Total.Should().Be(0);
        await secClient
            .DidNotReceive()
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Run_NarrowedFilingOfAnUnlistedSeries_IsNotReenrolled()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var filing = SeedSweepFiling(
            dbContext,
            parserVersion: NportFiling.CurrentParserVersion,
            reportedHoldingCount: 2
        );
        SeedHolding(dbContext, filing, "AT&T Inc", "00206R102");

        var result = await manager.Run(SeriesSet("S000030003"));

        result.Total.Should().Be(0);
        await secClient
            .DidNotReceive()
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
    }

    // A version that only adds a fact shown for a fund's newest report re-reads that report and
    // leaves the rest of the series' history as stored.
    [Fact]
    public async Task Run_FilingsAtTheWholeHistoryVersion_RereadsOnlyTheReportTheSeriesServes()
    {
        var (manager, dbContext, secClient) = CreateManagerWithDeps();
        var stock = SeedStock(dbContext);
        var older = SeedFiling(
            dbContext,
            stock,
            NportFiling.WholeHistoryParserVersion,
            "0001104659-26-000098"
        );
        var served = SeedFiling(dbContext, stock, NportFiling.WholeHistoryParserVersion);
        dbContext.Add(
            new FundSeries
            {
                IdentityKey = $"cs:{stock.Id}",
                Slug = "big-tech-index-etf",
                SeriesId = "S000087771",
                EquityIssuerId = stock.Id,
                LatestNportFilingId = served.Id,
            }
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        secClient
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValidNportSubmission);

        var result = await manager.Run();

        result.Total.Should().Be(1);
        result.Processed.Should().Be(1);
        await secClient
            .DidNotReceive()
            .GetDocumentContentForReplay(
                older.AccessionNumber,
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            );
        var versions = await dbContext
            .Set<NportFiling>()
            .ToDictionaryAsync(f => f.AccessionNumber, f => f.ParserVersion);
        versions[served.AccessionNumber].Should().Be(NportFiling.CurrentParserVersion);
        versions[older.AccessionNumber].Should().Be(NportFiling.WholeHistoryParserVersion);
    }

    // ── Helpers ──

    private static void AnswerWith(ISecEdgarClient secClient, string content) =>
        secClient
            .GetDocumentContentForReplay(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(content);

    private static List<string> Requested(ISecEdgarClient secClient) =>
        secClient
            .ReceivedCalls()
            .Where(call =>
                call.GetMethodInfo().Name == nameof(ISecEdgarClient.GetDocumentContentForReplay)
            )
            .Select(call => (string)call.GetArguments()[0])
            .ToList();

    private static IReadOnlySet<string> SeriesSet(params string[] seriesIds) =>
        new HashSet<string>(seriesIds, StringComparer.OrdinalIgnoreCase);

    private static (
        NportFilingReprocessManager manager,
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        ISecEdgarClient secClient
    ) CreateManagerWithDeps()
    {
        var dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new ErrorsModuleConfiguration()
        );

        var repo = new NportFilingRepository(dbContext);
        EquityIssuerRepository commonStockRepo = new EquityIssuerRepository(dbContext);
        var secClient = Substitute.For<ISecEdgarClient>();

        // The error reporter is only reached when a submission fails to parse; the valid-XML paths
        // here never invoke it, so a scope factory carrying just the error manager is enough.
        var errorManager = new ErrorManager(new ErrorRepository(dbContext));
        var scopeFactory = ServiceScopeSubstitute.Create((typeof(ErrorManager), errorManager));
        var errorReporter = new ErrorReporter(
            scopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );

        var manager = new NportFilingReprocessManager(
            repo,
            commonStockRepo,
            secClient,
            dbContext,
            errorReporter,
            Substitute.For<ILogger<NportFilingReprocessManager>>()
        )
        {
            RequestInterval = TimeSpan.Zero,
        };

        return (manager, dbContext, secClient);
    }

    private static EquityIssuer SeedStock(Equibles.Data.EquiblesFinancialDbContext dbContext)
    {
        var stock = new EquityIssuer
        {
            Id = Guid.NewGuid(),
            Name = "Big Tech Index ETF",
            Cik = "0001771146",
        };
        dbContext.Add(stock);
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        return stock;
    }

    private static NportFiling SeedFiling(
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        EquityIssuer stock,
        int parserVersion,
        string accessionNumber = "0001104659-26-000099",
        DateOnly? filed = null,
        int attempts = 0
    )
    {
        var filing = new NportFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            AccessionNumber = accessionNumber,
            ReprocessAttempts = attempts,
            FilingDate = filed ?? new DateOnly(2026, 3, 30),
            ReportPeriodDate = new DateOnly(2026, 2, 28),
            ReportPeriodEnd = new DateOnly(2026, 2, 28),
            ParserVersion = parserVersion,
        };
        dbContext.Add(filing);
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        return filing;
    }

    // A sweep-discovered filing: no tracked stock, identified by its registrant CIK. Its schedule
    // is the one the tracked-CUSIP narrowing applies to.
    private static NportFiling SeedSweepFiling(
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        int parserVersion,
        int? reportedHoldingCount = null
    )
    {
        var filing = new NportFiling
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = null,
            RegistrantCik = "0001100663",
            SeriesId = "S000087771",
            AccessionNumber = "0001104659-26-000099",
            FilingDate = new DateOnly(2026, 3, 30),
            ReportPeriodDate = new DateOnly(2026, 2, 28),
            ReportPeriodEnd = new DateOnly(2026, 2, 28),
            ParserVersion = parserVersion,
            ReportedHoldingCount = reportedHoldingCount,
        };
        dbContext.Add(filing);
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
        return filing;
    }

    private static void SeedHolding(
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        NportFiling filing,
        string name,
        string cusip
    )
    {
        dbContext.Add(
            new NportHolding
            {
                Id = Guid.NewGuid(),
                NportFilingId = filing.Id,
                Name = name,
                Cusip = cusip,
            }
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
    }

    // A trimmed NPORT-P submission with two holdings, laid out as real EDGAR filings are —
    // <invstOrSecs> is a child of <formData>, a sibling of <fundInfo>.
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

    // Linde stated by ISIN alone (masked and left out), Amcor's ISIN (listed only abroad), and a
    // real untracked CUSIP beside Linde's ISIN.
    private const string IsinOnlySubmission = """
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
              <netAssets>100.00</netAssets>
            </fundInfo>
            <invstOrSecs>
              <invstOrSec>
                <name>Linde Masked</name>
                <cusip>000000000</cusip>
                <identifiers><isin value="IE000S9YS762"/></identifiers>
                <balance>1</balance>
                <units>NS</units>
                <valUSD>1</valUSD>
                <assetCat>EC</assetCat>
              </invstOrSec>
              <invstOrSec>
                <name>Linde Empty</name>
                <identifiers><isin value="IE000S9YS762"/></identifiers>
                <balance>2</balance>
                <units>NS</units>
                <valUSD>2</valUSD>
                <assetCat>EC</assetCat>
              </invstOrSec>
              <invstOrSec>
                <name>Amcor</name>
                <cusip>000000000</cusip>
                <identifiers><isin value="JE00BV7DQ550"/></identifiers>
                <balance>3</balance>
                <units>NS</units>
                <valUSD>3</valUSD>
                <assetCat>EC</assetCat>
              </invstOrSec>
              <invstOrSec>
                <name>Untracked Cusip</name>
                <cusip>123456789</cusip>
                <identifiers><isin value="IE000S9YS762"/></identifiers>
                <balance>4</balance>
                <units>NS</units>
                <valUSD>4</valUSD>
                <assetCat>EC</assetCat>
              </invstOrSec>
            </invstOrSecs>
          </formData>
        </edgarSubmission>
        </XML>
        </TEXT>
        </DOCUMENT>
        </SEC-DOCUMENT>
        """;

    // A valid NPORT-P submission that reports no portfolio investments (e.g. a final filing).
    private const string EmptyHoldingsSubmission = """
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
              <repPdEnd>2026-08-31</repPdEnd>
              <repPdDate>2026-02-28</repPdDate>
            </genInfo>
            <fundInfo>
              <netAssets>0.00</netAssets>
            </fundInfo>
            <invstOrSecs/>
          </formData>
        </edgarSubmission>
        </XML>
        </TEXT>
        </DOCUMENT>
        </SEC-DOCUMENT>
        """;
}
