using System.IO.Compression;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.IntegrationTests.Worker;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins the withdrawal of claims an earlier user of a symbol left on a fund's issuer, on recorded
/// SEC settlement dates: a fund listed under a symbol after another company gave it up, funds that
/// only changed number, and issuers whose earlier security used the symbol themselves.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedSymbolClaimServiceTests : IAsyncLifetime
{
    private const string Investment = "investment";
    private static readonly DateOnly OpenEnded = new(2026, 11, 30);

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private readonly HoldingsRealtimeReplaySignal _signal = new();
    private readonly InstitutionalHolder _holder = new()
    {
        Cik = "0001960144",
        Name = "Sample Capital",
    };
    private int _filings;
    private int _issuers;

    public ReusedSymbolClaimServiceTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        await Save(_holder);
    }

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Reconcile_CompanyUsedTheSymbolFirst_WithdrawsItsClaimAndPositionsOnly()
    {
        var pinc = await SeedPinc();
        var quarter = new DateOnly(2025, 9, 30);
        var shared = NextAccession();
        var premier = await SeedHolding(pinc, "PINC", "74051N102", quarter, accession: shared);
        var lowerCase = await SeedHolding(
            pinc,
            "PINC",
            "74051n102",
            quarter.AddMonths(-3),
            FilingType.Schedule13G
        );
        var unlabelled = await SeedHolding(pinc, null, "74051N102", quarter.AddMonths(-6));
        var otherFund = await SeedHolding(pinc, "OTHR", "69344A107", quarter, accession: shared);
        var own = await SeedHolding(pinc, "PINC", "69344A719", new DateOnly(2026, 6, 30));
        await SeedRollups();

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Should().Be(new ReusedSymbolClaimService.Result(1, 1, 3, 0, 0));
        RecoveryWasRequested().Should().BeFalse();
        (await Cusips("PINC")).Should().Equal("69344A719");
        await using var read = FreshContext();
        (await read.Set<InstitutionalHolding>().Select(holding => holding.Id).ToListAsync())
            .Should()
            .BeEquivalentTo([otherFund.Id, own.Id]);
        var filings = await read.Set<InstitutionalFiling>()
            .ToDictionaryAsync(filing => filing.AccessionNumber);
        filings.Keys.Should().BeEquivalentTo([shared, own.AccessionNumber]);
        filings[shared].PositionCount.Should().Be(1);
        filings[shared].TotalValue.Should().Be(otherFund.Value);
        filings[shared].DeclaredPositionCount.Should().Be(9);
        filings.Should().NotContainKeys(lowerCase.AccessionNumber, unlabelled.AccessionNumber);
        (await read.Set<AumQuarterlySnapshot>().SingleAsync(row => row.ReportDate == quarter))
            .DirtyAt.Should()
            .NotBeNull();
        premier.AccessionNumber.Should().Be(shared);
    }

    [Fact]
    public async Task Reconcile_SecondPass_FindsNothing()
    {
        var pinc = await SeedPinc();
        await SeedHolding(pinc, "PINC", "74051N102", new DateOnly(2025, 9, 30));
        await CreateService().Reconcile(CancellationToken.None);

        var second = await CreateService().Reconcile(CancellationToken.None);

        second.Should().Be(new ReusedSymbolClaimService.Result(0, 0, 0, 0, 0));
    }

    [Fact]
    public async Task Reconcile_EarlierCompanyChangedItsNumber_WithdrawsBothNumbers()
    {
        // Eagle Bulk's two successive numbers share an issuer number with each other alone.
        var globalX = await SeedIssuer("Global X Funds", Investment, "EGLE", new(2025, 4, 16));
        await SeedClaim(globalX, "EGLE", "Y2187A143", new(2017, 6, 16), new(2020, 9, 15));
        await SeedClaim(globalX, "EGLE", "Y2187A150", new(2020, 9, 16), new(2024, 4, 10));
        await SeedClaim(globalX, "EGLE", "37960A362", new(2025, 4, 17), OpenEnded);
        await SeedHolding(globalX, "EGLE", "Y2187A143", new DateOnly(2019, 12, 31));
        await SeedHolding(globalX, "EGLE", "Y2187A150", new DateOnly(2023, 12, 31));

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Should().Be(new ReusedSymbolClaimService.Result(1, 2, 2, 0, 0));
        (await Cusips("EGLE")).Should().Equal("37960A362");
    }

    [Fact]
    public async Task Reconcile_OneSymbolFails_WithdrawsTheOthers()
    {
        var pinc = await SeedPinc();
        await SeedShld();
        await SeedHolding(pinc, "PINC", "74051N102", new DateOnly(2025, 9, 30));
        var scopes = ScopeFactory();
        var broken = Substitute.For<IServiceScopeFactory>();
        var opened = 0;
        broken
            .CreateScope()
            .Returns(_ =>
                ++opened == 2 ? throw new TimeoutException("lock timeout") : scopes.CreateScope()
            );

        var result = await new ReusedSymbolClaimService(
            broken,
            _signal,
            Substitute.For<ILogger<ReusedSymbolClaimService>>()
        ).Reconcile(CancellationToken.None);

        result.Symbols.Should().Be(1);
        result.Failed.Should().Be(1);
        (await CreateService().Reconcile(CancellationToken.None)).Symbols.Should().Be(1);
    }

    public static TheoryData<string> Kept =>
        [
            "MSOX: a fund that changed number and kept trading",
            "PWV: a new number under another issuer number",
            "FNGU: an earlier note with the issuer's own number",
            "PINC with no stored price",
            "PINC before its price history is complete",
            "PINC with a claim that ends within the grace of the first price",
            "PINC stated on the issuer's own cover page",
            "PINC with no number of its own yet",
            "PINC not a reference listing",
        ];

    [Theory]
    [MemberData(nameof(Kept))]
    public async Task Reconcile_ClaimMayBeTheFundsOwn_KeepsIt(string scenario)
    {
        var (ticker, cusip) = await SeedKept(scenario);

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Should().Be(new ReusedSymbolClaimService.Result(0, 0, 0, 0, 0));
        (await Cusips(ticker)).Should().Contain(cusip);
        await using var read = FreshContext();
        (await read.Set<InstitutionalHolding>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reconcile_OperatingCompanysFormerSymbol_StaysInDoubt()
    {
        // Q32 Bio traded as FIXX itself, before the first cover page the store holds.
        var q32 = await SeedIssuer("Q32 Bio Inc.", "operating", "FIXX", new(2026, 8, 19));
        await SeedClaim(q32, "FIXX", "438083107", new(2018, 3, 29), new(2024, 3, 27));
        await SeedClaim(q32, "FIXX", "88340G801", new(2026, 8, 20), OpenEnded);
        await SeedHolding(q32, "FIXX", "438083107", new DateOnly(2022, 12, 31));

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Should().Be(new ReusedSymbolClaimService.Result(0, 0, 0, 0, InDoubt: 1));
        (await Cusips("FIXX")).Should().HaveCount(2);
    }

    [Fact]
    public async Task Reconcile_InDoubtSet_WarnsOnlyWhenItChanges()
    {
        var q32 = await SeedIssuer("Q32 Bio Inc.", "operating", "FIXX", new(2026, 8, 19));
        await SeedClaim(q32, "FIXX", "438083107", new(2018, 3, 29), new(2024, 3, 27));
        await SeedClaim(q32, "FIXX", "88340G801", new(2026, 8, 20), OpenEnded);
        var logger = Substitute.For<ILogger<ReusedSymbolClaimService>>();
        var service = new ReusedSymbolClaimService(ScopeFactory(), _signal, logger);

        await service.Reconcile(CancellationToken.None);
        await service.Reconcile(CancellationToken.None);
        await SeedClaim(q32, "FIXX", "438083206", new(2017, 6, 16), new(2018, 3, 28));
        await service.Reconcile(CancellationToken.None);

        logger
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0]!)
            .Should()
            .Equal(LogLevel.Warning, LogLevel.Debug, LogLevel.Warning);
    }

    [Fact]
    public async Task Reconcile_RollupCountsAnotherVariantOfTheFiling_LeavesTheRollupAlone()
    {
        // The filing's rows disagree on the amendment flag; its rollup counts the larger variant.
        var pinc = await SeedPinc();
        var quarter = new DateOnly(2025, 9, 30);
        var accession = NextAccession();
        await SeedHolding(pinc, "OTHR", "69344A107", quarter, accession: accession);
        await SeedHolding(pinc, "OTHQ", "69344A206", quarter, accession: accession);
        await SeedRollups();
        await SeedHolding(
            pinc,
            "PINC",
            "74051N102",
            quarter,
            accession: accession,
            isAmendment: true
        );
        await using var before = FreshContext();
        var expected = await before.Set<InstitutionalFiling>().AsNoTracking().SingleAsync();

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Positions.Should().Be(1);
        await using var read = FreshContext();
        var filing = await read.Set<InstitutionalFiling>().SingleAsync();
        filing.PositionCount.Should().Be(2);
        filing.TotalValue.Should().Be(expected.TotalValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reconcile_FilingReportsBothNumbers_ReplayLeavesTheFundsSharesAlone(
        bool earlierNumberFirst
    )
    {
        // Recorded: one 13F reports 31 Sears Holdings shares and 664 of the fund now under SHLD.
        // The merged position keeps the first line's number, so only one order has it removed.
        var globalX = await SeedShld();
        await CreateImporter(globalX)
            .ImportDataSet(
                BothNumbersArchive(earlierNumberFirst),
                new DateOnly(2025, 1, 1),
                CancellationToken.None
            );
        await using (var before = FreshContext())
        {
            var merged = await before.Set<InstitutionalHolding>().SingleAsync();
            merged.Shares.Should().Be(695);
            merged.Cusip.Should().Be(earlierNumberFirst ? "812350106" : "37960A529");
        }

        var result = await CreateService().Reconcile(CancellationToken.None);

        result
            .Should()
            .Be(
                new ReusedSymbolClaimService.Result(1, 1, earlierNumberFirst ? 1 : 0, Replays: 1, 0)
            );
        await using (var queued = FreshContext())
        {
            var failure = await queued.Set<HoldingsImportFailure>().SingleAsync();
            failure.AccessionNumber.Should().Be("ACC-301");
            failure.Cik.Should().Be(_holder.Cik);
            failure.ResolvedAt.Should().BeNull();
            // With nothing of the filing left, it withholds a position until it is read again.
            failure
                .Reason.Should()
                .Be(
                    earlierNumberFirst
                        ? HoldingsImportFailureReason.PendingRecovery
                        : HoldingsImportFailureReason.StoredReplay
                );
        }

        await CreateImporter(globalX)
            .ImportDataSet(
                BothNumbersArchive(earlierNumberFirst),
                new DateOnly(2025, 1, 1),
                CancellationToken.None
            );
        await using var after = FreshContext();
        var own = await after.Set<InstitutionalHolding>().SingleAsync();
        own.Shares.Should().Be(664);
        own.Cusip.Should().Be("37960A529");
        own.ListedTicker.Should().Be("SHLD");
    }

    [Fact]
    public async Task Reconcile_StoppedBeforeItsStepWasRecorded_QueuesTheFilingOnce()
    {
        var globalX = await SeedShld();
        await SeedHolding(globalX, "SHLD", "37960A529", new DateOnly(2025, 3, 31), lines: 2);
        async Task<HoldingsImportFailure> Queued()
        {
            await using var read = FreshContext();
            return await read.Set<HoldingsImportFailure>().AsNoTracking().SingleAsync();
        }
        HoldingsImportFailure queued = null;

        await StoppedStep.RunTwice(
            _fixture,
            token => CreateService().Reconcile(token),
            async () => queued = await Queued()
        );

        // Queuing a filing again restarts its attempt, which moves the row's times.
        (await Queued())
            .Should()
            .BeEquivalentTo(queued);
    }

    [Fact]
    public async Task Reconcile_KeptPositionOfSeveralLines_IsReadAgainWhoeverFiledIt()
    {
        var globalX = await SeedShld();
        var merged = await SeedHolding(
            globalX,
            "SHLD",
            "37960A529",
            new DateOnly(2025, 3, 31),
            lines: 2
        );
        await SeedHolding(globalX, "SHLD", "37960A529", new DateOnly(2025, 9, 30));

        var result = await CreateService().Reconcile(CancellationToken.None);

        result.Should().Be(new ReusedSymbolClaimService.Result(1, 1, 0, Replays: 1, 0));
        RecoveryWasRequested().Should().BeTrue();
        await using var read = FreshContext();
        (await read.Set<InstitutionalHolding>().CountAsync()).Should().Be(2);
        var failure = await read.Set<HoldingsImportFailure>().SingleAsync();
        failure.AccessionNumber.Should().Be(merged.AccessionNumber);
        failure.Reason.Should().Be(HoldingsImportFailureReason.StoredReplay);
    }

    private async Task<(string Ticker, string Cusip)> SeedKept(string scenario)
    {
        var ticker = scenario[..4].TrimEnd(':', ' ');
        EquityIssuer issuer;
        var cusip = "74051N102";
        switch (ticker)
        {
            case "MSOX":
                cusip = "00768Y313";
                issuer = await SeedIssuer(
                    "AdvisorShares Trust",
                    Investment,
                    ticker,
                    new(2022, 8, 24)
                );
                await SeedClaim(issuer, ticker, cusip, new(2022, 8, 26), new(2024, 11, 19));
                await SeedClaim(issuer, ticker, "00768Y289", new(2024, 11, 27), OpenEnded);
                break;
            case "PWV":
                cusip = "73935X708";
                issuer = await SeedIssuer(
                    "Invesco Exchange-Traded Fund Trust",
                    Investment,
                    ticker,
                    new(2005, 3, 3)
                );
                await SeedClaim(issuer, ticker, cusip, new(2017, 6, 16), new(2018, 5, 21));
                await SeedClaim(issuer, ticker, "46137V738", new(2018, 6, 5), OpenEnded);
                break;
            case "FNGU":
                cusip = "063679872";
                // The bank is an operating company; seeded as a fund, so the issuer number alone
                // keeps its earlier note.
                issuer = await SeedIssuer("Bank of Montreal", Investment, ticker, new(2025, 2, 20));
                await SeedClaim(issuer, ticker, cusip, new(2018, 1, 25), new(2022, 10, 31));
                await SeedClaim(issuer, ticker, "063679534", new(2022, 11, 1), new(2025, 3, 3));
                await SeedClaim(issuer, ticker, "063679385", new(2025, 6, 26), OpenEnded);
                break;
            default:
                issuer = await SeedIssuer(
                    "PGIM ETF Trust",
                    Investment,
                    ticker,
                    scenario.Contains("no stored price") ? null : new(2026, 6, 11),
                    reference: !scenario.Contains("not a reference"),
                    backfilled: !scenario.Contains("price history")
                );
                await SeedClaim(
                    issuer,
                    ticker,
                    cusip,
                    new(2017, 6, 26),
                    scenario.Contains("grace") ? new(2026, 5, 12) : new(2025, 11, 26)
                );
                if (!scenario.Contains("no number"))
                    await SeedClaim(issuer, ticker, "69344A719", new(2026, 6, 12), OpenEnded);
                if (scenario.Contains("cover page"))
                    await Save(
                        new EquityIssuerTickerEvidence
                        {
                            EquityIssuerId = issuer.Id,
                            Ticker = "pinc",
                            FiledDate = new DateOnly(2022, 2, 1),
                            SourceDocumentId = Guid.NewGuid(),
                            AccessionNumber = "0001000000-22-000001",
                        }
                    );
                break;
        }
        await SeedHolding(issuer, ticker, cusip, new DateOnly(2018, 3, 31));
        return (ticker, cusip);
    }

    private async Task<EquityIssuer> SeedPinc()
    {
        var pgim = await SeedIssuer("PGIM ETF Trust", Investment, "PINC", new(2026, 6, 11));
        await SeedClaim(pgim, "PINC", "74051N102", new(2017, 6, 26), new(2025, 11, 26));
        await SeedClaim(pgim, "PINC", "69344A719", new(2026, 6, 12), OpenEnded);
        return pgim;
    }

    private async Task<EquityIssuer> SeedShld()
    {
        var globalX = await SeedIssuer("Global X Funds", Investment, "SHLD", new(2023, 9, 14));
        await SeedClaim(globalX, "SHLD", "812350106", new(2017, 6, 15), new(2018, 10, 24));
        await SeedClaim(globalX, "SHLD", "37960A529", new(2023, 9, 20), OpenEnded);
        return globalX;
    }

    private async Task<EquityIssuer> SeedIssuer(
        string name,
        string entityType,
        string ticker,
        DateOnly? firstPrice,
        bool reference = true,
        bool backfilled = true
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: $"PAAA{_issuers}",
            Name: name,
            Cik: $"{++_issuers:D10}",
            EntityType: entityType,
            SecondaryTickers: [ticker],
            ReferenceTickers: reference ? [ticker] : [],
            PriceHistoryBackfilledTickers: backfilled ? [ticker] : []
        );
        await Save(issuer);
        if (firstPrice is { } date)
        {
            var listing = issuer
                .Securities.SelectMany(security => security.Listings)
                .Single(listing => listing.Ticker == ticker);
            foreach (var day in new[] { date.AddDays(1), date })
                await Save(
                    new EquityDailyStockPrice
                    {
                        EquityListingId = listing.Id,
                        SourceTicker = ticker,
                        Date = day,
                        Open = 25,
                        High = 25,
                        Low = 25,
                        Close = 25,
                        AdjustedClose = 25,
                        Volume = 1_000,
                    }
                );
        }
        return issuer;
    }

    private Task SeedClaim(
        EquityIssuer issuer,
        string ticker,
        string cusip,
        DateOnly first,
        DateOnly last
    ) =>
        Save(
            new EquityListingCusipEvidence
            {
                EquityIssuerId = issuer.Id,
                ListedTicker = ticker,
                Cusip = cusip,
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );

    private string NextAccession() => $"0001960144-26-{++_filings:D6}";

    private async Task<InstitutionalHolding> SeedHolding(
        EquityIssuer issuer,
        string ticker,
        string cusip,
        DateOnly reportDate,
        FilingType filingType = FilingType.Form13F,
        int lines = 1,
        string accession = null,
        bool isAmendment = false
    )
    {
        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = _holder.Id,
            EquityIssuerId = issuer.Id,
            FilingDate = reportDate.AddDays(40),
            ReportDate = reportDate,
            Shares = 100,
            Value = 2_500 + ++_filings,
            ShareType = ShareType.Shares,
            FilingType = filingType,
            IsAmendment = isAmendment,
            Cusip = cusip,
            ListedTicker = ticker,
            AccessionNumber = accession ?? NextAccession(),
        };
        for (var line = 0; line < lines; line++)
            holding.ManagerEntries.Add(new HoldingManagerEntry { Shares = 100 / lines });
        await Save(holding);
        return holding;
    }

    // Each seeded filing's rollup, as the importer derives it.
    private async Task SeedRollups()
    {
        await using var context = FreshContext();
        var holdings = await context.Set<InstitutionalHolding>().ToListAsync();
        context
            .Set<InstitutionalFiling>()
            .AddRange(
                holdings
                    .GroupBy(holding => holding.AccessionNumber)
                    .Select(filing => new InstitutionalFiling
                    {
                        AccessionNumber = filing.Key,
                        InstitutionalHolderId = _holder.Id,
                        FilingDate = filing.First().FilingDate,
                        ReportDate = filing.First().ReportDate,
                        FilingType = filing.First().FilingType,
                        PositionCount = filing.Count(),
                        TotalValue = filing.Sum(holding => holding.Value),
                        DeclaredPositionCount = 9,
                    })
            );
        await context.SaveChangesAsync();
    }

    private async Task<List<string>> Cusips(string ticker)
    {
        await using var read = FreshContext();
        return await read.Set<EquityListingCusipEvidence>()
            .Where(claim => claim.ListedTicker == ticker)
            .OrderBy(claim => claim.Cusip)
            .Select(claim => claim.Cusip)
            .ToListAsync();
    }

    private async Task Save<T>(T entity)
        where T : class
    {
        await using var context = _fixture.CreateDbContext();
        context.Add(entity);
        await context.SaveChangesAsync();
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var context = _fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private IServiceScopeFactory ScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var context = FreshContext();
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(context);
                provider
                    .GetService(typeof(EquityIssuerRepository))
                    .Returns(new EquityIssuerRepository(context));
                provider
                    .GetService(typeof(InstitutionalHolderRepository))
                    .Returns(new InstitutionalHolderRepository(context));
                provider
                    .GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(context));
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }

    private bool RecoveryWasRequested() =>
        _signal.WaitForRecoveryAsync(CancellationToken.None).IsCompletedSuccessfully;

    private ReusedSymbolClaimService CreateService() =>
        new(ScopeFactory(), _signal, Substitute.For<ILogger<ReusedSymbolClaimService>>());

    private HoldingsImportService CreateImporter(EquityIssuer issuer)
    {
        var prices = Substitute.For<IStockPriceProvider>();
        prices
            .GetClosingPrices(
                Arg.Any<IEnumerable<(Guid, string, DateOnly)>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(
                    new Dictionary<(Guid, string, DateOnly), decimal>
                    {
                        [(issuer.Id, "SHLD", new DateOnly(2025, 3, 31))] = 50m,
                    }
                )
            );
        return new HoldingsImportService(
            ScopeFactory(),
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            prices,
            Substitute.For<MassTransit.IBus>()
        );
    }

    private static ZipArchive BothNumbersArchive(bool earlierNumberFirst)
    {
        const string earlier = "ACC-301\t812350106\t31\tSH\t\tSOLE\t31\t0\t0\tCOM\t\n";
        const string own = "ACC-301\t37960A529\t664\tSH\t\tSOLE\t664\t0\t0\tDEFENSE TECH ETF\t\n";
        (string Name, string Body)[] entries =
        [
            (
                "SUBMISSION.tsv",
                "SUBMISSIONTYPE\tACCESSION_NUMBER\tFILING_DATE\tPERIODOFREPORT\tCIK\n"
                    + "13F-HR\tACC-301\t2025-05-08\t2025-03-31\t0001960144\n"
            ),
            (
                "COVERPAGE.tsv",
                "ACCESSION_NUMBER\tISAMENDMENT\tFILINGMANAGER_NAME\tFILINGMANAGER_CITY\tFILINGMANAGER_STATEORCOUNTRY\tFORM13FFILENUMBER\tCRDNUMBER\n"
                    + "ACC-301\tN\tSample Capital\tOmaha\tNE\t028-12345\t12345\n"
            ),
            (
                "INFOTABLE.tsv",
                "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMT\tSSHPRNAMTTYPE\tPUTCALL\tINVESTMENTDISCRETION\tVOTING_AUTH_SOLE\tVOTING_AUTH_SHARED\tVOTING_AUTH_NONE\tTITLEOFCLASS\tOTHERMANAGER\n"
                    + (earlierNumberFirst ? earlier + own : own + earlier)
            ),
        ];
        var buffer = new MemoryStream();
        using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, body) in entries)
            {
                using var stream = writer.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(body));
            }
        }
        buffer.Position = 0;
        return new ZipArchive(buffer, ZipArchiveMode.Read);
    }
}
