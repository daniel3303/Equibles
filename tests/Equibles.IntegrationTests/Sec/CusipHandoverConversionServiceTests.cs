using System.IO.Compression;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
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
using Equibles.Worker;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Judges renamed companies as the worker does, then moves their numbers: what each kind of holder
/// becomes, what stops a move, how many go at once, and that the stored positions follow.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipHandoverConversionServiceTests : IAsyncLifetime
{
    private static readonly DateOnly OldFirst = new(2018, 1, 2);
    private static readonly DateOnly OldLast = new(2019, 12, 31);
    private static readonly DateOnly NewFirst = new(2020, 1, 2);
    private static readonly DateOnly Today = new(2026, 11, 30);
    private static readonly DateOnly Quarter = new(2019, 9, 30);

    private readonly ParadeDbFixture _fixture;
    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly List<StockCusipChanged> _published = [];
    private readonly List<object> _seed = [];
    private readonly Clock _clock = new();
    private ServiceProvider _services;
    private int _companies;

    public CusipHandoverConversionServiceTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs([
                new FilingData
                {
                    Form = "8-K",
                    FilingDate = new(2019, 5, 1),
                    Items = "2.02",
                },
            ]);
        await _bus.Publish(Arg.Do<StockCusipChanged>(_published.Add), Arg.Any<CancellationToken>());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _fixture.CreateDbContext());
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityIssuerTickerEvidenceRepository>();
        services.AddScoped<FailToDeliverCusipSpanRepository>();
        services.AddScoped<IssuerSecurityRegistrationRepository>();
        services.AddScoped<BeneficialOwnershipFilingDetailRepository>();
        services.AddScoped<InstitutionalHoldingRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<CusipHandoverVerdictRepository>();
        services.AddScoped<HoldingsCusipRescanRepository>();
        services.AddScoped<ProcessedDataSetRepository>();
        services.AddScoped<RealtimeSweepStateRepository>();
        services.AddScoped<HoldingsImportFailureRepository>();
        services.AddScoped<ICusipConversionGate, HoldingsCusipConversionGate>();
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipHandoverVerdictService>();
        services.AddScoped<CusipHandoverConversionService>();
        services.AddScoped<HoldingLabelConvergenceService>();
        services.AddScoped<TickerMapService>();
        services.AddScoped<FtdImportService>();
        services.AddSingleton(Options.Create(new WorkerOptions()));
        services.AddSingleton<CusipHandoverFilingLists>();
        services.AddSingleton<ErrorReporter>();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(_edgar);
        services.AddSingleton(_bus);
        _services = services.BuildServiceProvider();
        var archives = FtdImportService.GetFileNames(new DateOnly(2018, 1, 1));
        await Save(
            new BackfillState
            {
                Name = FtdImportService.ListedCusipSettlementCursorName,
                Floor = FtdImportService.FrontierOf(archives[^1]),
            }
        );
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Convert_ClaimAndMainHasANumber_BecomesItsRetiredCusip()
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        var alias = await read.Set<EquityIssuerCusipAlias>().SingleAsync();
        alias.EquityIssuerId.Should().Be(company.Id);
        alias.EquitySecurityId.Should().Be(company.MainSecurityId);
        alias.Cusip.Should().Be(company.Old);
        alias.FirstSettledOn.Should().Be(OldFirst);
        alias.LastSettledOn.Should().Be(OldLast);
        alias.ProofKind.Should().Be(CusipHandoverProof.OwnRecord);
        alias.RuleVersion.Should().Be(CusipHandoverRule.Version);
        var change = _published.Should().ContainSingle().Subject;
        change.CommonStockId.Should().Be(company.Id);
        change.Ticker.Should().Be("NEW1");
        change.ChangedCusips.Should().Contain(company.Old);
        var series = await read.Set<LateCusipSeries>().SingleAsync();
        (series.EquityIssuerId, series.Cusip).Should().Be((company.Id, company.Old));
        (series.IsActive, series.IsConverted, series.DecisionVersion).Should().Be((true, true, 1L));
        series.LastSettledOn.Should().Be(OldLast);
        series.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        series.ChainCusips.Should().Equal(company.New);
        series.ChainStartsOn.Should().Equal(NewFirst);
        series.StopsBefore.Should().Be(new DateOnly(2020, 3, 31), "nothing is read for it yet");
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_NumberWentOnUnderTheMainSymbol_BecomesTheMainSharesOwn()
    {
        var company = Renamed(mainHasNumber: false, sameNumber: true);
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        (await read.Set<LateCusipSeries>().AnyAsync()).Should().BeFalse();
        (await MainCusip(company)).Should().Be(company.Old);
        _published.Should().ContainSingle().Which.Cusip.Should().Be(company.Old);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_MainAlreadyHoldsTheSameNumber_OnlyDropsTheClaim()
    {
        var company = Renamed(sameNumber: true);
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        (await MainCusip(company)).Should().Be(company.Old);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_MainHasNoNumberAndTheOldOneEnded_BecomesARetiredCusip()
    {
        var company = Renamed(mainHasNumber: false);
        Claim(company, "OLD", company.Old);
        Claim(company, "NEW1", company.New);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityListingCusipEvidence>().Select(row => row.Cusip).ToListAsync())
            .Should()
            .Equal(company.New);
        (await read.Set<EquityIssuerCusipAlias>().Select(row => row.Cusip).ToListAsync())
            .Should()
            .Equal(company.Old);
        (await MainCusip(company)).Should().BeNull();
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_NumberOnARetiredSecurity_ClearsItAndItsIsin()
    {
        var company = Renamed();
        var retired = Retired(company, "OLD", company.Old);
        retired.Security.Isin = $"US{company.Old}5";
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        var security = await read.Set<EquitySecurity>()
            .SingleAsync(row => row.Id == retired.EquitySecurityId);
        security.Cusip.Should().BeNull();
        security.Isin.Should().BeNull();
        (await read.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be(company.Old);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_NumberOnASecurityWhoseOnlyLiveListingIsASecondLine_ClearsItAndItsIsin()
    {
        var company = Renamed();
        var retired = Retired(company, "OLD", company.Old);
        retired.Active = true;
        retired.IsSecondLine = true;
        retired.Security.Isin = $"US{company.Old}5";
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        var security = await read.Set<EquitySecurity>()
            .SingleAsync(row => row.Id == retired.EquitySecurityId);
        security.Cusip.Should().BeNull();
        security.Isin.Should().BeNull();
        (await read.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be(company.Old);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_HomeListingStandsInForSilentUsLine_DiscoversIssuerAttachesToUsSecurityAndEmitsUsLine()
    {
        var company = Renamed();
        var retired = Retired(company, "OLD", company.Old);
        var home = Equibles.TestSupport.EquityIssuerSeed.PresentAtHome(
            company.Issuer,
            "HOME",
            sameSecurity: false
        );
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        var security = await read.Set<EquitySecurity>()
            .SingleAsync(row => row.Id == retired.EquitySecurityId);
        security.Cusip.Should().BeNull();
        var alias = await read.Set<EquityIssuerCusipAlias>().SingleAsync();
        alias.EquityIssuerId.Should().Be(company.Id);
        alias.EquitySecurityId.Should().Be(company.MainSecurityId);
        alias.EquitySecurityId.Should().NotBe(home.EquitySecurityId);
        alias.Cusip.Should().Be(company.Old);
        var change = _published.Should().ContainSingle().Subject;
        change.CommonStockId.Should().Be(company.Id);
        change.Ticker.Should().Be("NEW1");
        change.Cusip.Should().Be(company.New);
        change.ChangedCusips.Should().Contain(company.Old);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_NumberUnderASymbolThatStillTrades_StaysThere()
    {
        var company = Renamed();
        Retired(company, "OLD", company.Old).Active = true;
        await SaveSeedAndJudge();
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Convert_ProofGoneSinceTheVerdict_MovesNothingAndStoresWhy()
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        await using (var edit = _fixture.CreateDbContext())
        {
            // The two symbols turn out to be registered together: they are two classes.
            await edit.Set<IssuerSecurityRegistration>()
                .ExecuteUpdateAsync(row => row.SetProperty(r => r.AccessionNumber, "0001-26-1"));
        }
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
        var verdict = await Verdict(company.Old);
        verdict.Verdict.Should().Be(CusipHandoverOutcome.Refused);
        verdict.Reason.Should().Be(CusipHandoverReason.SameCoverPage);
        verdict.EvaluatedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task Convert_FreshListReportsABankruptcy_MovesNothingAndStoresIt()
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        (await Verdict(company.Old)).BankruptcyCheckedThrough.Should().NotBeNull();
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs([BankruptcyReport()]);
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        var verdict = await Verdict(company.Old);
        verdict.Reason.Should().Be(CusipHandoverReason.Bankruptcy);
        verdict.BankruptcyOn.Should().Be(OldLast);
    }

    [Fact]
    public async Task Convert_CikJoinedDuringTheRead_ReadsItsListToo()
    {
        const string joined = "0000000077";
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        // The first CIK's list is clean; only the one that joins meanwhile reports the bankruptcy.
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs(async call =>
            {
                if (call.ArgAt<string>(0) == joined)
                    return [BankruptcyReport()];
                await using var edit = _fixture.CreateDbContext();
                await edit.Set<EquityIssuer>()
                    .Where(row => row.Id == company.Id)
                    .ExecuteUpdateAsync(row =>
                        row.SetProperty(issuer => issuer.SecondaryCiks, new List<string> { joined })
                    );
                return [];
            });
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        (await Verdict(company.Old)).Reason.Should().Be(CusipHandoverReason.Bankruptcy);
    }

    [Fact]
    public async Task Convert_NextNumberMovedToAnotherIssuer_MovesNothingAndStoresWhy()
    {
        var company = Renamed(changedNumberFirst: true);
        await SeedMovedNextNumber(company);
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        var verdict = await Verdict(company.Old);
        verdict.Verdict.Should().Be(CusipHandoverOutcome.Refused);
        verdict.Reason.Should().Be(CusipHandoverReason.SymbolPassedOn);
    }

    [Fact]
    public async Task Convert_NextNumberOfTheSameIssuerNumberMovedAway_MovesNothing()
    {
        // The rule still follows a number of the same issuer number, whoever holds it.
        var company = Renamed(changedNumberFirst: true, sameIssuerNumber: true);
        await SeedMovedNextNumber(company);
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
    }

    private async Task SeedMovedNextNumber(Company company)
    {
        var other = Renamed();
        Claim(company, "OLD", company.Old);
        var next = Claim(company, "OLD", company.Middle);
        await SaveSeedAndJudge();
        var verdict = await Verdict(company.Old);
        verdict.Verdict.Should().Be(CusipHandoverOutcome.Proven);
        verdict.NextCusip.Should().Be(company.Middle);
        await using var edit = _fixture.CreateDbContext();
        await edit.Set<EquityListingCusipEvidence>()
            .Where(row => row.Id == next.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(r => r.EquityIssuerId, other.Id));
    }

    [Theory]
    [InlineData("the number itself")]
    [InlineData("the main share's number")]
    public async Task Convert_NumberOfTheLineAlsoOnAnotherIssuer_MovesNothing(string shared)
    {
        // The dates and titles still prove the handover, so only the look at the holders stops it.
        var company = Renamed();
        var other = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        await Save(
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = other.Id,
                Cusip = shared == "the number itself" ? company.Old : company.New,
            }
        );
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Convert_TwoEarlierNumbers_BothFollowTheMainShare()
    {
        var company = Renamed(changedNumberFirst: true);
        Claim(company, "OLD", company.Old);
        Claim(company, "OLD", company.Middle);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityListingCusipEvidence>().AnyAsync()).Should().BeFalse();
        (await read.Set<EquityIssuerCusipAlias>().Select(row => row.Cusip).ToListAsync())
            .Should()
            .BeEquivalentTo([company.Old, company.Middle]);
        _published.Should().ContainSingle("one company moves in one transaction");
        var series = await read.Set<LateCusipSeries>().ToDictionaryAsync(row => row.Cusip);
        series[company.Old].ChainCusips.Should().Equal(company.Middle, company.New);
        series[company.Middle].ChainCusips.Should().Equal(company.New);
        series
            .Values.Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.ChainStatus == LateCusipChainStatus.Complete);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_AnnouncementFails_ThePositionsStillFollow()
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        Retired(company, "OLD", cusip: null);
        var moved = Holding(company, "OLD", company.Old, holder: 1);
        var collides = Holding(company, "OLD", company.Old, holder: 2);
        var occupant = Holding(company, null, company.New, holder: 2);
        await SaveSeedAndJudge();
        _bus.Publish(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("broker down"));

        await Convert();

        await using (var scope = _services.CreateAsyncScope())
            (
                await scope
                    .ServiceProvider.GetRequiredService<HoldingLabelConvergenceService>()
                    .Converge(CancellationToken.None)
            )
                .Should()
                .Be(1);
        await using var read = Read();
        (await read.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be(company.Old);
        var labels = await read.Set<InstitutionalHolding>()
            .ToDictionaryAsync(row => row.Id, row => row.ListedTicker);
        labels[moved.Id].Should().BeNull();
        labels[collides.Id].Should().Be("OLD", "the filer's quarter already has a main position");
        labels[occupant.Id].Should().BeNull();
        var queued = await read.Set<HoldingsImportFailure>().SingleAsync();
        queued.AccessionNumber.Should().Be(collides.AccessionNumber);
        queued.Reason.Should().Be(HoldingsImportFailureReason.StoredReplay);
    }

    [Fact]
    public async Task Convert_RetiredCusipNamesAnotherClass_IsClaimedUnderItsOwnSymbol()
    {
        var company = Renamed();
        const string rights = "000009118";
        _seed.Add(new EquityIssuerCusipAlias { EquityIssuerId = company.Id, Cusip = rights });
        Span(rights, "RTS", new(2017, 7, 3), new(2017, 9, 1));
        // The archive closes a retired number under a placeholder, which is nobody's symbol.
        Span(rights, "RTSXXXX", new(2017, 9, 5), new(2017, 9, 8));
        Registration(company, "RTS", "Rights to receive one share", new(2017, 8, 1));
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        var claim = await read.Set<EquityListingCusipEvidence>().SingleAsync();
        claim.EquityIssuerId.Should().Be(company.Id);
        claim.ListedTicker.Should().Be("RTS");
        claim.Cusip.Should().Be(rights);
        claim.LastSettledOn.Should().Be(new DateOnly(2017, 9, 1));
        _published.Should().ContainSingle().Which.ChangedCusips.Should().Contain(rights);
        await AssertASecondPassWritesNothing();
    }

    [Fact]
    public async Task Convert_LastSymbolOfAnotherClassHasNoTitle_IsClaimedUnderTheListingsSymbol()
    {
        var company = Renamed();
        const string rights = "000009118";
        _seed.Add(new EquityIssuerCusipAlias { EquityIssuerId = company.Id, Cusip = rights });
        Span(rights, "RTS", new(2017, 7, 3), new(2017, 9, 1));
        Span(rights, "RTSF", new(2017, 9, 5), new(2018, 3, 8));
        Registration(company, "RTS", "Rights to receive one share", new(2017, 8, 1));
        Retired(company, "RTSF", cusip: null);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        await using var read = Read();
        var claim = await read.Set<EquityListingCusipEvidence>().SingleAsync();
        claim.ListedTicker.Should().Be("RTSF");
        claim.LastSettledOn.Should().Be(new DateOnly(2018, 3, 8));
    }

    [Fact]
    public async Task Convert_RetiredCusipTiedAcrossTwoNamedSymbols_StaysWhereItIs()
    {
        var company = Renamed();
        const string rights = "000009118";
        _seed.Add(new EquityIssuerCusipAlias { EquityIssuerId = company.Id, Cusip = rights });
        Span(rights, "RTS", new(2017, 7, 3), new(2017, 9, 1));
        Span(rights, "WTS", new(2017, 7, 10), new(2017, 9, 1));
        Registration(company, "RTS", "Rights to receive one share", new(2017, 8, 1));
        Registration(company, "WTS", "Warrants to purchase one share", new(2017, 8, 1));
        await SaveSeedAndJudge();
        var before = await Identities();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
    }

    [Fact]
    public async Task Convert_WrongAliasMovedToListing_SecondPassAndAliasWritersLeaveTheClaimUntouched()
    {
        var company = Renamed();
        // Same six-character issuer number as the main share, so the retired-CUSIP sweep offers it as an alias.
        var rights = $"{company.New[..6]}118";
        _seed.Add(new EquityIssuerCusipAlias { EquityIssuerId = company.Id, Cusip = rights });
        Span(rights, "RTS", new(2017, 7, 3), new(2017, 9, 1));
        Registration(company, "RTS", "Rights to receive one share", new(2017, 8, 1));
        Retired(company, "RTS", cusip: null);
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(1);

        var before = await Identities();
        _published.Clear();
        _edgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
                FtdArchiveStream(
                    $"SETTLEMENT DATE|CUSIP|SYMBOL|QUANTITY (FAILS)|DESCRIPTION|PRICE\n20170801|{rights}|NEW1|100|RIGHTS|1.00\n"
                )
            );
        await using (var scope = _services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<CusipHandoverVerdictService>()
                .Refresh(CancellationToken.None);
            await scope
                .ServiceProvider.GetRequiredService<FtdImportService>()
                .BackfillRetiredCusips(CancellationToken.None);
            var issuer = await scope
                .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
                .GetAll()
                .SingleAsync(row => row.Id == company.Id);
            var manager = scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
            (await manager.RecordRetiredCusipAliases(issuer, [rights])).Should().Be(0);
            (await manager.SetCusip(issuer, rights)).Should().BeFalse();
            (await manager.RecordListedTickerCusips(issuer, [("RTS", rights)], ["RTS"]))
                .Should()
                .Be(0);
        }
        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
    }

    [Theory]
    [InlineData("a rescan is open")]
    [InlineData("a replay is owed after a rescan")]
    [InlineData("the sweep has not reached the last rescan")]
    [InlineData("201 filings are due")]
    public async Task Convert_HoldingsOfTheLastBatchAreStillBeingRead_Waits(string reason)
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        await SeedWork(reason);

        (await Convert()).Should().Be(0);

        await using (var read = Read())
            (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        await FinishWork();
        (await ConvertNow()).Should().Be(1, "a pass that waited has not started the interval");
    }

    [Fact]
    public async Task Convert_SoonAfterAnotherPass_ConvertsNothingUntilTheIntervalIsOver()
    {
        var first = Renamed();
        Claim(first, "OLD", first.Old);
        await SaveSeedAndJudge();
        (await Convert()).Should().Be(1);
        _seed.Clear();
        var second = Renamed();
        Claim(second, "OLD", second.Old);
        await SaveSeedAndJudge();
        await FinishWork();
        var before = await Identities();

        _clock.Advance(CusipHandoverConversionService.PassInterval - TimeSpan.FromMinutes(1));
        (await ConvertNow()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await ConvertNow()).Should().Be(1);
    }

    [Fact]
    public async Task Convert_SoonAfterAPassThatMovedNothing_StillWaits()
    {
        var company = Renamed();
        var other = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        var block = new EquityIssuerCusipAlias { EquityIssuerId = other.Id, Cusip = company.Old };
        await Save(block);
        (await Convert()).Should().Be(0);
        await using (var edit = _fixture.CreateDbContext())
            await edit.Set<EquityIssuerCusipAlias>().ExecuteDeleteAsync();

        (await ConvertNow()).Should().Be(0);

        (await Convert()).Should().Be(1);
    }

    [Fact]
    public async Task Convert_FilingsWaitingForALaterAttempt_HoldNothingBack()
    {
        var company = Renamed();
        Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        await SeedWork("200 filings are due");
        await SeedWork("300 filings wait for a later attempt");

        (await Convert()).Should().Be(1);
    }

    [Fact]
    public async Task Convert_ManyIssuers_StartsSmallAndThenGoesInLargeBatches()
    {
        const int companies =
            CusipHandoverConversionService.FirstPassIssuers
            + CusipHandoverConversionService.IssuersPerPass
            + 1;
        for (var number = 0; number < companies; number++)
        {
            var company = Renamed();
            Claim(company, "OLD", company.Old);
        }
        await SaveSeedAndJudge();

        (await Convert()).Should().Be(25);
        (await ConvertNow()).Should().Be(0);
        (await Convert()).Should().Be(200);
        (await Convert()).Should().Be(1);
        await AssertASecondPassWritesNothing();
    }

    [Theory]
    [InlineData("a number the main share already holds")]
    [InlineData("a wrong alias")]
    public async Task Convert_FirstPassLeftNoStampedAlias_TheNextOneIsLarge(string first)
    {
        const int later = CusipHandoverConversionService.FirstPassIssuers + 1;
        var wrongAlias = first == "a wrong alias";
        var company = Renamed(sameNumber: !wrongAlias);
        if (wrongAlias)
        {
            const string rights = "000009118";
            _seed.Add(new EquityIssuerCusipAlias { EquityIssuerId = company.Id, Cusip = rights });
            Span(rights, "RTS", new(2017, 7, 3), new(2017, 9, 1));
            Registration(company, "RTS", "Rights to receive one share", new(2017, 8, 1));
        }
        else
            Claim(company, "OLD", company.Old);
        await SaveSeedAndJudge();
        (await Convert()).Should().Be(1);
        await using (var read = Read())
            (await read.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        _seed.Clear();
        for (var number = 0; number < later; number++)
        {
            var next = Renamed();
            Claim(next, "OLD", next.Old);
        }
        await SaveSeedAndJudge();
        await FinishWork();

        (await Convert()).Should().Be(later);
    }

    private static FilingData BankruptcyReport() =>
        new()
        {
            Form = "8-K",
            FilingDate = OldLast,
            Items = "1.03,9.01",
        };

    private static MemoryStream FtdArchiveStream(string content)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(
                archive.CreateEntry("cnsfails201708a.txt").Open(),
                Encoding.ASCII
            );
            writer.Write(content);
        }
        stream.Position = 0;
        return stream;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 30, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed record Company(
        EquityIssuer Issuer,
        string Old,
        string Middle,
        string New,
        string OldTicker
    )
    {
        public Guid Id => Issuer.Id;
        public Guid MainSecurityId => UsEquityDirectory.MainLine(Issuer).EquitySecurityId;
    }

    // A company that traded under one symbol until the end of 2019 and under another since, or that
    // first changed its number and two years later its symbol.
    private Company Renamed(
        bool mainHasNumber = true,
        bool sameNumber = false,
        bool changedNumberFirst = false,
        bool sameIssuerNumber = false
    )
    {
        var number = ++_companies;
        var old = $"{number:D3}001100";
        var next = sameNumber ? old : $"{number:D3}003100";
        var middle = sameIssuerNumber ? $"{number:D3}001209" : $"{number:D3}002100";
        var ticker = $"NEW{number}";
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"Renamed Company {number}",
            Cik: $"{1000 + number:D10}",
            Cusip: mainHasNumber ? next : null,
            EntityType: "operating"
        );
        var company = new Company(issuer, old, middle, next, number == 1 ? "OLD" : $"OLD{number}");
        _seed.Add(issuer);
        Span(old, company.OldTicker, OldFirst, OldLast);
        Registration(company, company.OldTicker, "Common Stock", new(2019, 11, 1));
        var mainFirst = NewFirst;
        if (changedNumberFirst)
        {
            mainFirst = new(2022, 1, 4);
            Span(middle, company.OldTicker, NewFirst, new(2021, 12, 31));
        }
        Span(next, ticker, mainFirst, Today);
        Registration(company, ticker, "Common Stock", new(2026, 11, 2));
        return company;
    }

    private EquityListingCusipEvidence Claim(Company company, string ticker, string cusip)
    {
        var claim = new EquityListingCusipEvidence
        {
            EquityIssuerId = company.Id,
            ListedTicker = ticker == "OLD" ? company.OldTicker : ticker,
            Cusip = cusip,
        };
        _seed.Add(claim);
        return claim;
    }

    private static EquityListing Retired(Company company, string ticker, string cusip)
    {
        var listing = UsEquityDirectory.GetOrAddListing(company.Issuer, ticker);
        listing.Active = false;
        listing.Security.Cusip = cusip;
        return listing;
    }

    private void Span(string cusip, string symbol, DateOnly first, DateOnly last) =>
        _seed.Add(
            new FailToDeliverCusipSpan
            {
                Cusip = cusip,
                Symbol = symbol,
                FirstSettledOn = first,
                LastSettledOn = last,
            }
        );

    private void Registration(Company company, string symbol, string title, DateOnly filedOn) =>
        _seed.Add(
            new IssuerSecurityRegistration
            {
                EquityIssuerId = company.Id,
                TradingSymbol = symbol,
                Title = title,
                AccessionNumber = $"{company.Issuer.Cik}-{filedOn:yy}-{filedOn:MMdd}00",
                FiledDate = filedOn,
            }
        );

    private InstitutionalHolding Holding(Company company, string label, string cusip, int holder)
    {
        var filer = _seed
            .OfType<InstitutionalHolder>()
            .SingleOrDefault(row => row.Cik == $"{9000 + holder}");
        if (filer == null)
            _seed.Add(
                filer = new InstitutionalHolder
                {
                    Cik = $"{9000 + holder}",
                    Name = $"Filer {holder}",
                }
            );
        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = filer.Id,
            EquityIssuerId = company.Id,
            FilingDate = Quarter.AddDays(40),
            ReportDate = Quarter,
            FilingType = FilingType.Form13F,
            TitleOfClass = "COM",
            Cusip = cusip,
            ListedTicker = label,
            AccessionNumber = $"000000{9000 + holder}-19-{(label == null ? 1 : 2):D6}",
            Shares = 100,
            Value = 1000,
        };
        _seed.Add(holding);
        return holding;
    }

    private async Task SeedWork(string reason)
    {
        var now = DateTime.UtcNow;
        switch (reason)
        {
            case "a rescan is open":
                await Save(new HoldingsCusipRescan { EquityIssuerId = Guid.NewGuid() });
                break;
            case "a replay is owed after a rescan":
                await Save(
                    new ProcessedDataSet
                    {
                        FileName = ProcessedDataSet.RescanRealtimeReplayPendingFileName,
                    }
                );
                break;
            case "the sweep has not reached the last rescan":
                await Save(
                    new HoldingsCusipRescan
                    {
                        EquityIssuerId = Guid.NewGuid(),
                        CompletedAt = now.AddHours(-1),
                    },
                    new ProcessedDataSet
                    {
                        FileName = ProcessedDataSet.RescanCatchUpFileName,
                        CreationTime = now.AddHours(-2),
                    },
                    new RealtimeSweepState
                    {
                        WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                        SweptThrough = DateOnly.FromDateTime(now).AddDays(-30),
                    }
                );
                break;
            case "201 filings are due":
                await SaveFailures("due", 201, now.AddMinutes(-1));
                break;
            case "200 filings are due":
                await SaveFailures("due", 200, now.AddMinutes(-1));
                break;
            case "300 filings wait for a later attempt":
                await SaveFailures("later", 300, now.AddDays(1));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(reason), reason, null);
        }
    }

    private Task SaveFailures(string prefix, int count, DateTime nextAttemptAt) =>
        Save([
            .. Enumerable
                .Range(0, count)
                .Select(number => new HoldingsImportFailure
                {
                    AccessionNumber = $"{prefix}-{number}",
                    Cik = "1",
                    FirstFailedAt = nextAttemptAt.AddDays(-9),
                    LastAttemptAt = nextAttemptAt.AddDays(-9),
                    NextAttemptAt = nextAttemptAt,
                }),
        ]);

    private async Task FinishWork()
    {
        await using var edit = _fixture.CreateDbContext();
        var now = DateTime.UtcNow;
        await edit.Set<HoldingsCusipRescan>()
            .Where(row => row.CompletedAt == null)
            .ExecuteUpdateAsync(row => row.SetProperty(r => r.CompletedAt, now));
        await edit.Set<ProcessedDataSet>()
            .Where(row => row.FileName == ProcessedDataSet.RescanRealtimeReplayPendingFileName)
            .ExecuteDeleteAsync();
        await edit.Set<RealtimeSweepState>()
            .ExecuteUpdateAsync(row =>
                row.SetProperty(r => r.SweptThrough, DateOnly.FromDateTime(now))
            );
        await edit.Set<HoldingsImportFailure>()
            .ExecuteUpdateAsync(row => row.SetProperty(r => r.ResolvedAt, now));
    }

    private async Task SaveSeedAndJudge()
    {
        await Save([.. _seed]);
        bool more;
        do
        {
            await using var scope = _services.CreateAsyncScope();
            more = await scope
                .ServiceProvider.GetRequiredService<CusipHandoverVerdictService>()
                .Refresh(CancellationToken.None);
        } while (more);
    }

    private async Task Save(params object[] entities)
    {
        await using var context = _fixture.CreateDbContext();
        context.AddRange(entities);
        await context.SaveChangesAsync();
    }

    // A pass after the interval, so that only the rows decide what it moves.
    private Task<int> Convert()
    {
        _clock.Advance(CusipHandoverConversionService.PassInterval);
        return ConvertNow();
    }

    private async Task<int> ConvertNow()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<CusipHandoverConversionService>()
            .Convert(CancellationToken.None);
    }

    private async Task AssertASecondPassWritesNothing()
    {
        var before = await Identities();
        _published.Clear();

        (await Convert()).Should().Be(0);

        (await Identities()).Should().Equal(before);
        _published.Should().BeEmpty();
        await using var read = Read();
        var claimed = read.Set<EquityListingCusipEvidence>().Select(row => row.Cusip);
        (await read.Set<EquityIssuerCusipAlias>().AnyAsync(row => claimed.Contains(row.Cusip)))
            .Should()
            .BeFalse("a number that is a claim and an alias resolves nowhere");
    }

    private EquiblesFinancialDbContext Read() =>
        _fixture.CreateDbContext(options => options.UseLazyLoadingProxies(false));

    private async Task<string> MainCusip(Company company)
    {
        await using var read = Read();
        return await read.Set<EquitySecurity>()
            .Where(row => row.Id == company.MainSecurityId)
            .Select(row => row.Cusip)
            .SingleAsync();
    }

    private async Task<CusipHandoverVerdict> Verdict(string cusip)
    {
        await using var read = Read();
        return await read.Set<CusipHandoverVerdict>().SingleAsync(row => row.Cusip == cusip);
    }

    // Every identity row, down to PostgreSQL's own row version.
    private async Task<List<string>> Identities()
    {
        await using var context = _fixture.CreateDbContext();
        return await context
            .Database.SqlQueryRaw<string>(
                """
                SELECT 'claim ' || c.xmin || c::text AS "Value" FROM "EquityListingCusipEvidence" c
                UNION ALL SELECT 'alias ' || a.xmin || a::text FROM "EquityIssuerCusipAlias" a
                UNION ALL SELECT 'security ' || s.xmin || s::text FROM "EquitySecurity" s
                ORDER BY 1
                """
            )
            .ToListAsync();
    }
}
