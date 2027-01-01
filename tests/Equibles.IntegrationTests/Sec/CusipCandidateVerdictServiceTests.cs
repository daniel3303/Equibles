using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// An issuer whose main number follows one no record holds, with every stored piece of evidence that
/// proves it. Each test takes one away or lets time pass.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipCandidateVerdictServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Main = "000009100";
    private const string Old = "000001100";
    private const string Cik = "0001000001";
    private static readonly DateOnly Last = new(2022, 10, 3);
    private static readonly DateOnly Before = new(2022, 9, 30);
    private static readonly DateOnly After = new(2022, 12, 31);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly Clock _clock = new();
    private ServiceProvider _services;
    private Guid _issuerId;
    private Guid _candidateId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        Answer(Filing("8-K", new(2022, 5, 1), "2.02"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => fixture.CreateDbContext());
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityIssuerTickerEvidenceRepository>();
        services.AddScoped<FailToDeliverCusipSpanRepository>();
        services.AddScoped<IssuerSecurityRegistrationRepository>();
        services.AddScoped<BeneficialOwnershipFilingDetailRepository>();
        services.AddScoped<InstitutionalHoldingRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<StockSplitRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<CusipHandoverVerdictRepository>();
        services.AddScoped<CusipHandoverCandidateRepository>();
        services.AddScoped<CusipCandidateVerdictRepository>();
        services.AddScoped<CusipHolderContinuityRepository>();
        services.AddScoped<CusipSubjectReadRepository>();
        services.AddScoped<CusipSubjectFilingRepository>();
        services.AddScoped<RegistrantFilingListReadRepository>();
        services.AddScoped<WorkerCycleRepository>();
        services.AddScoped<LateCusipSeriesRepository>();
        services.AddScoped<LateCusipQuarterRepository>();
        services.AddScoped<CusipOneForOneShadowRepository>();
        services.AddScoped<CusipReorgExchangeEvidenceRepository>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipOneForOneShadowService>();
        services.AddScoped<CusipCandidateReader>();
        services.AddScoped<CusipCandidateVerdictService>();
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<CusipHandoverVerdictService>();
        services.AddScoped<CusipHandoverConversionService>();
        services.AddSingleton<CusipHandoverFilingLists>();
        services.AddSingleton<ErrorReporter>();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_edgar);
        services.AddSingleton(_bus);
        _services = services.BuildServiceProvider();
        await Seed();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Refresh_EveryDocumentAndTheHoldersAgree_StoresAProof()
    {
        await Refresh();

        var verdict = await Verdict();
        (verdict.Verdict, verdict.Reason)
            .Should()
            .Be((CusipHandoverOutcome.Proven, CusipHandoverReason.OwnershipFilings));
        (verdict.NextCusip, verdict.ComparedCusip).Should().Be((Main, Main));
        verdict.HandoverPath.Should().Be("same symbol");
        verdict.SubjectCik.Should().Be("1000001");
        // One accession in both sources is one filing, and the stored copy makes it a read one.
        verdict.OwnWitnesses.Should().Be(2);
        verdict.RestsOnSearchOnly.Should().BeFalse();
        verdict.MainClass.Should().Be("common (12b)");
        verdict.Unread.Should().Be(CusipUnreadEvidence.None);
        verdict.RuleVersion.Should().Be(UnrecordedVerdictRule.Version);

        // The day of the read itself is not over, so its list covers the day before.
        await using var context = fixture.CreateDbContext();
        (await context.Set<RegistrantFilingListRead>().SingleAsync())
            .ReadThrough.Should()
            .Be(DateOnly.FromDateTime(_clock.Now.UtcDateTime).AddDays(-1));
    }

    [Fact]
    public async Task Convert_CandidateIsProven_MovesNothing()
    {
        await Refresh();
        (await Verdict()).Verdict.Should().Be(CusipHandoverOutcome.Proven);

        await Scoped<CusipHandoverConversionService>(service =>
            service.Convert(CancellationToken.None)
        );

        await using var context = fixture.CreateDbContext();
        (await context.Set<CusipHandoverVerdict>().AnyAsync()).Should().BeFalse();
        (await context.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        (await context.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await context.Set<HoldingsCusipRescan>().AnyAsync()).Should().BeFalse();
        (await context.Set<EquitySecurity>().Select(row => row.Cusip).ToListAsync())
            .Should()
            .Equal(Main);
        await _bus.DidNotReceiveWithAnyArgs().Publish<StockCusipChanged>(default, default);
    }

    [Fact]
    public async Task Refresh_NothingNew_NeitherJudgesNorAsksEdgarAgain()
    {
        await Refresh();
        var first = await Verdict();
        _clock.Now += TimeSpan.FromHours(1);

        await Refresh();
        _clock.Now += TimeSpan.FromDays(1);
        await Refresh();

        (await Verdict()).DecidedAt.Should().Be(first.DecidedAt);
        await _edgar.ReceivedWithAnyArgs(1).GetCompanyFilings(default, default, default, default);
    }

    [Fact]
    public async Task Refresh_EdgarFails_IsUndecidedAndTriesAgainOnTheNextPass()
    {
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ThrowsAsyncForAnyArgs(new HttpRequestException("down"));

        await Refresh();

        var verdict = await Verdict();
        verdict.Reason.Should().Be(CusipHandoverReason.BankruptcyUnread);
        verdict.Unread.Should().Be(CusipUnreadEvidence.OwnFilingList);

        Answer(Filing("8-K", new(2022, 9, 1), "1.03,9.01"));
        _clock.Now += TimeSpan.FromHours(1);
        await Refresh();

        verdict = await Verdict();
        verdict.Reason.Should().Be(CusipHandoverReason.Bankruptcy);
        verdict.BankruptcyOn.Should().Be(new DateOnly(2022, 9, 1));
    }

    [Fact]
    public async Task Refresh_SearchNotReadThroughTheLastDay_IsUndecided()
    {
        await Change<CusipSubjectRead>(row => row.ReadThrough = Last.AddDays(-1));

        await Refresh();

        (await Verdict()).Reason.Should().Be(CusipHandoverReason.SubjectUnread);
    }

    [Theory]
    [InlineData(false, CusipHandoverReason.HoldersDoNotContinue)]
    [InlineData(true, CusipHandoverReason.OwnershipFilings)]
    public async Task Refresh_HoldersMovedAQuarterLate_JudgesThePairTheRowReads(
        bool readsMoved,
        CusipHandoverReason reason
    )
    {
        await Change<CusipHolderContinuity>(row =>
        {
            (row.Before, row.After, row.Common, row.SameCount) = (400, 400, 100, 0);
            row.ReadsMoved = readsMoved;
            row.MovedOn = new(2023, 3, 31);
            (row.MovedBefore, row.MovedAfter, row.MovedCommon) = (20, 20, 15);
            (row.MovedSameCount, row.MovedAtRatio) = (10, 0);
        });

        await Refresh();

        (await Verdict()).Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("start")]
    [InlineData("version")]
    public async Task Refresh_FiguresAreNotOfThePresentWindow_WaitsForTheHolders(string stale)
    {
        await Change<CusipHolderContinuity>(row =>
        {
            if (stale == "window")
                row.QuarterAfter = new(2023, 3, 31);
            else if (stale == "start")
                row.ComparedFrom = new(2021, 12, 31);
            else
                row.RuleVersion = HolderContinuity.Version - 1;
        });

        await Refresh();

        var verdict = await Verdict();
        verdict.Reason.Should().Be(CusipHandoverReason.ContinuityUnread);
        verdict.ReasonIfShown.Should().Be(CusipHandoverReason.OwnershipFilings);
        verdict.Unread.Should().Be(CusipUnreadEvidence.Holders);
    }

    // Filers can report the old number long after the change; the next one is then read there as well.
    [Fact]
    public async Task Refresh_NextNumberIsReadAtALateQuarterEnd_KeepsTheVerdict()
    {
        await Refresh();
        var first = await Verdict();
        var late = new DateOnly(2024, 6, 30);

        await using (var context = fixture.CreateDbContext())
        {
            context.AddRange(
                LateFiling(Old, late),
                LateFiling(Main, late),
                new CusipArchiveRead
                {
                    Cusip = Main,
                    ReportDate = late,
                    ReadThrough = new(2024, 8, 31),
                }
            );
            await context.SaveChangesAsync();
        }
        await JudgedAgain();

        await Change<CusipArchiveRead>(row => row.ReadThrough = new(2026, 11, 30));
        await JudgedAgain();

        async Task JudgedAgain()
        {
            _clock.Now += TimeSpan.FromDays(1);
            await Refresh();
            await using (var context = fixture.CreateDbContext())
                (
                    await context
                        .Set<BackfillState>()
                        .SingleAsync(row => row.Name == CusipCandidateVerdictService.StateName)
                )
                    .Floor.Should()
                    .Be(_clock.Now.UtcDateTime, "the pass ran");
            (await Verdict()).Should().BeEquivalentTo(first);
        }
    }

    private static CusipArchiveFiling LateFiling(string cusip, DateOnly quarter) =>
        new()
        {
            Cusip = cusip,
            AccessionNumber = "0000000071-24-000001",
            FilerCik = "71",
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            PositionsRead = true,
            Shares = 100,
        };

    // No 8-K is known, so the share can have been cancelled: holders at one for ten prove it only when
    // a split of this very share states that ratio.
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, StockSplitShareCountEvidence.Confirmed)]
    [InlineData(false, StockSplitShareCountEvidence.Contradicted)]
    public async Task Refresh_SplitOfTheMainListing_ExplainsTheRatioUnlessTheCountsContradictIt(
        bool explains,
        StockSplitShareCountEvidence? evidence
    )
    {
        await HoldAtOneForTen();
        await AddSplit("CO", evidence);

        await Refresh();

        await ShouldBeExplained(explains);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StockSplitShareCountEvidence.Confirmed)]
    public async Task Refresh_SplitOfAnotherListing_ExplainsNothing(
        StockSplitShareCountEvidence? evidence
    )
    {
        await HoldAtOneForTen();
        await AddSplit("CO-B", evidence);

        await Refresh();

        await ShouldBeExplained(false);
    }

    [Fact]
    public async Task Refresh_SplitOfNoKnownListing_ExplainsNothing()
    {
        await HoldAtOneForTen();
        await AddSplit(null, null);

        await Refresh();

        await ShouldBeExplained(false);
    }

    [Fact]
    public async Task Refresh_PairWasWithdrawn_IsNeverProven()
    {
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(
                new CusipHandoverVerdict
                {
                    EquityIssuerId = _issuerId,
                    ListedTicker = "OLD",
                    Cusip = Old,
                    WithdrawalProof = CusipWithdrawalProof.LaterUser,
                }
            );
            await context.SaveChangesAsync();
        }

        await Refresh();

        var verdict = await Verdict();
        (verdict.Verdict, verdict.Reason)
            .Should()
            .Be((CusipHandoverOutcome.Refused, CusipHandoverReason.AnotherSecurity));
    }

    private async Task HoldAtOneForTen()
    {
        Answer(Filing("10-K", new(2022, 5, 1), ""));
        await Change<CusipHolderContinuity>(row =>
            (row.SameCount, row.AtRatio, row.Ratio) = (0, 6, "1/10")
        );
    }

    private async Task AddSplit(string ticker, StockSplitShareCountEvidence? evidence)
    {
        await using var context = fixture.CreateDbContext();
        var listing =
            ticker == null
                ? null
                : UsEquityDirectory.GetOrAddListing(
                    await context.Set<EquityIssuer>().SingleAsync(),
                    ticker
                );
        context.Add(
            new StockSplit
            {
                EquityIssuerId = _issuerId,
                Listing = listing,
                PriceSeriesTicker = ticker,
                EffectiveDate = Last.AddDays(1),
                Numerator = 1,
                Denominator = 10,
                ShareCountEvidence = evidence,
            }
        );
        await context.SaveChangesAsync();
    }

    private async Task ShouldBeExplained(bool explained)
    {
        var verdict = await Verdict();
        verdict.Bar.Should().Be(CusipHolderBar.CancelledShare);
        (verdict.Reason, verdict.RatioExplainedBy)
            .Should()
            .Be(
                explained
                    ? (CusipHandoverReason.OwnershipFilings, CusipRatioExplanation.Split)
                    : (CusipHandoverReason.RatioUnexplained, null)
            );
    }

    private async Task Seed()
    {
        await using var context = fixture.CreateDbContext();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CO",
            Name: "Company",
            Cik: Cik,
            Cusip: Main,
            EntityType: "operating"
        );
        _issuerId = issuer.Id;
        var candidate = new CusipHandoverCandidate
        {
            EquityIssuerId = issuer.Id,
            Cusip = Old,
            Symbol = "CO",
            IsContinued = true,
            FirstSettledOn = new(2018, 1, 2),
            LastSettledOn = Last,
            NextCusip = Main,
            NextStartsOn = Last.AddDays(1),
            NextCusipAtQuarterAfter = Main,
            QuarterBefore = Before,
            QuarterAfter = After,
            ComparedCusips = [Main],
        };
        _candidateId = candidate.Id;
        context.AddRange(
            issuer,
            candidate,
            new FailToDeliverCusipSpan
            {
                Cusip = Old,
                Symbol = "CO",
                FirstSettledOn = new(2018, 1, 2),
                LastSettledOn = Last,
            },
            new FailToDeliverCusipSpan
            {
                Cusip = Main,
                Symbol = "CO",
                FirstSettledOn = Last.AddDays(1),
                LastSettledOn = new(2026, 11, 30),
            },
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "CO",
                Title = "Common Stock",
                AccessionNumber = "0001000001-22-000001",
                FiledDate = new(2022, 3, 1),
            },
            Stored("0000000071-22-000001", "0000000071"),
            new CusipSubjectRead
            {
                Cusip = Old,
                Status = CusipSubjectReadStatus.Read,
                AttemptedAt = _clock.Now.UtcDateTime.AddDays(-2),
                ReadAt = _clock.Now.UtcDateTime.AddDays(-2),
                StatedTotal = 2,
                ReadThrough = new(2026, 11, 1),
            },
            Hit("0000000071-22-000001", "71"),
            Hit("0000000072-22-000001", "72"),
            new CusipHolderContinuity
            {
                CandidateId = candidate.Id,
                ComparedCusip = Main,
                QuarterBefore = Before,
                QuarterAfter = After,
                ComparedFrom = new(2022, 3, 31),
                Before = 20,
                After = 20,
                Common = 15,
                SameCount = 10,
                RuleVersion = HolderContinuity.Version,
                ComputedAt = _clock.Now.UtcDateTime.AddDays(-2),
                ArchivesReadThrough = new(2026, 11, 30),
            },
            new BackfillState
            {
                Name = FtdImportService.ListedCusipSettlementCursorName,
                Floor = FtdImportService.FrontierOf(
                    FtdImportService.GetFileNames(new DateOnly(2018, 1, 1))[^1]
                ),
            }
        );
        await context.SaveChangesAsync();
    }

    private static BeneficialOwnershipFiling Stored(string accession, string filer) =>
        new()
        {
            AccessionNumber = accession,
            FilerCik = filer,
            IssuerCik = Cik,
            IssuerCusip = Old,
            FilingDate = new(2022, 2, 1),
        };

    private static CusipSubjectFiling Hit(string accession, string filer) =>
        new()
        {
            Cusip = Old,
            AccessionNumber = accession,
            FilingDate = new(2022, 2, 1),
            Form = "SC 13G",
            Ciks = ["1000001", filer],
        };

    private static FilingData Filing(string form, DateOnly filedOn, string items) =>
        new()
        {
            Form = form,
            FilingDate = filedOn,
            Items = items,
        };

    private void Answer(params FilingData[] filings) =>
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs([.. filings]);

    private Task Refresh() =>
        Scoped<CusipCandidateVerdictService>(service => service.Refresh(CancellationToken.None));

    private async Task Scoped<T>(Func<T, Task> run)
    {
        await using var scope = _services.CreateAsyncScope();
        await run(scope.ServiceProvider.GetRequiredService<T>());
    }

    private async Task Change<T>(Action<T> change)
        where T : class
    {
        await using var context = fixture.CreateDbContext();
        change(await context.Set<T>().SingleAsync());
        await context.SaveChangesAsync();
    }

    private async Task<CusipCandidateVerdict> Verdict()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context
            .Set<CusipCandidateVerdict>()
            .AsNoTracking()
            .SingleAsync(row => row.CandidateId == _candidateId);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
