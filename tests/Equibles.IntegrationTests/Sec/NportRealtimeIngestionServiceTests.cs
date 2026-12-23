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
using Equibles.Sec.HostedService.Helpers;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The daily-index NPORT-P sweep: it must surface fund-family trusts that are not tracked stocks
/// (the held-by-funds coverage gap), keep only their positions in stocks we track, leave tracked-
/// stock registrants to the issuer-feed crawler, and never re-download a filing it has already
/// handled.
/// </summary>
public class NportRealtimeIngestionServiceTests
{
    private const string AppleCusip = "037833100";
    private const string BondCusip = "912828YK0";

    [Fact]
    public async Task IngestRecentFilings_TrustHoldingTrackedStock_StoresFilteredToTrackedHoldings()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml(
                "VANGUARD INDEX FUNDS",
                "S000002277",
                (AppleCusip, "APPLE INC", 170_000_000m),
                (BondCusip, "US TREASURY NOTE", 5_000_000m)
            )
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(1);

        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored.EquityIssuerId.Should().BeNull();
        stored.RegistrantCik.Should().Be("36405");
        stored.RegistrantName.Should().Be("VANGUARD INDEX FUNDS");
        // The bond is dropped; only the tracked-stock position is kept.
        stored.Holdings.Should().ContainSingle().Which.Cusip.Should().Be(AppleCusip);
        stored.ReportedHoldingCount.Should().Be(2, "the pre-filter filing count stays visible");
    }

    [Fact]
    public async Task IngestRecentFilings_RegistrantIsTrackedStock_SkipsWithoutDownloading()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);
        // A standalone ETF trust we track — its CIK appears padded in CommonStock, unpadded in the
        // daily index; normalisation must still match so the issuer feed keeps ownership.
        SeedStock(dbContext, "SPY", cik: "0000884394", cusip: "78462F103");

        var entry = Entry("0000884394-26-000005", cik: "884394");
        StubDailyIndex(secClient, entry);

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(0);
        (await dbContext.Set<NportFiling>().AnyAsync()).Should().BeFalse();
        // The submission is never downloaded — the registrant is recognised as a tracked stock first.
        await secClient
            .DidNotReceive()
            .GetDocumentContent(entry.AccessionNumber, Arg.Any<string>());
        (
            await dbContext
                .Set<ProcessedNportFiling>()
                .AnyAsync(p => p.AccessionNumber == entry.AccessionNumber)
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task IngestRecentFilings_TrustHoldingNothingTracked_RecordsSkipDoesNotStore()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000999999-26-000007", cik: "999999");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml("SOME BOND TRUST", "S000099999", (BondCusip, "US TREASURY NOTE", 9_000_000m))
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(0);
        (await dbContext.Set<NportFiling>().AnyAsync()).Should().BeFalse();
        (
            await dbContext
                .Set<ProcessedNportFiling>()
                .AnyAsync(p => p.AccessionNumber == entry.AccessionNumber)
        )
            .Should()
            .BeTrue();
    }

    [Fact]
    public async Task IngestRecentFilings_AlreadyHandled_NotReDownloadedOnNextCycle()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var stored = Entry("0000036405-26-000001", cik: "36405");
        var skipped = Entry("0000999999-26-000007", cik: "999999");
        StubDailyIndex(secClient, stored, skipped);
        StubContent(
            secClient,
            stored,
            NportXml("VANGUARD INDEX FUNDS", "S000002277", (AppleCusip, "APPLE INC", 1m))
        );
        StubContent(
            secClient,
            skipped,
            NportXml("SOME BOND TRUST", "S000099999", (BondCusip, "US TREASURY NOTE", 1m))
        );

        await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            1,
            100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );
        dbContext.ChangeTracker.Clear();
        var second = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            1,
            100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        second.Stored.Should().Be(0);
        // Each submission was fetched exactly once across both cycles — the dedup ledger holds.
        await secClient.Received(1).GetDocumentContent(stored.AccessionNumber, Arg.Any<string>());
        await secClient.Received(1).GetDocumentContent(skipped.AccessionNumber, Arg.Any<string>());
    }

    // An HttpClient timeout on one submission is a transient miss, not a shutdown: the sweep goes on.
    [Fact]
    public async Task IngestRecentFilings_OneSubmissionTimesOut_SweepStoresTheRest()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);
        var slow = Entry("0000111111-26-000001", cik: "111111");
        var fine = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, slow, fine);
        secClient
            .GetDocumentContent(slow.AccessionNumber, slow.Cik)
            .Returns<Task<string>>(_ => throw new TaskCanceledException("The request timed out."));
        StubContent(
            secClient,
            fine,
            NportXml("VANGUARD INDEX FUNDS", "S000002277", (AppleCusip, "APPLE INC", 1m))
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            1,
            100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(1);
    }

    [Fact]
    public async Task IngestRecentFilings_TrackedStockWithNullSecondaryCiks_StillIngests()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        // Almost every production CommonStock row has a NULL SecondaryCiks column (it predates the
        // column), and the LoadTrackedCiks projection reads the column directly, bypassing the
        // entity getter that coalesces null to []. Iterating it without a null guard threw and
        // aborted the entire sweep cycle, so a tracked stock with no secondary CIKs must not stop
        // ingestion. The other seeds in this file default SecondaryCiks to [], which is why this
        // case slipped through.
        dbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "AAPL",
                Name: "AAPL",
                Cik: "0000320193",
                Cusip: AppleCusip,
                SecondaryCiks: null
            )
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml("VANGUARD INDEX FUNDS", "S000002277", (AppleCusip, "APPLE INC", 170_000_000m))
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(1);
        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored.Holdings.Should().ContainSingle().Which.Cusip.Should().Be(AppleCusip);
    }

    [Fact]
    public async Task IngestRecentFilings_FullFidelitySeries_StoresTheWholeSchedule()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml(
                "VANGUARD INDEX FUNDS",
                "S000030003",
                (AppleCusip, "APPLE INC", 170_000_000m),
                (BondCusip, "US TREASURY NOTE", 5_000_000m),
                // A foreign-domiciled issuer whose CUSIP the filer masks — the row a narrowed
                // schedule can never recover, and the reason the opt-in exists.
                ("000000000", "LINDE PLC", 2_600_000m)
            )
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            SeriesSet("S000030003"),
            CancellationToken.None
        );

        result.Stored.Should().Be(1);
        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored.Holdings.Should().HaveCount(3);
        stored
            .Holdings.Should()
            .HaveCount(
                stored.ReportedHoldingCount.Value,
                "a whole schedule matches the count the filing reported — the signal reprocess re-enrolls on"
            );
    }

    [Fact]
    public async Task IngestRecentFilings_FullFidelitySeriesHoldingNothingTracked_StillStores()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000002", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml("VANGUARD INDEX FUNDS", "S000030003", (BondCusip, "US TREASURY NOTE", 1m))
        );

        // Without the opt-in this filing is skip-recorded (it holds nothing we track and the series
        // is unknown); with it the series' report must land so its latest period keeps advancing.
        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            SeriesSet("S000030003"),
            CancellationToken.None
        );

        result.Stored.Should().Be(1);
        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored.Holdings.Should().ContainSingle().Which.Cusip.Should().Be(BondCusip);
    }

    [Fact]
    public async Task IngestRecentFilings_SeriesNotOptedIn_StillNarrows()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000003", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXml(
                "VANGUARD INDEX FUNDS",
                "S000002277",
                (AppleCusip, "APPLE INC", 1m),
                (BondCusip, "US TREASURY NOTE", 1m)
            )
        );

        // An opt-in elsewhere must not widen every other series the sweep meets.
        await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            SeriesSet("S000030003"),
            CancellationToken.None
        );

        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored.Holdings.Should().ContainSingle().Which.Cusip.Should().Be(AppleCusip);
        stored.ReportedHoldingCount.Should().Be(2);
    }

    // A filer with no CUSIP for a foreign-domiciled US listing states only its ISIN, masked as
    // zeros or left out. Those lines are kept; an ISIN of a security listed only abroad, or a real
    // CUSIP we do not track beside a tracked ISIN, is not.
    [Fact]
    public async Task IngestRecentFilings_IsinOnlyLinesOfAUsListedSecurity_AreKept()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);
        SeedStock(dbContext, "LIN", cik: "0001707925", cusip: LinCusip, isin: LinIsin);
        dbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "1AMCR",
                Name: "Amcor",
                Isin: AmcrIsin,
                MarketCountryCode: "IT",
                MarketIdentifierCode: "XMIL"
            )
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            NportXmlWithIsins(
                "VANGUARD INDEX FUNDS",
                "S000002277",
                ("000000000", LinIsin, "LINDE MASKED", 1m),
                (null, LinIsin, "LINDE EMPTY", 2m),
                ("000000000", AmcrIsin, "AMCOR", 3m),
                ("123456789", LinIsin, "UNTRACKED CUSIP", 4m),
                (BondCusip, null, "US TREASURY NOTE", 5m)
            )
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(1);
        var stored = await dbContext.Set<NportFiling>().Include(f => f.Holdings).SingleAsync();
        stored
            .Holdings.Select(h => h.Name)
            .Should()
            .BeEquivalentTo(["LINDE MASKED", "LINDE EMPTY"]);
    }

    // A contract states no identifier of its own to match, so the narrowing dropped every one.
    [Fact]
    public async Task IngestRecentFilings_DerivativesBesideATrackedStock_AreKept()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            WithSwap(
                NportXml(
                    "VANGUARD INDEX FUNDS",
                    "S000002277",
                    (AppleCusip, "APPLE INC", 1m),
                    (BondCusip, "US TREASURY NOTE", 2m)
                )
            )
        );

        await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        var stored = await dbContext
            .Set<NportFiling>()
            .Include(f => f.Holdings)
                .ThenInclude(h => h.Derivatives)
            .SingleAsync();
        stored.Holdings.Should().HaveCount(2, "the bond is still dropped");
        stored.ReportedHoldingCount.Should().Be(3, "a narrowed report still says it is partial");
        var swap = stored.Holdings.Single(h => h.Derivatives.Count > 0);
        swap.Cusip.Should().BeNull("a swap on a stock is not a position in it");
        swap.Derivatives.Single().ReferenceCusip.Should().Be(AppleCusip);
        swap.Derivatives.Single().NotionalAmount.Should().Be(900m);
    }

    [Fact]
    public async Task IngestRecentFilings_DerivativesAlone_DoNotAdmitAnUnseenSeries()
    {
        var (service, dbContext, secClient) = CreateServiceWithDeps();
        SeedStock(dbContext, "AAPL", cik: "0000320193", cusip: AppleCusip);

        var entry = Entry("0000036405-26-000001", cik: "36405");
        StubDailyIndex(secClient, entry);
        StubContent(
            secClient,
            entry,
            WithSwap(NportXml("BOND TRUST", "S000002278", (BondCusip, "US TREASURY NOTE", 2m)))
        );

        var result = await service.IngestRecentFilings(
            new DateOnly(2026, 3, 1),
            lookbackDays: 1,
            maxFetchesPerCycle: 100,
            NportFullFidelitySeries.None,
            CancellationToken.None
        );

        result.Stored.Should().Be(0);
        (await dbContext.Set<ProcessedNportFiling>().CountAsync()).Should().Be(1);
    }

    // ── Helpers ──

    private static string WithSwap(string submission) =>
        submission.Replace(
            "</invstOrSecs>",
            $"""
            <invstOrSec><name>N/A</name><cusip>N/A</cusip><valUSD>3</valUSD><assetCat>DE</assetCat><derivativeInfo>
              <swapDeriv derivCat="SWP">
                <counterparties><counterpartyName>First Bank</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                <descRefInstrmnt><otherRefInst><issuerName>APPLE INC</issuerName><issueTitle>APPLE INC COM</issueTitle><identifiers><cusip value="{AppleCusip}"/></identifiers></otherRefInst></descRefInstrmnt>
                <notionalAmt>900</notionalAmt><curCd>USD</curCd><unrealizedAppr>3</unrealizedAppr>
              </swapDeriv>
            </derivativeInfo></invstOrSec></invstOrSecs>
            """
        );

    private const string LinCusip = "G54950103";
    private const string LinIsin = "IE000S9YS762";
    private const string AmcrIsin = "JE00BV7DQ550";

    private static IReadOnlySet<string> SeriesSet(params string[] seriesIds) =>
        new HashSet<string>(seriesIds, StringComparer.OrdinalIgnoreCase);

    private static (
        NportRealtimeIngestionService service,
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        ISecEdgarClient secClient
    ) CreateServiceWithDeps()
    {
        var dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new ErrorsModuleConfiguration()
        );

        var secClient = Substitute.For<ISecEdgarClient>();
        var errorManager = new ErrorManager(new ErrorRepository(dbContext));
        var scopeFactory = ServiceScopeSubstitute.Create((typeof(ErrorManager), errorManager));
        var errorReporter = new ErrorReporter(
            scopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );

        var service = new NportRealtimeIngestionService(
            secClient,
            new EquityIssuerRepository(dbContext),
            new NportFilingRepository(dbContext),
            new ProcessedNportFilingRepository(dbContext),
            dbContext,
            errorReporter,
            Substitute.For<ILogger<NportRealtimeIngestionService>>()
        );

        return (service, dbContext, secClient);
    }

    private static void SeedStock(
        Equibles.Data.EquiblesFinancialDbContext dbContext,
        string ticker,
        string cik,
        string cusip,
        string isin = null
    )
    {
        dbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: ticker,
                Name: ticker,
                Cik: cik,
                Cusip: cusip,
                Isin: isin
            )
        );
        dbContext.SaveChanges();
        dbContext.ChangeTracker.Clear();
    }

    private static EdgarDailyIndexEntry Entry(string accession, string cik) =>
        new()
        {
            FormType = "NPORT-P",
            CompanyName = "FUND",
            Cik = cik,
            DateFiled = new DateOnly(2026, 3, 1),
            AccessionNumber = accession,
        };

    private static void StubDailyIndex(
        ISecEdgarClient secClient,
        params EdgarDailyIndexEntry[] entries
    ) =>
        secClient
            .GetDailyIndexForForms(
                Arg.Any<DateOnly>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(entries.ToList());

    private static void StubContent(
        ISecEdgarClient secClient,
        EdgarDailyIndexEntry entry,
        string content
    ) => secClient.GetDocumentContent(entry.AccessionNumber, entry.Cik).Returns(content);

    private static string NportXml(
        string regName,
        string seriesId,
        params (string cusip, string name, decimal valueUsd)[] holdings
    ) =>
        NportXmlWithIsins(
            regName,
            seriesId,
            holdings.Select(h => (h.cusip, (string)null, h.name, h.valueUsd)).ToArray()
        );

    // A null CUSIP leaves the element out; a null ISIN leaves the identifiers out.
    private static string NportXmlWithIsins(
        string regName,
        string seriesId,
        params (string cusip, string isin, string name, decimal valueUsd)[] holdings
    )
    {
        var rows = string.Join(
            "\n",
            holdings.Select(h =>
                $"""
                      <invstOrSec>
                        <name>{h.name}</name>
                        {(h.cusip == null ? "" : $"<cusip>{h.cusip}</cusip>")}
                        {(
                        h.isin == null
                            ? ""
                            : $"<identifiers><isin value=\"{h.isin}\"/></identifiers>"
                    )}
                        <balance>1.00</balance>
                        <units>NS</units>
                        <curCd>USD</curCd>
                        <valUSD>{h.valueUsd}</valUSD>
                        <pctVal>1.00</pctVal>
                        <payoffProfile>Long</payoffProfile>
                        <assetCat>EC</assetCat>
                        <issuerCat>CORP</issuerCat>
                        <invCountry>US</invCountry>
                      </invstOrSec>
                    """
            )
        );

        return $"""
            <SEC-DOCUMENT>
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
                  <regName>{regName}</regName>
                  <seriesName>{regName} Fund</seriesName>
                  <seriesId>{seriesId}</seriesId>
                  <repPdEnd>2026-08-31</repPdEnd>
                  <repPdDate>2026-02-28</repPdDate>
                  <isFinalFiling>N</isFinalFiling>
                </genInfo>
                <fundInfo>
                  <totAssets>1000</totAssets>
                  <totLiabs>0</totLiabs>
                  <netAssets>1000</netAssets>
                </fundInfo>
                <invstOrSecs>
            {rows}
                </invstOrSecs>
              </formData>
            </edgarSubmission>
            </XML>
            </TEXT>
            </DOCUMENT>
            </SEC-DOCUMENT>
            """;
    }
}
