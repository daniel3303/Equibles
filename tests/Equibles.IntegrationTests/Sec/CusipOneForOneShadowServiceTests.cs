using System.Globalization;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Exceptions;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// An issuer whose ticker belonged to another registrant until it left the market, with everything
/// stored that a share-for-share exchange leaves behind, but for a filing that states it.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class CusipOneForOneShadowServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Main = "000009100";
    private const string Old = "000001100";
    private const string OwnCik = "0001000001";
    private const string OldCik = "0001000002";
    private static readonly DateOnly Last = new(2022, 10, 3);
    private static readonly DateOnly OwnFirst = new(2022, 12, 31);

    private readonly ISecEdgarClient _edgar = Substitute.For<ISecEdgarClient>();
    private readonly Clock _clock = new();
    private ServiceProvider _services;
    private Guid _issuerId;
    private Guid _candidateId;
    private const string Class = "CommonShares||share";
    private bool _isShadowFailing;
    private bool _isStampFailing;
    private readonly WorkerOptions _worker = new();

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        Answer();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ =>
            fixture.CreateDbContext(options =>
                options.AddInterceptors(
                    new FailingSaves<CusipOneForOneShadow>(() => _isShadowFailing),
                    new FailingSaves<WorkerCycle>(() => _isStampFailing)
                )
            )
        );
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
        services.AddScoped<LateCusipSeriesRepository>();
        services.AddScoped<LateCusipQuarterRepository>();
        services.AddScoped<CusipOneForOneShadowRepository>();
        services.AddScoped<ErrorRepository>();
        services.AddScoped<WorkerCycleRepository>();
        services.AddScoped<ErrorManager>();
        services.AddSingleton<ErrorReporter>();
        services.AddScoped<CusipReorgExchangeEvidenceRepository>();
        services.AddScoped<CusipArchiveFilingRepository>();
        services.AddScoped<CusipHandoverEvidenceLoader>();
        services.AddScoped<CusipCandidateReader>();
        services.AddScoped<CusipCandidateVerdictService>();
        services.AddScoped<CusipOneForOneShadowService>();
        services.AddScoped<CusipReorgExchangeEvidenceManager>();
        services.AddScoped<RegistrantGapReader>();
        services.AddSingleton<CusipHandoverFilingLists>();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(Options.Create(_worker));
        services.AddSingleton(_edgar);
        _services = services.BuildServiceProvider();
        await Seed();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Refresh_NoFilingRead_RecordsEveryTestAndAsksForTheEvidence()
    {
        await Refresh();

        var row = await Shadow();
        Tests(row)
            .Should()
            .Equal(
                OneForOneTestResult.Passed,
                OneForOneTestResult.Passed,
                OneForOneTestResult.Passed,
                OneForOneTestResult.Passed,
                OneForOneTestResult.Passed,
                OneForOneTestResult.Passed,
                OneForOneTestResult.Unread
            );
        row.Outcome.Should().Be(OneForOneOutcome.KeepGap);
        (row.BaselineVerdict, row.BaselineReason)
            .Should()
            .Be((CusipHandoverOutcome.Refused, CusipHandoverReason.OwnershipFilersNameOther));
        (row.PredecessorCik, row.PredecessorWitnesses, row.ExitOn)
            .Should()
            .Be(("1000002", 2, Last.AddDays(1)));
        (row.OldClassKey, row.LastSettledOn).Should().Be((Class, Last));
        (row.CommonFilers, row.SameCount, row.ComparedCusip).Should().Be((20, 10, Main));
        (row.LateSequence, row.LateQuarters).Should().Be((LateCusipSequenceState.Clean, 1));
        (row.BaselineRuleVersion, row.RuleVersion)
            .Should()
            .Be((UnrecordedVerdictRule.Version, OneForOneContinuityRule.Version));
        (await Wanted()).Should().Equal(_candidateId);
        (await Verdict()).Verdict.Should().Be(CusipHandoverOutcome.Refused);
    }

    [Theory]
    [InlineData(ReorgExchangeStatus.VerifiedOneForOne, OneForOneOutcome.Admit, false)]
    [InlineData(ReorgExchangeStatus.Distribution, OneForOneOutcome.KeepGap, true)]
    [InlineData(ReorgExchangeStatus.Proposed, OneForOneOutcome.KeepGap, true)]
    public async Task Refresh_FilingWasRead_ChangesTheRecordAndNeverTheVerdict(
        ReorgExchangeStatus status,
        OneForOneOutcome outcome,
        bool isWanted
    )
    {
        await Refresh();
        var before = await Verdict();
        await Store(Reading(status));
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        var row = await Shadow();
        row.Outcome.Should().Be(outcome);
        row.Exchange.Should()
            .Be(
                outcome == OneForOneOutcome.Admit
                    ? OneForOneTestResult.Passed
                    : OneForOneTestResult.Failed
            );
        row.JudgedAt.Should().Be(_clock.Now.UtcDateTime);
        (await Wanted()).Any().Should().Be(isWanted);
        (await Verdict()).Should().BeEquivalentTo(before);
        await using var context = fixture.CreateDbContext();
        (await context.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        (await context.Set<CusipHandoverVerdict>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("held", LateCusipSequenceState.Held)]
    [InlineData("undecided", LateCusipSequenceState.Undecided)]
    [InlineData("missing", LateCusipSequenceState.Missing)]
    public async Task Refresh_LateQuartersAreNotClean_IsNotWanted(
        string change,
        LateCusipSequenceState expected
    )
    {
        await using (var context = fixture.CreateDbContext())
        {
            if (change == "held")
                (await context.Set<LateCusipQuarter>().SingleAsync()).NearestIsHeld = true;
            else if (change == "undecided")
                (await context.Set<LateCusipSeries>().SingleAsync()).StopsBefore = new(2023, 3, 31);
            else
                context.Remove(await context.Set<LateCusipSeries>().SingleAsync());
            await context.SaveChangesAsync();
        }

        await Refresh();

        var row = await Shadow();
        (row.LatePositions, row.LateSequence).Should().Be((OneForOneTestResult.Failed, expected));
        Tests(row).Count(test => test == OneForOneTestResult.Failed).Should().Be(1);
        (await Wanted()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_NothingChanged_WritesNothing()
    {
        await Refresh();
        var first = await Version();
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        (await Version()).Should().Be(first);
        await using var context = fixture.CreateDbContext();
        (
            await context
                .Set<BackfillState>()
                .SingleAsync(row => row.Name == CusipCandidateVerdictService.StateName)
        )
            .Floor.Should()
            .Be(_clock.Now.UtcDateTime, "the pass ran");
    }

    [Fact]
    public async Task Refresh_ThePredecessorsListFails_IsUnreadUntilTheNextPassReadsIt()
    {
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ThrowsAsyncForAnyArgs(new HttpRequestException("down"));
        await using (var context = fixture.CreateDbContext())
        {
            // The issuer's own list was read before, so the verdict stands and only the shadow waits.
            context.Add(
                new RegistrantFilingListRead
                {
                    Cik = "1000001",
                    AttemptedAt = _clock.Now.UtcDateTime.AddDays(-1),
                    ReadThrough = new(2026, 11, 29),
                }
            );
            await context.SaveChangesAsync();
        }

        await Refresh();

        var row = await Shadow();
        (row.MarketExit, row.Solvency)
            .Should()
            .Be((OneForOneTestResult.Unread, OneForOneTestResult.Unread));
        (await Wanted()).Should().BeEmpty();

        (await StampedAt()).Should().BeNull("a list was left for the next pass");

        Answer();
        _clock.Now += TimeSpan.FromHours(1);
        await Refresh();

        (await Shadow()).MarketExit.Should().Be(OneForOneTestResult.Passed);
        (await Wanted()).Should().Equal(_candidateId);
    }

    [Fact]
    public async Task Refresh_TheShadowCannotBeStored_KeepsTheVerdictsAndStampsThePass()
    {
        _isShadowFailing = true;

        await Refresh();

        (await Verdict()).Reason.Should().Be(CusipHandoverReason.OwnershipFilersNameOther);
        await using (var context = fixture.CreateDbContext())
        {
            (await context.Set<CusipOneForOneShadow>().AnyAsync()).Should().BeFalse();
            (
                await context
                    .Set<BackfillState>()
                    .SingleAsync(row => row.Name == CusipCandidateVerdictService.StateName)
            )
                .Floor.Should()
                .Be(_clock.Now.UtcDateTime);
            (await context.Set<Error>().SingleAsync())
                .Context.Should()
                .Be("CusipEvidence.OneForOneShadow");
        }

        (await StampedAt()).Should().BeNull("the shadow was not judged");

        _isShadowFailing = false;
        _clock.Now += TimeSpan.FromDays(1);
        await Refresh();
        (await StampedAt()).Should().Be(_clock.Now);

        (await Shadow()).JudgedAt.Should().Be(_clock.Now.UtcDateTime);
    }

    [Fact]
    public async Task Refresh_StopsInTheMiddle_LeavesTheEarlierRecordUntilAPassEnds()
    {
        await Refresh();
        var first = await Version();
        await using (var context = fixture.CreateDbContext())
        {
            (await context.Set<LateCusipQuarter>().SingleAsync()).NearestIsHeld = true;
            await context
                .Set<RegistrantFilingListRead>()
                .Where(row => row.Cik == "1000002")
                .ExecuteDeleteAsync();
            await context.SaveChangesAsync();
        }
        _clock.Now += TimeSpan.FromDays(1);
        using var stop = new CancellationTokenSource();
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs(_ =>
            {
                // The verdicts are stored by now, and only the shadow asks for this list.
                stop.Cancel();
                return new List<FilingData>();
            });

        var act = () => Refresh(stop.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        (await Version()).Should().Be(first);
        (await Shadow()).LatePositions.Should().Be(OneForOneTestResult.Passed);

        Answer();
        _clock.Now += TimeSpan.FromHours(1);
        await Refresh();

        (await Shadow()).LateSequence.Should().Be(LateCusipSequenceState.Held);
    }

    [Theory]
    [InlineData(nameof(CusipOneForOneShadow.Predecessor))]
    [InlineData(nameof(CusipOneForOneShadow.MarketExit))]
    [InlineData(nameof(CusipOneForOneShadow.OwnNumbers))]
    [InlineData(nameof(CusipOneForOneShadow.Solvency))]
    [InlineData(nameof(CusipOneForOneShadow.Holders))]
    [InlineData(nameof(CusipOneForOneShadow.LatePositions))]
    public async Task GetEvidenceWanted_OneTestDoesNotPass_LeavesThePairOut(string test)
    {
        await Refresh();
        foreach (var result in new[] { OneForOneTestResult.Failed, OneForOneTestResult.Unread })
        {
            await using (var context = fixture.CreateDbContext())
            {
                var row = await context.Set<CusipOneForOneShadow>().SingleAsync();
                context.Entry(row).Property(test).CurrentValue = result;
                await context.SaveChangesAsync();
            }

            (await Wanted()).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Refresh_NumberIsNoLongerRefusedSo_LeavesNoRecord()
    {
        await Refresh();
        await using (var context = fixture.CreateDbContext())
        {
            context.RemoveRange(context.Set<CusipSubjectFiling>());
            await context.SaveChangesAsync();
        }
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        (await Verdict()).Reason.Should().NotBe(CusipHandoverReason.OwnershipFilersNameOther);
        await using var after = fixture.CreateDbContext();
        (await after.Set<CusipOneForOneShadow>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("excerpt")]
    [InlineData("accession")]
    [InlineData("effective date")]
    [InlineData("validation")]
    [InlineData("long excerpt")]
    [InlineData("class")]
    [InlineData("last day")]
    public async Task Store_VerifiedReadingIsIncomplete_IsRefused(string missing)
    {
        var reading = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        if (missing == "excerpt")
            reading.Excerpt = " ";
        else if (missing == "accession")
            reading.AccessionNumber = null;
        else if (missing == "effective date")
            reading.EffectiveDate = null;
        else if (missing == "validation")
            reading.ValidatedAt = null;
        else if (missing == "class")
            reading.OldClassKey = null;
        else if (missing == "last day")
            reading.LastSettledOn = default;
        else
            reading.Excerpt = new string('a', CusipReorgExchangeEvidence.ExcerptLength + 1);

        var act = () => Store(reading);

        await act.Should().ThrowAsync<DomainValidationException>();
        await using var context = fixture.CreateDbContext();
        (await context.Set<CusipReorgExchangeEvidence>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(ReorgExchangeStatus.Unreadable)]
    [InlineData(ReorgExchangeStatus.Disputed)]
    public async Task Store_FilingCouldNotBeSettled_NeedsOnlyWhatItWasReadFor(
        ReorgExchangeStatus status
    )
    {
        var reading = Reading(status);
        (reading.Excerpt, reading.EffectiveDate, reading.ValidatedAt) = (null, null, null);
        (await Store(reading)).Status.Should().Be(status);

        // Without it the row could never count against an approval.
        reading.OldClassKey = null;
        var act = () => Store(reading);
        await act.Should().ThrowAsync<DomainValidationException>();
    }

    [Fact]
    public async Task Store_FilingIsReadAgain_KeepsOneRow()
    {
        var proposed = Reading(ReorgExchangeStatus.Proposed);
        proposed.Cusip = " 00000110a";
        await Store(proposed);
        var verified = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        verified.Cusip = "00000110A";
        verified.PredecessorCik = "1000002";
        await Store(verified);

        await using var context = fixture.CreateDbContext();
        var row = await context.Set<CusipReorgExchangeEvidence>().AsNoTracking().SingleAsync();
        (row.Cusip, row.PredecessorCik, row.Status)
            .Should()
            .Be(("00000110A", "1000002", ReorgExchangeStatus.VerifiedOneForOne));
    }

    [Theory]
    [InlineData(ReorgExchangeStatus.VerifiedOneForOne)]
    [InlineData(ReorgExchangeStatus.Distribution)]
    public async Task Refresh_FilingIsAboutAnotherRegistrant_LeavesThePairUnreadAndWanted(
        ReorgExchangeStatus status
    )
    {
        var reading = Reading(status);
        reading.PredecessorCik = "0001000003";
        await Store(reading);

        await Refresh();

        var row = await Shadow();
        (row.Exchange, row.VerifiedFilings, row.ContraryFilings)
            .Should()
            .Be((OneForOneTestResult.Unread, 0, 0));
        (await Wanted()).Should().Equal(_candidateId);
    }

    [Fact]
    public async Task Refresh_ContraryFilingIsAboutAnotherRegistrant_DoesNotFailAVerifiedPair()
    {
        await Store(Reading(ReorgExchangeStatus.VerifiedOneForOne));
        var other = Reading(ReorgExchangeStatus.Distribution);
        (other.PredecessorCik, other.AccessionNumber) = ("1000003", "0001000001-22-000010");
        await Store(other);

        await Refresh();

        (await Shadow()).Outcome.Should().Be(OneForOneOutcome.Admit);
        (await Wanted()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("class")]
    [InlineData("last day")]
    public async Task Refresh_TheNumberIsReadDifferentlySinceTheApproval_AsksForItAgain(
        string change
    )
    {
        await Store(Reading(ReorgExchangeStatus.VerifiedOneForOne));
        await Refresh();
        (await Shadow()).Outcome.Should().Be(OneForOneOutcome.Admit);
        await using (var context = fixture.CreateDbContext())
        {
            if (change == "class")
                (await context.Set<IssuerSecurityRegistration>().SingleAsync()).Title =
                    "Class A Common Stock";
            else
            {
                var last = Last.AddDays(1);
                (await context.Set<CusipHandoverCandidate>().SingleAsync()).LastSettledOn = last;
                (await context.Set<LateCusipSeries>().SingleAsync()).LastSettledOn = last;
                (
                    await context.Set<FailToDeliverCusipSpan>().SingleAsync(row => row.Cusip == Old)
                ).LastSettledOn = last;
            }
            await context.SaveChangesAsync();
        }
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        var row = await Shadow();
        (row.Exchange, row.Outcome)
            .Should()
            .Be((OneForOneTestResult.Unread, OneForOneOutcome.KeepGap));
        (await Wanted()).Should().Equal(_candidateId);
        (await Accessions()).Should().ContainSingle("a stale row stays, and decides nothing");

        var again = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        (again.OldClassKey, again.LastSettledOn) = (row.OldClassKey, row.LastSettledOn);
        await Store(again);
        (await Wanted()).Should().BeEmpty();
        _clock.Now += TimeSpan.FromDays(1);
        await Refresh();

        (await Shadow()).Outcome.Should().Be(OneForOneOutcome.Admit);
        (await Accessions()).Should().ContainSingle();
    }

    [Fact]
    public async Task Refresh_ACoverPageNowStatesTheClassFilersGave_KeepsTheApproval()
    {
        var registered = new IssuerSecurityRegistration
        {
            EquityIssuerId = _issuerId,
            TradingSymbol = "CO",
            Title = "Common Stock",
            AccessionNumber = "0001000001-23-000002",
            FiledDate = new(2023, 3, 1),
        };
        await using (var context = fixture.CreateDbContext())
        {
            context.RemoveRange(context.Set<IssuerSecurityRegistration>());
            foreach (var number in Enumerable.Range(1, 5))
            {
                var holder = new InstitutionalHolder { Cik = $"90{number}", Name = "Filer" };
                context.AddRange(
                    holder,
                    new InstitutionalHolding
                    {
                        EquityIssuerId = _issuerId,
                        InstitutionalHolderId = holder.Id,
                        AccessionNumber = $"0000000090-23-00000{number}",
                        Cusip = Main,
                        TitleOfClass = "COM",
                        ReportDate = OwnFirst,
                        FilingDate = OwnFirst.AddDays(40),
                        FilingType = FilingType.Form13F,
                        Shares = 100,
                    }
                );
            }
            await context.SaveChangesAsync();
        }
        await Store(Reading(ReorgExchangeStatus.VerifiedOneForOne));
        await Refresh();
        (await Verdict()).MainClass.Should().Be("common (filers)");
        (await Shadow()).Outcome.Should().Be(OneForOneOutcome.Admit);
        await using (var context = fixture.CreateDbContext())
        {
            context.Add(registered);
            await context.SaveChangesAsync();
        }
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        (await Verdict()).MainClass.Should().Be("common (12b)");
        (await Shadow()).Outcome.Should().Be(OneForOneOutcome.Admit);
        (await Wanted()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_TheClassIsNotKnownInFull_CountsNothingAndAsksForNothing()
    {
        await using (var context = fixture.CreateDbContext())
        {
            (await context.Set<IssuerSecurityRegistration>().SingleAsync()).Title =
                "Non-Voting Common Stock";
            var row = Reading(ReorgExchangeStatus.VerifiedOneForOne);
            row.OldClassKey = null;
            context.Add(row);
            await context.SaveChangesAsync();
        }

        await Refresh();

        var shadow = await Shadow();
        (shadow.OldClassKey, shadow.Exchange).Should().Be((null, OneForOneTestResult.Unread));
        (await Wanted()).Should().BeEmpty();
    }

    // The query in the database and the rule in the pass have to say the same of every row.
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("no class", true)]
    [InlineData("a class with a letter", true)]
    [InlineData("a receipt", true)]
    [InlineData("another kind", true)]
    [InlineData("another day", true)]
    [InlineData("another registrant", true)]
    [InlineData("an old reader", true)]
    public async Task GetEvidenceWanted_AVerifiedRowWasReadForSomethingElse_StillAsks(
        string change,
        bool isWanted
    )
    {
        _worker.ReorgExchangeReaderFloor = 1;
        await using (var context = fixture.CreateDbContext())
        {
            var row = Reading(ReorgExchangeStatus.VerifiedOneForOne);
            row.PredecessorCik = change == "another registrant" ? "1000003" : "1000002";
            row.OldClassKey = change switch
            {
                "no class" => null,
                "a class with a letter" => "CommonShares|A|share",
                "a receipt" => "CommonShares||receipt",
                "another kind" => "PreferredShares||share",
                _ => Class,
            };
            if (change == "another day")
                row.LastSettledOn = Last.AddDays(-1);
            else if (change == "an old reader")
                row.ReaderVersion = 0;
            context.Add(row);
            await context.SaveChangesAsync();
        }

        await Refresh();

        (await Wanted()).Any().Should().Be(isWanted);
        (await Shadow())
            .Exchange.Should()
            .Be(isWanted ? OneForOneTestResult.Unread : OneForOneTestResult.Passed);
    }

    [Fact]
    public async Task Refresh_Judged_StampsItsOwnCompletionEvenWhenNothingChanged()
    {
        await Refresh();
        (await StampedAt()).Should().Be(_clock.Now);
        var written = await Version();
        _clock.Now += TimeSpan.FromDays(1);

        await Refresh();

        (await StampedAt()).Should().Be(_clock.Now);
        (await Version()).Should().Be(written);

        var last = _clock.Now;
        _clock.Now += TimeSpan.FromHours(1);
        await Refresh();
        (await StampedAt()).Should().Be(last, "the pass was not due, so nothing was judged");
    }

    [Fact]
    public async Task Refresh_TheStampCannotBeStored_KeepsTheShadowAndTheVerdictPass()
    {
        _isStampFailing = true;

        await Refresh();

        (await StampedAt()).Should().BeNull();
        (await Shadow()).JudgedAt.Should().Be(_clock.Now.UtcDateTime);
        await using (var context = fixture.CreateDbContext())
        {
            (
                await context
                    .Set<BackfillState>()
                    .SingleAsync(row => row.Name == CusipCandidateVerdictService.StateName)
            )
                .Floor.Should()
                .Be(_clock.Now.UtcDateTime);
            (await context.Set<Error>().SingleAsync())
                .Context.Should()
                .Be("CusipEvidence.OneForOneShadowStamp");
        }

        _isStampFailing = false;
        _clock.Now += TimeSpan.FromDays(1);
        await Refresh();
        (await StampedAt()).Should().Be(_clock.Now);
    }

    [Fact]
    public async Task Refresh_OneFilingOfAVerifiedPairIsUnreadable_FailsTheExchangeAlone()
    {
        await Store(Reading(ReorgExchangeStatus.VerifiedOneForOne));
        var unreadable = Reading(ReorgExchangeStatus.Unreadable);
        unreadable.AccessionNumber = "0001000001-22-000010";
        await Store(unreadable);

        await Refresh();

        var row = await Shadow();
        Tests(row).Count(test => test != OneForOneTestResult.Passed).Should().Be(1);
        (row.Exchange, row.Outcome)
            .Should()
            .Be((OneForOneTestResult.Failed, OneForOneOutcome.KeepGap));
        (row.VerifiedFilings, row.ContraryFilings, row.UnreadableFilings).Should().Be((1, 0, 1));
    }

    [Theory]
    [InlineData(2, OneForOneTestResult.Unread, true)]
    [InlineData(1, OneForOneTestResult.Passed, false)]
    public async Task Refresh_ReaderIsOlderThanTheFloor_CountsAsUnreadAndKeepsTheRow(
        int floor,
        OneForOneTestResult expected,
        bool isWanted
    )
    {
        await Store(Reading(ReorgExchangeStatus.VerifiedOneForOne));
        _worker.ReorgExchangeReaderFloor = floor;

        await Refresh();

        (await Shadow()).Exchange.Should().Be(expected);
        (await Wanted()).Any().Should().Be(isWanted);
        (await Accessions()).Should().ContainSingle();
    }

    [Fact]
    public async Task ReplaceForPair_NewReadings_AreAllThatIsStoredOfThePair()
    {
        var kept = await Store(Reading(ReorgExchangeStatus.Proposed));
        var gone = Reading(ReorgExchangeStatus.Distribution);
        gone.AccessionNumber = "0001000001-22-000010";
        await Store(gone);
        var ofAnotherNumber = Reading(ReorgExchangeStatus.Proposed);
        ofAnotherNumber.Cusip = Main;
        await Store(ofAnotherNumber);
        var added = Reading(ReorgExchangeStatus.NotOneForOne);
        added.AccessionNumber = "0001000001-22-000011";

        await Replace(Reading(ReorgExchangeStatus.VerifiedOneForOne), added);

        await using (var context = fixture.CreateDbContext())
        {
            var rows = await context
                .Set<CusipReorgExchangeEvidence>()
                .AsNoTracking()
                .Where(row => row.Cusip == Old)
                .OrderBy(row => row.AccessionNumber)
                .ToListAsync();
            rows.Select(row => (row.AccessionNumber, row.Status))
                .Should()
                .Equal(
                    (kept.AccessionNumber, ReorgExchangeStatus.VerifiedOneForOne),
                    (added.AccessionNumber, ReorgExchangeStatus.NotOneForOne)
                );
            rows[0].Id.Should().Be(kept.Id);
        }

        await Replace();

        await using var after = fixture.CreateDbContext();
        (await after.Set<CusipReorgExchangeEvidence>().AsNoTracking().SingleAsync())
            .Cusip.Should()
            .Be(Main);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("another issuer")]
    [InlineData("another number")]
    [InlineData("another registrant")]
    [InlineData("the same filing twice")]
    [InlineData("another class")]
    [InlineData("another last day")]
    [InlineData("a malformed class")]
    public async Task ReplaceForPair_OneReadingIsInvalid_ChangesNothing(string fault)
    {
        await Store(Reading(ReorgExchangeStatus.Proposed));
        var valid = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        valid.AccessionNumber = "0001000001-22-000010";
        var invalid = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        invalid.AccessionNumber = "0001000001-22-000011";
        if (fault == "incomplete")
            invalid.Excerpt = null;
        else if (fault == "another issuer")
            invalid.EquityIssuerId = Guid.NewGuid();
        else if (fault == "another number")
            invalid.Cusip = Main;
        else if (fault == "another registrant")
            invalid.PredecessorCik = "1000003";
        else if (fault == "another class")
            invalid.OldClassKey = "CommonShares|A|share";
        else if (fault == "another last day")
            invalid.LastSettledOn = Last.AddDays(-1);
        else if (fault == "a malformed class")
            invalid.OldClassKey = "common (12b)";
        else
            invalid.AccessionNumber = valid.AccessionNumber;

        var act = () => Replace(valid, invalid);

        await act.Should().ThrowAsync<DomainValidationException>();
        await AssertUnchanged();
    }

    [Fact]
    public async Task ReplaceForPair_TheDatabaseRefusesOneRow_KeepsTheRowsBefore()
    {
        await Store(Reading(ReorgExchangeStatus.Proposed));
        var added = Reading(ReorgExchangeStatus.VerifiedOneForOne);
        added.AccessionNumber = "0001000001-22-000010";
        // Longer than its column, which only the database checks.
        added.Form = new string('a', 33);

        var act = () => Replace(added);

        await act.Should().ThrowAsync<DbUpdateException>();
        await AssertUnchanged();
    }

    // The notice

    [Fact]
    public async Task GetNotice_EarlierQuartersAreTheOtherRegistrants_CountsThem()
    {
        await Refresh();

        (await Notice()).Should().Be(new RegistrantGapNotice("CO", OwnFirst, 2));
    }

    // The issuer's own holders start two quarter-ends after the change here, so late reports of the old
    // number fall before them; the seed has reports at 30 June and 30 September 2022.
    [Theory]
    // 2021-12-31 is the last quarter-end under the earlier symbol.
    [InlineData("traded under another symbol before", "2021-12-31", 2)]
    [InlineData("traded under another symbol before", "2022-03-31", 3)]
    [InlineData("traded under another symbol before", "2017-12-31", 2)]
    [InlineData("always under the ticker", "2021-12-31", 3)]
    [InlineData("always under the ticker", "2017-12-31", 2)]
    [InlineData("always under the ticker", "2023-03-31", 2)]
    public async Task GetNotice_NumberReportedOutsideItsTimeUnderTheTicker_IsNotCounted(
        string history,
        string reported,
        int expected
    )
    {
        await Refresh();
        await using (var context = fixture.CreateDbContext())
        {
            await context
                .Set<InstitutionalHolding>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.ReportDate, new DateOnly(2023, 6, 30))
                );
            if (history == "traded under another symbol before")
            {
                await context
                    .Set<FailToDeliverCusipSpan>()
                    .Where(row => row.Cusip == Old)
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(row => row.FirstSettledOn, new DateOnly(2022, 2, 1))
                    );
                var earlier = Span(Old, new(2018, 1, 2), new(2022, 1, 20));
                earlier.Symbol = "PRIOR";
                context.Add(earlier);
            }
            context.Add(
                Filed(
                    "0000000073-24-000001",
                    DateOnly.Parse(reported, CultureInfo.InvariantCulture)
                )
            );
            await context.SaveChangesAsync();
        }

        (await Notice()).Should().Be(new RegistrantGapNotice("CO", new(2023, 6, 30), expected));
    }

    [Theory]
    [InlineData("no earlier quarter")]
    [InlineData("one witness alone")]
    [InlineData("recorded verdict")]
    [InlineData("alias")]
    [InlineData("closed")]
    [InlineData("earlier rule")]
    [InlineData("another symbol")]
    [InlineData("no holders of its own")]
    public async Task GetNotice_NothingIsSureToBeAnothers_SaysNothing(string change)
    {
        await Refresh();
        await using (var context = fixture.CreateDbContext())
        {
            if (change == "no earlier quarter")
                context.RemoveRange(
                    context.Set<CusipArchiveFiling>().Where(row => row.ReportDate < OwnFirst)
                );
            else if (change == "one witness alone")
                context.Remove(await context.Set<CusipSubjectFiling>().FirstAsync());
            else if (change == "recorded verdict")
                context.Add(
                    new CusipHandoverVerdict
                    {
                        EquityIssuerId = _issuerId,
                        ListedTicker = "CO",
                        Cusip = Old,
                        Verdict = CusipHandoverOutcome.Proven,
                    }
                );
            else if (change == "alias")
                context.Add(new EquityIssuerCusipAlias { EquityIssuerId = _issuerId, Cusip = Old });
            else if (change == "closed")
                (await context.Set<CusipHandoverCandidate>().SingleAsync()).ClosedOn = new(
                    2026,
                    12,
                    1
                );
            else if (change == "earlier rule")
                (await context.Set<CusipCandidateVerdict>().SingleAsync()).RuleVersion--;
            else if (change == "another symbol")
                (await context.Set<CusipHandoverCandidate>().SingleAsync()).Symbol = "XX";
            else
                context.RemoveRange(context.Set<InstitutionalHolding>());
            await context.SaveChangesAsync();
        }

        (await Notice()).Should().BeNull();
    }

    [Fact]
    public async Task GetNotice_ShadowWasNeverJudged_ReadsTheVerdictAlone()
    {
        await Refresh();
        await using (var context = fixture.CreateDbContext())
            await context.Set<CusipOneForOneShadow>().ExecuteDeleteAsync();

        (await Notice()).AffectedQuarters.Should().Be(2);
    }

    private async Task Seed()
    {
        await using var context = fixture.CreateDbContext();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CO",
            Name: "Company",
            Cik: OwnCik,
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
            QuarterBefore = new(2022, 9, 30),
            QuarterAfter = new(2022, 12, 31),
            ComparedCusips = [Main],
        };
        _candidateId = candidate.Id;
        var series = new LateCusipSeries
        {
            EquityIssuerId = issuer.Id,
            Cusip = Old,
            IsActive = true,
            LastSettledOn = Last,
            ChainCusips = [Main],
            ChainStartsOn = [Last.AddDays(1)],
            ChainStatus = LateCusipChainStatus.Complete,
        };
        var holder = new InstitutionalHolder { Cik = "71", Name = "Filer" };
        context.AddRange(
            issuer,
            candidate,
            series,
            holder,
            new LateCusipQuarter
            {
                SeriesId = series.Id,
                ReportDate = new(2022, 12, 31),
                RuleVersion = LateCusipRule.Version,
            },
            Span(Old, new(2018, 1, 2), Last),
            Span(Main, Last.AddDays(1), new(2026, 11, 30)),
            new IssuerSecurityRegistration
            {
                EquityIssuerId = issuer.Id,
                TradingSymbol = "CO",
                Title = "Common Stock",
                AccessionNumber = "0001000001-23-000001",
                FiledDate = new(2023, 3, 1),
            },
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
                QuarterBefore = new(2022, 9, 30),
                QuarterAfter = new(2022, 12, 31),
                ComparedFrom = new(2022, 3, 31),
                Before = 25,
                After = 25,
                Common = 20,
                SameCount = 10,
                RuleVersion = HolderContinuity.Version,
                ComputedAt = _clock.Now.UtcDateTime.AddDays(-2),
                ArchivesReadThrough = new(2026, 11, 30),
            },
            Filed("0000000071-22-000011", new(2022, 6, 30)),
            Filed("0000000072-22-000011", new(2022, 6, 30)),
            Filed("0000000071-22-000012", new(2022, 9, 30)),
            // A filer that keeps the old number reports it beside the issuer's own holders.
            Filed("0000000071-23-000011", OwnFirst),
            new InstitutionalHolding
            {
                EquityIssuerId = issuer.Id,
                InstitutionalHolderId = holder.Id,
                AccessionNumber = "0000000071-23-000011",
                Cusip = Main,
                ReportDate = OwnFirst,
                FilingDate = OwnFirst.AddDays(40),
                FilingType = FilingType.Form13F,
                Shares = 100,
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

    private static FailToDeliverCusipSpan Span(string cusip, DateOnly first, DateOnly last) =>
        new()
        {
            Cusip = cusip,
            Symbol = "CO",
            FirstSettledOn = first,
            LastSettledOn = last,
        };

    private static CusipArchiveFiling Filed(string accession, DateOnly quarter) =>
        new()
        {
            Cusip = Old,
            AccessionNumber = accession,
            FilerCik = accession[8..10],
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            PositionsRead = true,
            Shares = 100,
        };

    private static CusipSubjectFiling Hit(string accession, string filer) =>
        new()
        {
            Cusip = Old,
            AccessionNumber = accession,
            FilingDate = new(2022, 2, 1),
            Form = "SC 13G",
            Ciks = ["1000002", filer],
        };

    private CusipReorgExchangeEvidence Reading(ReorgExchangeStatus status) =>
        new()
        {
            EquityIssuerId = _issuerId,
            Cusip = Old,
            PredecessorCik = OldCik,
            OldClassKey = Class,
            LastSettledOn = Last,
            AccessionNumber = "0001000001-22-000009",
            Form = "8-K",
            FiledDate = Last,
            Excerpt = "Each share was exchanged for one share of the Company.",
            Parties = "Old Company and Company",
            ShareClasses = "Common stock",
            EffectiveDate = Last,
            Status = status,
            ReaderVersion = 1,
            ValidatedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        };

    // The earlier registrant's list ends with a Form 25; the issuer's own has nothing to say.
    private void Answer() =>
        _edgar
            .GetCompanyFilings(default, default, default, default)
            .ReturnsForAnyArgs(call =>
                call.ArgAt<string>(0)?.TrimStart('0') == "1000002"
                    ? [new FilingData { Form = "25-NSE", FilingDate = Last.AddDays(1) }]
                    : new List<FilingData>()
            );

    private static OneForOneTestResult[] Tests(CusipOneForOneShadow row) =>
        [
            row.Predecessor,
            row.MarketExit,
            row.OwnNumbers,
            row.Solvency,
            row.Holders,
            row.LatePositions,
            row.Exchange,
        ];

    private Task Refresh(CancellationToken cancellationToken = default) =>
        Scoped<CusipCandidateVerdictService, bool>(async service =>
        {
            await service.Refresh(cancellationToken);
            return true;
        });

    private Task<CusipReorgExchangeEvidence> Store(CusipReorgExchangeEvidence reading) =>
        Scoped<CusipReorgExchangeEvidenceManager, CusipReorgExchangeEvidence>(manager =>
            manager.Store(reading)
        );

    private Task Replace(params CusipReorgExchangeEvidence[] readings) =>
        Scoped<CusipReorgExchangeEvidenceManager, bool>(async manager =>
        {
            await manager.ReplaceForPair(_issuerId, Old, OldCik, readings);
            return true;
        });

    private async Task AssertUnchanged()
    {
        await using var context = fixture.CreateDbContext();
        var row = await context.Set<CusipReorgExchangeEvidence>().AsNoTracking().SingleAsync();
        (row.AccessionNumber, row.Status)
            .Should()
            .Be(("0001000001-22-000009", ReorgExchangeStatus.Proposed));
    }

    private async Task<DateTimeOffset?> StampedAt() =>
        await Scoped<WorkerCycleRepository, DateTimeOffset?>(cycles =>
            cycles.GetCompletedAt(CusipOneForOneShadowRepository.RefreshCycle)
        );

    private async Task<List<string>> Accessions()
    {
        await using var context = fixture.CreateDbContext();
        return await context
            .Set<CusipReorgExchangeEvidence>()
            .Select(row => row.AccessionNumber)
            .ToListAsync();
    }

    private Task<RegistrantGapNotice> Notice() =>
        Scoped<RegistrantGapReader, RegistrantGapNotice>(reader => reader.GetNotice(_issuerId));

    private Task<List<Guid>> Wanted() =>
        Scoped<CusipOneForOneShadowRepository, List<Guid>>(repository =>
            repository
                .GetEvidenceWanted(_worker.ReorgExchangeReaderFloor)
                .Select(row => row.CandidateId)
                .ToListAsync()
        );

    private async Task<TResult> Scoped<T, TResult>(Func<T, Task<TResult>> run)
    {
        await using var scope = _services.CreateAsyncScope();
        return await run(scope.ServiceProvider.GetRequiredService<T>());
    }

    private async Task<CusipOneForOneShadow> Shadow()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipOneForOneShadow>().AsNoTracking().SingleAsync();
    }

    private async Task<CusipCandidateVerdict> Verdict()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<CusipCandidateVerdict>().AsNoTracking().SingleAsync();
    }

    // The transaction that last wrote the row: an update to the same values would move it too.
    private async Task<string> Version()
    {
        await using var context = fixture.CreateDbContext();
        return await context
            .Database.SqlQuery<string>(
                $"""SELECT xmin::text AS "Value" FROM "CusipOneForOneShadow" """
            )
            .SingleAsync();
    }

    // Not a repository of its own: the hosts under test register every repository they find loaded.
    private sealed class FailingSaves<T>(Func<bool> isFailing) : SaveChangesInterceptor
        where T : class
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) =>
            isFailing() && eventData.Context.ChangeTracker.Entries<T>().Any()
                ? throw new DbUpdateException("down")
                : ValueTask.FromResult(result);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
