using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.BusinessLogic.Merge;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

public partial class LateCusipQuarterServiceTests
{
    [Theory]
    [InlineData("gone")]
    [InlineData("withdrawn")]
    [InlineData("refused")]
    [InlineData("no documentary proof")]
    public async Task Refresh_ConvertedAliasLosesProof_WithdrawsDecisionsOnce(string change)
    {
        await SeedAlias(50m);
        await Refresh();
        var before = await OnlySeries();
        (await Rows()).Should().ContainSingle();
        await Edit(async context =>
        {
            var verdict = await context.Set<CusipHandoverVerdict>().SingleAsync();
            if (change == "gone")
                context.Remove(verdict);
            else if (change == "withdrawn")
                verdict.WithdrawalProof = CusipWithdrawalProof.LaterUser;
            else if (change == "refused")
                verdict.Verdict = CusipHandoverOutcome.Refused;
            else
                verdict.ProofKind = null;
        });

        await Refresh();

        var after = await OnlySeries();
        (after.ChainStatus, after.DecisionVersion).Should().Be((LateCusipChainStatus.Unproven, 2L));
        after.ChainCusips.Should().Equal(before.ChainCusips);
        after.ChainStartsOn.Should().Equal(before.ChainStartsOn);
        (await Rows()).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromDays(1));
        await Refresh();
        (await OnlySeries()).Should().BeEquivalentTo(after);
    }

    [Fact]
    public async Task Refresh_CandidateBecomesAliasWithoutVerdict_StoredChainIsNotProof()
    {
        await Seed(50m);
        await Refresh();
        var before = await OnlySeries();
        await Add(Alias(before.EquityIssuerId, CusipHandoverProof.OwnRecord));

        await Refresh();

        var after = await OnlySeries();
        after.IsConverted.Should().BeTrue();
        after.ChainStatus.Should().Be(LateCusipChainStatus.Unproven);
        after.ChainCusips.Should().Equal(Next);
        (await Rows()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_NoSourceDatesTheOldNumber_CountsTheGapWithoutMakingUpADay()
    {
        await SeedAlias(50m);
        await Edit(async context =>
        {
            (await context.Set<EquityIssuerCusipAlias>().SingleAsync()).LastSettledOn = null;
            await context
                .Set<FailToDeliverCusipSpan>()
                .Where(row => row.Cusip == Old)
                .ExecuteDeleteAsync();
        });

        var log = await RefreshAndLog();

        var series = await OnlySeries();
        (series.IsActive, series.IsConverted, series.ChainStatus)
            .Should()
            .Be((true, true, LateCusipChainStatus.Gap));
        series.LastSettledOn.Should().BeNull();
        series.QuarterBefore.Should().BeNull();
        series.QuarterAfter.Should().BeNull();
        series.StopsBefore.Should().BeNull();
        log.Should().Contain("1 with a gap");
        (await Rows()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_VerdictChangesTheOldNumbersLastDay_DisputesTheChainOnce()
    {
        await SeedAlias(50m);
        await Refresh();
        await Edit(async context =>
            (await context.Set<CusipHandoverVerdict>().SingleAsync()).LastSettledOn =
                OldLast.AddDays(-1)
        );

        await Refresh();

        var series = await OnlySeries();
        (series.ChainStatus, series.DecisionVersion)
            .Should()
            .Be((LateCusipChainStatus.Disputed, 2L));
        series.LastSettledOn.Should().Be(OldLast);
        (await Rows()).Should().BeEmpty();
        _clock.Advance(TimeSpan.FromDays(1));
        await Refresh();
        (await OnlySeries()).Should().BeEquivalentTo(series);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_VerdictGoesWithRetiredIssuer_WithdrawsDecisionsInTheMerge(
        bool collision
    )
    {
        await SeedAlias(50m);
        await Refresh();
        var before = await OnlySeries();
        var survivor = EquityIssuerSeed.Create(Ticker: "NEW", Name: "Survivor");
        var evidence = new EquityDirectorySourceRecord
        {
            Source = "gleif-isin",
            SourceRecordKey = "KYG017191142",
            PayloadHash = Guid.NewGuid().ToString("N"),
            PayloadJson = "{}",
        };
        await Add(survivor);
        await Add(evidence);
        if (collision)
        {
            var number = LateCusipCandidate.After(Old, OldLast, [new(Next, NextFirst)]);
            await Add(Candidate(survivor.Id, number));
            await Refresh();
        }
        var kept = (await Series()).Single(row =>
            row.EquityIssuerId == (collision ? survivor.Id : _issuerId)
        );
        (await Rows()).Should().HaveCount(collision ? 2 : 1);

        async Task Merge(bool execute)
        {
            await using var context = fixture.CreateDbContext();
            var manager = new EquityIssuerMergeManager(
                context,
                new EquityIssuerRepository(context),
                []
            );
            var report = await manager.Merge(
                new EquityIssuerMergeRequest
                {
                    RetiredIssuerId = before.EquityIssuerId,
                    SurvivingIssuerId = survivor.Id,
                    EvidenceKind = "gleif-related-isin",
                    EvidenceSourceRecordIds = [evidence.Id],
                    MergedBy = "operator@example.org",
                    Execute = execute,
                }
            );
            report.Refusals.Should().BeEmpty();
            report.Executed.Should().Be(execute);
        }

        await Merge(execute: false);
        (await Rows()).Should().HaveCount(collision ? 2 : 1);
        (await Series()).Should().OnlyContain(row => row.DecisionVersion == 1);
        await Merge(execute: true);

        var moved = await OnlySeries();
        (moved.Id, moved.EquityIssuerId, moved.DecisionVersion)
            .Should()
            .Be((kept.Id, survivor.Id, 2L));
        (moved.IsConverted, moved.ChainStatus).Should().Be((true, LateCusipChainStatus.Unproven));
        (await Rows()).Should().BeEmpty();
        await Refresh();
        (await OnlySeries()).Should().BeEquivalentTo(moved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_UncoveredCandidate_RemovesDecisionsAndAdvancesOnce(bool reopen)
    {
        await Seed(50m, 100m);
        await Refresh();
        (await Rows()).Should().HaveCount(2);
        if (reopen)
        {
            await Change(row => row.ClosedOn = new(2025, 6, 1));
            await Refresh();
            (await Rows()).Should().HaveCount(2);
            (await OnlySeries()).DecisionVersion.Should().Be(2);
        }
        await Change(row =>
        {
            row.ClosedOn = null;
            row.RuleVersion = 1;
        });

        await Refresh();

        (await Rows()).Should().BeEmpty();
        var series = await OnlySeries();
        (series.IsActive, series.DecisionVersion).Should().Be((false, reopen ? 3L : 2L));
        _clock.Advance(TimeSpan.FromDays(1));
        await Refresh();
        (await OnlySeries()).DecisionVersion.Should().Be(series.DecisionVersion);
    }

    [Fact]
    public async Task Refresh_ReopenedCandidateClosesBeforeTheLock_KeepsTheDecisions()
    {
        await Seed(50m);
        await Refresh();
        await Change(row => row.ClosedOn = new(2025, 6, 1));
        await Refresh();
        await Change(row =>
        {
            row.ClosedOn = null;
            row.RuleVersion = 1;
        });
        await using var context = fixture.CreateDbContext(options =>
            options.AddInterceptors(
                new BeforeLock(() => Change(row => row.ClosedOn = new(2025, 6, 2)))
            )
        );

        await Service(context).Refresh(CancellationToken.None);

        (await context.Set<CusipHandoverCandidate>().SingleAsync())
            .ClosedOn.Should()
            .Be(new DateOnly(2025, 6, 2));
        (await Rows()).Should().ContainSingle();
        (await OnlySeries()).DecisionVersion.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_OpenCandidateBecomesMain_EndsTheWatchInTheWrite(bool sameNumber)
    {
        await Seed(50m);
        await Refresh();
        var before = await OnlySeries();
        await using (var context = fixture.CreateDbContext())
        {
            var issuers = new EquityIssuerRepository(context);
            var manager = new EquityIdentityManager(issuers, Substitute.For<IBus>());
            if (sameNumber)
            {
                await Add(
                    new EquityListingCusipEvidence
                    {
                        EquityIssuerId = before.EquityIssuerId,
                        ListedTicker = "OLD",
                        Cusip = Old,
                    }
                );
                var proof = new ProvenPredecessor(
                    "OLD",
                    Old,
                    new(2018, 1, 2),
                    OldLast,
                    CusipHandoverProof.SameNumber,
                    null,
                    null
                );
                var result = await manager.ConvertProvenPredecessors(
                    before.EquityIssuerId,
                    CusipHandoverRule.Version,
                    _ => Task.FromResult<IReadOnlyList<ProvenPredecessor>>([proof])
                );
                result.Should().Be(PredecessorConversionResult.Converted);
            }
            else
                (await manager.SetCusip(await issuers.Get(before.EquityIssuerId), Old))
                    .Should()
                    .BeTrue();
            (await context.Set<EquitySecurity>().AsNoTracking().SingleAsync())
                .Cusip.Should()
                .Be(Old);
        }

        var after = await OnlySeries();
        (after.IsActive, after.IsConverted, after.DecisionVersion).Should().Be((false, false, 2L));
        await AddQuarter(Quarters[1], 100m);
        await Refresh();
        (await OnlySeries()).Should().BeEquivalentTo(after);
        (await Rows()).Should().ContainSingle().Which.ReportDate.Should().Be(Quarters[0]);
    }

    [Fact]
    public async Task Refresh_CurrentMainIsStillOffered_DoesNotStartAWatch()
    {
        await Seed(50m);
        await Edit(async context =>
            (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Old
        );

        var log = await RefreshAndLog();

        log.Should().Contain("0 numbers watched");
        (await Series()).Should().BeEmpty();
    }
}
