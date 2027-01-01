using System.Data.Common;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;

namespace Equibles.IntegrationTests.CommonStocks;

/// <summary>What an identity write does to the watch on the numbers it moves, in its own transaction.</summary>
[Collection(ParadeDbCollection.Name)]
public class LateCusipSeriesIdentityTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Old = "000001100";
    private const string Middle = "000005100";
    private const string Main = "000009100";
    private static readonly DateOnly OldLast = new(2024, 2, 15);
    private static readonly DateOnly MainFirst = new(2024, 2, 16);

    private EquityIssuer _issuer;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CO",
            Name: "Company",
            Cusip: Main
        );
        await Add(_issuer, Claim(Old));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Convert_CallerHasNoChain_LeavesItToTheQuarterPass()
    {
        (await Convert(Proven(Old))).Should().Be(PredecessorConversionResult.Converted);

        var series = await Series(Old);
        series.ChainStatus.Should().Be(LateCusipChainStatus.Gap);
        series.ChainCusips.Should().Equal(Main);
        series.StopsBefore.Should().Be(new DateOnly(2024, 3, 31));
    }

    [Theory]
    [InlineData("the verdict's", LateCusipChainStatus.Complete)]
    [InlineData("another", LateCusipChainStatus.Disputed)]
    [InlineData("one short of the main number", LateCusipChainStatus.Gap)]
    public async Task Convert_CallerHasAChain_IsStoredWithWhatItProves(
        string chain,
        LateCusipChainStatus status
    )
    {
        var proven = Proven(Old) with
        {
            NextCusip = chain == "one short of the main number" ? Middle : Main,
            Chain = [new(chain == "the verdict's" ? Main : Middle, MainFirst)],
        };

        await Convert(proven);

        (await Series(Old)).ChainStatus.Should().Be(status);
    }

    [Fact]
    public async Task Convert_NumberWasWatchedAsACandidate_KeepsItsRowAndItsChain()
    {
        var watched = Watched(Old);
        watched.IsConverted = false;
        watched.StopsBefore = new(2026, 9, 30);
        await Add(watched);

        await Convert(Proven(Old));

        var series = await Series(Old);
        series.Id.Should().Be(watched.Id);
        (series.IsActive, series.IsConverted, series.DecisionVersion).Should().Be((true, true, 2L));
        series.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        series.StopsBefore.Should().Be(new DateOnly(2026, 9, 30), "what was read still counts");
    }

    // As a candidate the number was followed through numbers only offered to the issuer. The conversion's
    // walk passes through none of those, and nobody checks the one in between, which another issuer took.
    [Fact]
    public async Task Convert_StoredChainRunsThroughAnotherIssuersNumber_IsAGapWithoutDecisions()
    {
        const string third = "000007100";
        var watched = Watched(Old);
        watched.IsConverted = false;
        watched.ChainCusips = [Middle, third, Main];
        watched.ChainStartsOn = [MainFirst, new(2024, 6, 3), new(2024, 9, 2)];
        await Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "OTHER",
                Name: "Other",
                Cusip: third
            ),
            watched,
            new LateCusipQuarter { SeriesId = watched.Id, ReportDate = new(2024, 6, 30) }
        );

        (await Convert(Proven(Old) with { NextCusip = Middle }))
            .Should()
            .Be(PredecessorConversionResult.Converted);

        var series = await Series(Old);
        series.ChainStatus.Should().Be(LateCusipChainStatus.Gap);
        series.ChainCusips.Should().Equal(Middle, third, Main);
        series.StopsBefore.Should().Be(new DateOnly(2024, 3, 31));
        await using var context = fixture.CreateDbContext();
        (await context.Set<LateCusipQuarter>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("old last day")]
    [InlineData("later start day")]
    public async Task Convert_StoredDatesDisagree_RetainsTheChainAsDisputed(string difference)
    {
        var watched = Watched(Old);
        watched.IsConverted = false;
        watched.ChainCusips = [Middle, Main];
        watched.ChainStartsOn = [MainFirst, new(2024, 6, 30)];
        await Add(
            watched,
            new LateCusipQuarter { SeriesId = watched.Id, ReportDate = new(2024, 6, 30) }
        );
        var proven = Proven(Old) with
        {
            LastSettledOn = difference == "old last day" ? OldLast.AddDays(-1) : OldLast,
            NextCusip = Middle,
            Chain =
            [
                new(Middle, MainFirst),
                new(Main, difference == "later start day" ? new(2024, 7, 1) : new(2024, 6, 30)),
            ],
        };

        await Convert(proven);

        var series = await Series(Old);
        (series.ChainStatus, series.DecisionVersion)
            .Should()
            .Be((LateCusipChainStatus.Disputed, 2L));
        series.ChainStartsOn.Should().Equal(watched.ChainStartsOn);
        series.LastSettledOn.Should().Be(OldLast);
        await using var context = fixture.CreateDbContext();
        (await context.Set<LateCusipQuarter>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Convert_UndatedNumber_StagesAGapInTheTransaction()
    {
        await Convert(Proven(Old) with { LastSettledOn = null, Chain = [new(Main, MainFirst)] });

        var series = await Series(Old);
        series.Should().NotBeNull();
        (series.IsActive, series.ChainStatus).Should().Be((true, LateCusipChainStatus.Gap));
        series.LastSettledOn.Should().BeNull();
        series.QuarterBefore.Should().BeNull();
        series.QuarterAfter.Should().BeNull();
        series.StopsBefore.Should().BeNull();
    }

    [Theory]
    [InlineData("a later number is refused")]
    [InlineData("the commit fails")]
    public async Task Convert_RollsBack_LeavesNoSeriesAndNoOtherVersion(string failure)
    {
        await Add(Claim(Middle), Watched(Middle));
        if (failure == "a later number is refused")
            (await Convert(Proven(Middle), Proven(Old), Proven("000007100")))
                .Should()
                .Be(PredecessorConversionResult.Gone);
        else
        {
            await using var context = fixture.CreateDbContext(options =>
                options.AddInterceptors(new FailingCommit())
            );
            var convert = () => Convert(context, Proven(Middle), Proven(Old));
            await convert.Should().ThrowAsync<InvalidOperationException>();
        }

        (await Series(Old)).Should().BeNull();
        (await Series(Middle)).DecisionVersion.Should().Be(1);
    }

    [Fact]
    public async Task Convert_MainShareTradedUnderTheNumberAllAlong_EndsTheWatch()
    {
        await Add(Watched(Old));

        await Convert(Proven(Old) with { Proof = CusipHandoverProof.SameNumber });

        var series = await Series(Old);
        (series.IsActive, series.IsConverted, series.DecisionVersion)
            .Should()
            .Be((false, false, 2L));
    }

    [Fact]
    public async Task SetCusip_AnotherMainNumber_AdvancesTheIssuersWatchedNumbers()
    {
        await Convert(Proven(Old));

        await Manage(
            async (manager, issuer) => (await manager.SetCusip(issuer, Middle)).Should().BeTrue()
        );

        var series = await Series(Old);
        (series.IsActive, series.DecisionVersion).Should().Be((true, 2L));
        (await Series(Main)).Should().BeNull("nobody judged the number the share left");
    }

    [Fact]
    public async Task SetCusip_WatchedNumberIsTheMainOneAgain_EndsTheWatch()
    {
        await Convert(Proven(Old));

        await Manage(
            async (manager, issuer) => (await manager.SetCusip(issuer, Old)).Should().BeTrue()
        );

        var series = await Series(Old);
        (series.IsActive, series.IsConverted, series.DecisionVersion)
            .Should()
            .Be((false, false, 2L));
    }

    [Fact]
    public async Task MoveRetiredCusipToListing_WatchedNumberNamesAnotherClass_EndsTheWatch()
    {
        await Convert(Proven(Old));

        await Manage(
            async (manager, issuer) =>
                (
                    await manager.MoveRetiredCusipToListing(
                        issuer.Id,
                        Old,
                        _ => Task.FromResult(Claim(Old))
                    )
                )
                    .Should()
                    .BeTrue()
        );

        (await Series(Old)).IsActive.Should().BeFalse();
    }

    private static ProvenPredecessor Proven(string cusip) =>
        new(
            "OLD",
            cusip,
            new(2018, 1, 2),
            OldLast,
            CusipHandoverProof.OwnRecord,
            ProofSource: null,
            Main
        )
        {
            NextStartsOn = MainFirst,
        };

    private EquityListingCusipEvidence Claim(string cusip) =>
        new()
        {
            EquityIssuerId = _issuer.Id,
            ListedTicker = "OLD",
            Cusip = cusip,
        };

    private LateCusipSeries Watched(string cusip) =>
        new()
        {
            EquityIssuerId = _issuer.Id,
            Cusip = cusip,
            IsActive = true,
            IsConverted = true,
            LastSettledOn = OldLast,
            QuarterBefore = new(2023, 12, 31),
            QuarterAfter = new(2024, 3, 31),
            ChainCusips = [Main],
            ChainStartsOn = [MainFirst],
            ChainStatus = LateCusipChainStatus.Complete,
        };

    private async Task<PredecessorConversionResult> Convert(params ProvenPredecessor[] proven)
    {
        await using var context = fixture.CreateDbContext();
        return await Convert(context, proven);
    }

    private Task<PredecessorConversionResult> Convert(
        EquiblesFinancialDbContext context,
        params ProvenPredecessor[] proven
    ) =>
        new EquityIdentityManager(
            new EquityIssuerRepository(context),
            Substitute.For<IBus>()
        ).ConvertProvenPredecessors(
            _issuer.Id,
            CusipHandoverRule.Version,
            _ => Task.FromResult<IReadOnlyList<ProvenPredecessor>>(proven)
        );

    private async Task Manage(Func<EquityIdentityManager, EquityIssuer, Task> act)
    {
        await using var context = fixture.CreateDbContext();
        var issuers = new EquityIssuerRepository(context);
        await act(
            new EquityIdentityManager(issuers, Substitute.For<IBus>()),
            await issuers.Get(_issuer.Id)
        );
    }

    private async Task Add(params object[] rows)
    {
        await using var context = fixture.CreateDbContext();
        context.AddRange(rows);
        await context.SaveChangesAsync();
    }

    private async Task<LateCusipSeries> Series(string cusip)
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context
            .Set<LateCusipSeries>()
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.Cusip == cusip);
    }

    private sealed class FailingCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("the connection is gone");
    }
}
