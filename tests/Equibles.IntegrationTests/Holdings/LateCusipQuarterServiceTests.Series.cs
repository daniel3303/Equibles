using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>Which numbers are watched, what is said to follow each, and when the version advances.</summary>
public partial class LateCusipQuarterServiceTests
{
    private const string Latest = "000004100";
    private static readonly DateOnly OldLast = new(2024, 2, 15);
    private static readonly DateOnly NextFirst = new(2024, 2, 16);

    private Guid _issuerId;

    [Fact]
    public async Task Refresh_AliasWithoutACandidate_IsWatchedByItsVerdictAndTheArchive()
    {
        await SeedAlias(50m, 100m);

        await Refresh();

        var series = await OnlySeries();
        series.EquityIssuerId.Should().Be(_issuerId);
        (series.IsActive, series.IsConverted, series.DecisionVersion).Should().Be((true, true, 1L));
        series.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        series.ChainCusips.Should().Equal(Next);
        series.ChainStartsOn.Should().Equal(NextFirst);
        series.LastSettledOn.Should().Be(OldLast);
        series.QuarterBefore.Should().Be(new DateOnly(2023, 12, 31));
        series.QuarterAfter.Should().Be(Quarters[0]);
        series.StopsBefore.Should().BeNull("everything is read");
        (await Held()).Should().Equal((Quarters[0], true), (Quarters[1], true));
    }

    [Fact]
    public async Task Refresh_CandidateIsRecordedAndClosed_IsJudgedOnThroughItsAlias()
    {
        await Seed(50m, 100m);
        await Refresh();
        var before = await OnlySeries();
        await Change(row =>
        {
            row.ClosedOn = new(2025, 6, 1);
            row.ClosedReason = CusipCandidateClosure.Recorded;
        });
        _issuerId = before.EquityIssuerId;
        await Edit(async context =>
            (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Next
        );
        await Add(Alias(_issuerId, CusipHandoverProof.OwnRecord));
        await Add(Verdict("OLD"));
        await AddQuarter(Quarters[2], 60m);

        await Refresh();

        var after = await OnlySeries();
        after.Id.Should().Be(before.Id);
        (after.IsActive, after.IsConverted, after.DecisionVersion).Should().Be((true, true, 2L));
        after.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        (await Rows()).Select(row => row.ReportDate).Should().Equal(Quarters[..3]);
    }

    [Theory]
    [InlineData("the same number")]
    [InlineData("the main number")]
    [InlineData("no proof kind")]
    public async Task Refresh_AliasNamesNoReplacedNumber_GetsNoSeries(string state)
    {
        await SeedAlias(100m);
        await Edit(async context =>
        {
            var alias = await context.Set<EquityIssuerCusipAlias>().SingleAsync();
            if (state == "the same number")
                alias.ProofKind = CusipHandoverProof.SameNumber;
            else if (state == "no proof kind")
                alias.ProofKind = null;
            else
                (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Old;
        });

        var log = await RefreshAndLog();

        (await Series()).Should().BeEmpty();
        (await Rows()).Should().BeEmpty();
        log.Should()
            .Contain($"{(state == "no proof kind" ? 1 : 0)} aliases without a proof left out");
    }

    [Theory]
    [InlineData("next number")]
    [InlineData("start day")]
    [InlineData("last day")]
    public async Task Refresh_OneSourceIsSilent_UsesTheMatchingArchiveStretch(string missing)
    {
        await SeedAlias(100m);
        await Edit(async context =>
        {
            var verdict = await context.Set<CusipHandoverVerdict>().SingleAsync();
            if (missing == "next number")
                verdict.NextCusip = null;
            else if (missing == "start day")
                verdict.NextStartsOn = null;
            else
                (await context.Set<EquityIssuerCusipAlias>().SingleAsync()).LastSettledOn = null;
        });

        await Refresh();

        var series = await OnlySeries();
        series.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        series.LastSettledOn.Should().Be(OldLast);
        series.ChainStartsOn.Should().Equal(NextFirst);
        (await Rows()).Should().ContainSingle().Which.LiveCusip.Should().Be(Next);
    }

    [Theory]
    [InlineData("another number", LateCusipChainStatus.Disputed)]
    [InlineData("another day", LateCusipChainStatus.Disputed)]
    [InlineData("a later main number without a day", LateCusipChainStatus.Gap)]
    [InlineData("no main number", LateCusipChainStatus.Gap)]
    [InlineData("no verdict", LateCusipChainStatus.Unproven)]
    [InlineData("a refused verdict", LateCusipChainStatus.Unproven)]
    public async Task Refresh_ChainIsNotComplete_SaysWhyAndJudgesNothing(
        string state,
        LateCusipChainStatus status
    )
    {
        await SeedAlias(50m, 100m);
        await Edit(async context =>
        {
            var verdict = await context.Set<CusipHandoverVerdict>().SingleAsync();
            if (state == "another number")
                verdict.NextCusip = Latest;
            else if (state == "another day")
                verdict.NextStartsOn = NextFirst.AddDays(1);
            else if (state == "no main number")
                (await context.Set<EquitySecurity>().SingleAsync()).Cusip = null;
            else if (state == "no verdict")
                context.Remove(verdict);
            else if (state == "a refused verdict")
                verdict.Verdict = CusipHandoverOutcome.Refused;
            else
                await ReplaceMain(context);
        });

        var log = await RefreshAndLog();

        var series = await OnlySeries();
        (series.IsActive, series.ChainStatus).Should().Be((true, status));
        series.StopsBefore.Should().Be(Quarters[0]);
        (await Rows()).Should().BeEmpty();
        log.Should()
            .Contain(
                $"{(status == LateCusipChainStatus.Gap ? 1 : 0)} with a gap, "
                    + $"{(status == LateCusipChainStatus.Disputed ? 1 : 0)} disputed, "
                    + $"{(status == LateCusipChainStatus.Unproven ? 1 : 0)} unproven"
            );
    }

    [Fact]
    public async Task Refresh_ChainStopsBeingComplete_RemovesTheRows()
    {
        await SeedAlias(50m, 100m);
        await Refresh();
        await Edit(ReplaceMain);

        await Refresh();

        var series = await OnlySeries();
        (series.ChainStatus, series.DecisionVersion).Should().Be((LateCusipChainStatus.Gap, 2L));
        (await Rows()).Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_ALaterChangeOfTheSameShare_ExtendsTheChainOnce()
    {
        await SeedAlias(100m, 100m, 100m);
        await Refresh();
        await Edit(async context =>
        {
            await ReplaceMain(context);
            var span = await context
                .Set<FailToDeliverCusipSpan>()
                .SingleAsync(row => row.Cusip == Next);
            span.LastSettledOn = new(2024, 8, 1);
            context.AddRange(
                Span(Latest, "CO", new(2024, 8, 2), new(2025, 5, 30)),
                Read(Latest, Quarters[2], Newest)
            );
        });

        await Refresh();
        await Refresh();

        var series = await OnlySeries();
        series.ChainStatus.Should().Be(LateCusipChainStatus.Complete);
        series.ChainCusips.Should().Equal(Next, Latest);
        series.ChainStartsOn.Should().Equal(NextFirst, new DateOnly(2024, 8, 2));
        series.DecisionVersion.Should().Be(2);
        (await Rows()).Select(row => row.LiveCusip).Should().Equal(Next, Next, Latest);
    }

    [Fact]
    public async Task Refresh_AliasIsGoneAndNothingOffersTheNumber_KeepsTheRowsAndStopsWatching()
    {
        await SeedAlias(100m);
        await Refresh();
        await Edit(context => context.Set<EquityIssuerCusipAlias>().ExecuteDeleteAsync());

        await Refresh();

        var series = await OnlySeries();
        (series.IsActive, series.IsConverted, series.DecisionVersion)
            .Should()
            .Be((false, false, 2L));
        (await Rows()).Should().ContainSingle();
    }

    [Fact]
    public async Task Refresh_NumberPassedToAnotherIssuer_LeavesOneActiveRow()
    {
        await SeedAlias(100m);
        await Refresh();
        var other = EquityIssuerSeed.Create(Ticker: "OTHER", Name: "Other", Cusip: Next);
        await Add(other);
        await Edit(async context =>
        {
            await context
                .Set<EquitySecurity>()
                .Where(row => row.EquityIssuerId == _issuerId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Cusip, (string)null));
            await context
                .Set<EquityIssuerCusipAlias>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.EquityIssuerId, other.Id));
        });

        // The first pass can meet the new issuer before the old one and leave it for the second.
        await Refresh();
        await Refresh();

        var series = await Series();
        series.Should().HaveCount(2);
        series
            .Where(row => row.IsActive)
            .Should()
            .ContainSingle()
            .Which.EquityIssuerId.Should()
            .Be(other.Id);
    }

    // A figure that only describes a quarter-end leaves the version; one a decision rests on moves it.
    [Theory]
    [InlineData("one more late filer at the live price", 1)]
    [InlineData("another held state", 2)]
    [InlineData("another live price", 2)]
    [InlineData("a split", 2)]
    [InlineData("a split confirmed", 2)]
    [InlineData("a quarter-end not read any more", 2)]
    [InlineData("nothing", 1)]
    public async Task Refresh_VersionAdvancesWithTheDecisionOnly(string change, long version)
    {
        await SeedAlias(100m, 100m);
        var split = new StockSplit
        {
            EquityIssuerId = _issuerId,
            EffectiveDate = new(2015, 1, 2),
            Numerator = 2,
            Denominator = 1,
        };
        if (change == "a split confirmed")
        {
            split.EquityListingId = await MainLineId();
            split.PriceSeriesTicker = "CO";
            await Add(split);
        }
        await Refresh();
        await Edit(async context =>
        {
            if (change == "one more late filer at the live price")
                context.Add(Filing(Old, Quarters[1], "late-9", 100m));
            else if (change == "another held state")
                await SetPrice(context, Old, Quarters[1], 50m);
            else if (change == "another live price")
                await SetPrice(context, Next, Quarters[1], 101m);
            else if (change == "a split")
                context.Add(split);
            else if (change == "a split confirmed")
                (await context.Set<StockSplit>().SingleAsync()).ShareCountEvidence =
                    StockSplitShareCountEvidence.Confirmed;
            else if (change == "a quarter-end not read any more")
                await context
                    .Set<CusipArchiveRead>()
                    .Where(row => row.Cusip == Next && row.ReportDate == Quarters[1])
                    .ExecuteDeleteAsync();
        });

        _memory = new();
        await Refresh();
        _memory = new();
        await Refresh();

        (await OnlySeries()).DecisionVersion.Should().Be(version);
    }

    [Fact]
    public async Task Refresh_QuarterEndWithoutALateRowIsNotRead_StopsBeforeItUntilItIs()
    {
        await SeedAlias(100m);
        await DeleteRead(Old, null);
        await Add(Read(Old, null, Quarters[1].AddDays(44)));

        await Refresh();

        var series = await OnlySeries();
        (series.StopsBefore, series.DecisionVersion).Should().Be((Quarters[1], 1L));
        (await Rows()).Should().ContainSingle("the quarter-end before it is read");

        await DeleteRead(Old, null);
        await Add(Read(Old, null, Newest));
        // Neither the number of reads nor their newest day tells this read apart, so the daily pass finds it.
        _memory = new();
        await Refresh();
        series = await OnlySeries();
        (series.StopsBefore, series.DecisionVersion).Should().Be((null, 2L));

        // A late original turns up at a quarter-end that had none, and nobody has read its live side.
        await Add(Filing(Old, Quarters[2], "late-9", 100m));
        _memory = new();
        await Refresh();
        series = await OnlySeries();
        (series.StopsBefore, series.DecisionVersion).Should().Be((Quarters[2], 3L));

        await Add(Read(Next, Quarters[2], Newest));
        await Refresh();
        series = await OnlySeries();
        (series.StopsBefore, series.DecisionVersion).Should().Be((null, 4L));
        (await Rows()).Select(row => row.ReportDate).Should().Equal(Quarters[0], Quarters[2]);
    }

    [Theory]
    [InlineData("an alias")]
    [InlineData("a verdict")]
    [InlineData("a split")]
    [InlineData("a version")]
    public async Task Refresh_NumbersOrSplitsChange_IsDueWithoutWaitingADay(string change)
    {
        await SeedAlias(100m, 100m);
        await Refresh();
        await Add(Filing(Old, Quarters[1], "late-9", 100m));
        await Edit(async context =>
        {
            if (change == "an alias")
                (await context.Set<EquityIssuerCusipAlias>().SingleAsync()).LastSettledOn = null;
            else if (change == "a verdict")
                context.Add(Verdict("OLDER"));
            else if (change == "a split")
                context.Add(
                    new StockSplit
                    {
                        EquityIssuerId = _issuerId,
                        EffectiveDate = new(2015, 1, 2),
                        Numerator = 2,
                        Denominator = 1,
                    }
                );
            else
                (await context.Set<LateCusipSeries>().SingleAsync()).DecisionVersion++;
        });
        _clock.Advance(TimeSpan.FromHours(1));

        await Refresh();

        (await Rows())[1].LateFilers.Should().Be(4);
    }

    // The judgement reads the archive before it takes the issuer's lock.
    [Fact]
    public async Task Refresh_IssuerIsConvertedWhileItIsJudged_LeavesItForTheNextPass()
    {
        await SeedAlias(100m);
        await using (
            var context = fixture.CreateDbContext(options =>
                options.AddInterceptors(
                    new BeforeLock(() =>
                        Edit(async edit =>
                            (await edit.Set<EquityIssuerCusipAlias>().SingleAsync()).LastSettledOn =
                                OldLast.AddDays(-1)
                        )
                    )
                )
            )
        )
            await Service(context).Refresh(CancellationToken.None);
        (await Series()).Should().BeEmpty();

        await Refresh();

        (await OnlySeries()).LastSettledOn.Should().Be(OldLast.AddDays(-1));
    }

    // An alias proven earlier, with its verdict and the days of both numbers, and no candidate.
    private async Task SeedAlias(params decimal[] latePrices)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = EquityIssuerSeed.Create(Ticker: "CO", Name: "Company", Cusip: Next);
        _issuerId = issuer.Id;
        context.AddRange(
            issuer,
            Alias(issuer.Id, CusipHandoverProof.OwnRecord),
            Verdict("OLD"),
            Span(Old, "OLD", new(2018, 1, 2), OldLast),
            Span(Next, "CO", NextFirst, new(2025, 5, 30))
        );
        AddReports(context, latePrices);
        await context.SaveChangesAsync();
    }

    private CusipHandoverVerdict Verdict(string symbol) =>
        new()
        {
            EquityIssuerId = _issuerId,
            ListedTicker = symbol,
            Cusip = Old,
            Verdict = CusipHandoverOutcome.Proven,
            ProofKind = CusipHandoverProof.OwnRecord,
            NextCusip = Next,
            NextStartsOn = NextFirst,
        };

    private static EquityIssuerCusipAlias Alias(Guid issuerId, CusipHandoverProof proof) =>
        new()
        {
            EquityIssuerId = issuerId,
            Cusip = Old,
            FirstSettledOn = new(2018, 1, 2),
            LastSettledOn = OldLast,
            ProofKind = proof,
        };

    private static FailToDeliverCusipSpan Span(
        string cusip,
        string symbol,
        DateOnly first,
        DateOnly last
    ) =>
        new()
        {
            Cusip = cusip,
            Symbol = symbol,
            FirstSettledOn = first,
            LastSettledOn = last,
        };

    // The main share takes another number, and the one before becomes an alias nobody has judged.
    private async Task ReplaceMain(EquiblesFinancialDbContext context)
    {
        (await context.Set<EquitySecurity>().SingleAsync()).Cusip = Latest;
        context.Add(new EquityIssuerCusipAlias { EquityIssuerId = _issuerId, Cusip = Next });
    }

    private static Task SetPrice(
        EquiblesFinancialDbContext context,
        string cusip,
        DateOnly quarter,
        decimal price
    ) =>
        context
            .Set<CusipArchiveFiling>()
            .Where(row => row.Cusip == cusip && row.ReportDate == quarter)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.FiledValue, (long)(1000 * price))
            );

    private async Task AddQuarter(DateOnly quarter, decimal price)
    {
        await using var context = fixture.CreateDbContext();
        context.Add(Read(Next, quarter, Newest));
        for (var filer = 0; filer < 3; filer++)
            context.AddRange(
                Filing(Old, quarter, $"late-{filer}", price),
                Filing(Next, quarter, $"live-{filer}", 100m)
            );
        await context.SaveChangesAsync();
    }

    private async Task Edit(Func<EquiblesFinancialDbContext, Task> edit)
    {
        await using var context = fixture.CreateDbContext();
        await edit(context);
        await context.SaveChangesAsync();
    }

    private async Task<Guid> MainLineId()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<EquityListing>().Select(row => row.Id).SingleAsync();
    }

    private async Task<string> RefreshAndLog()
    {
        var logger = new LastLine();
        await using var context = fixture.CreateDbContext();
        await Service(context, logger).Refresh(CancellationToken.None);
        return logger.Text;
    }

    private async Task<LateCusipSeries> OnlySeries() =>
        (await Series()).Should().ContainSingle().Subject;

    private async Task<List<LateCusipSeries>> Series()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context.Set<LateCusipSeries>().AsNoTracking().ToListAsync();
    }

    private sealed class LastLine : ILogger<LateCusipQuarterService>
    {
        public string Text { get; private set; }

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Text = formatter(state, exception);
    }

    private sealed class BeforeLock(Func<Task> act) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!_done && command.CommandText.Contains("FOR NO KEY UPDATE"))
            {
                _done = true;
                await act();
            }
            return result;
        }
    }
}
