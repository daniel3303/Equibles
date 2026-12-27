using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public partial class LateCusipQuarterServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Old = "000001100";
    private const string Next = "000009100";
    private static readonly DateOnly[] Quarters =
    [
        new(2024, 3, 31),
        new(2024, 6, 30),
        new(2024, 9, 30),
        new(2024, 12, 31),
    ];
    private static readonly DateOnly Newest = new(2025, 5, 31);

    private readonly Clock _clock = new();
    private LateCusipPassMemory _memory = new();
    private Guid _candidateId;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Refresh_ArchiveRows_StoresTheExpectedFigures()
    {
        var keys = new Dictionary<(Guid IssuerId, string Cusip), string>();
        await using (var context = fixture.CreateDbContext())
        {
            var splits = LateCusipFixture.SplitRows().ToLookup(row => row.Key);
            var reads = new HashSet<(string Cusip, DateOnly? Quarter)>();
            var filings = LateCusipFixture.Filings();
            foreach (var (key, number) in LateCusipFixture.Candidates())
            {
                var issuer = EquityIssuerSeed.Create(
                    Ticker: splits[key].FirstOrDefault()?.Ticker ?? $"T{keys.Count}",
                    Name: key
                );
                context.Add(issuer);
                var candidate = Candidate(issuer.Id, number);
                context.Add(candidate);
                keys[(issuer.Id, number.Cusip)] = key;
                foreach (var row in splits[key])
                {
                    row.Split.EquityIssuerId = issuer.Id;
                    row.Split.EquityListingId = UsEquityDirectory.MainLine(issuer).Id;
                    row.Split.PriceSeriesTicker = row.Ticker;
                    context.Add(row.Split);
                }
                reads.Add((number.Cusip, null));
                foreach (var quarter in filings.Select(row => row.ReportDate).Distinct())
                    if (ChainedCusip.AliveAt(number.Chain, quarter) is { } live)
                        reads.Add((live, quarter));
            }
            context.AddRange(filings);
            context.AddRange(reads.Select(key => Read(key.Cusip, key.Quarter, new(2026, 11, 30))));
            await context.SaveChangesAsync();
        }

        await Refresh();

        var rows = await Rows();
        rows.Should().HaveCount(39);
        rows.Select(row =>
                LateCusipFixture.Line(
                    keys[(row.Series.EquityIssuerId, row.Series.Cusip)],
                    row.Series.Cusip,
                    column => typeof(LateCusipQuarter).GetProperty(column).GetValue(row)
                )
            )
            .Should()
            .BeEquivalentTo(LateCusipFixture.Expected());
        rows.Should()
            .OnlyContain(row =>
                row.ArchivesReadThrough == new DateOnly(2026, 11, 30)
                && row.RuleVersion == LateCusipRule.Version
            );
        var series = await Series();
        series.Should().HaveCount(keys.Count).And.OnlyContain(row => row.IsActive);
        series
            .GroupBy(row => row.Cusip)
            .Should()
            .Contain(number => number.Count() == 2, "a number can be offered to two issuers");
    }

    // The third quarter-end is a breach nobody has read the live side of, so it must not pass for an
    // untested one between two clean tests.
    [Fact]
    public async Task Refresh_LiveNumberNotReadAtAQuarterEnd_StopsBeforeItUntilItIs()
    {
        await Seed(50m, 100m, 60m, 100m);
        var (cusip, unread) = (Next, Quarters[2]);
        await DeleteRead(cusip, unread);

        await Refresh();
        (await Held()).Should().Equal((Quarters[0], true), (Quarters[1], true));

        await Add(Read(cusip, unread, unread.AddDays(44)));
        await Refresh();
        (await Held()).Should().Equal((Quarters[0], true), (Quarters[1], true));

        await DeleteRead(cusip, unread);
        await Add(Read(cusip, unread, unread.AddDays(45)));
        _memory = new();
        await Refresh();
        (await Held())
            .Should()
            .Equal(Quarters.Select(quarter => (quarter, true)), "the breach was there all along");
        var rows = await Rows();
        rows[2].IsBreached.Should().BeTrue();
        rows[2].ArchivesReadThrough.Should().Be(unread.AddDays(45));
        rows[3].ArchivesReadThrough.Should().Be(Newest);

        await DeleteRead(cusip, unread);
        await Refresh();
        (await Held()).Should().Equal((Quarters[0], true), (Quarters[1], true));
    }

    [Fact]
    public async Task Refresh_LiveNumberReadWhole_NeedsNoReadOfTheQuarterEnd()
    {
        await Seed(100m, 100m);
        await DeleteRead(Next, Quarters[0]);
        await DeleteRead(Next, Quarters[1]);
        await Add(Read(Next, null, Newest));

        await Refresh();

        (await Rows()).Should().HaveCount(2).And.OnlyContain(row => row.IsTested);
    }

    [Theory]
    [InlineData(44, 1)]
    [InlineData(45, 2)]
    public async Task Refresh_CandidateNumberNotReadToADeadline_StoresNothingFromThatQuarterEndOn(
        int days,
        int stored
    )
    {
        await Seed(100m, 100m, 100m);
        await DeleteRead(Old, null);
        await Add(Read(Old, null, Quarters[1].AddDays(days)));

        await Refresh();

        (await Rows()).Select(row => row.ReportDate).Should().Equal(Quarters[..stored]);
    }

    [Fact]
    public async Task Refresh_NothingChanged_WritesNothing()
    {
        await Seed(50m, 100m, 60m);
        await Refresh();
        var first = await Rows();
        first.Should().HaveCount(3).And.OnlyContain(row => row.ComputedAt == _clock.UtcNow);
        var series = await Series();

        _clock.Advance(TimeSpan.FromHours(25));
        await Refresh();

        (await Rows()).Should().BeEquivalentTo(first);
        (await Series()).Should().BeEquivalentTo(series);
    }

    [Theory]
    [InlineData("an hour later", false)]
    [InlineData("a day later", true)]
    [InlineData("after a restart", true)]
    [InlineData("another read", true)]
    [InlineData("a later read", true)]
    public async Task Refresh_AfterAFullPass_RunsAgainOnlyWhenDue(string when, bool runs)
    {
        await Seed(100m, 100m);
        await Refresh();
        var before = _clock.UtcNow;
        await Add(Filing(Old, Quarters[1], "late-9", 100m));
        _clock.Advance(when == "a day later" ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1));
        if (when == "after a restart")
            _memory = new();
        else if (when == "another read")
            await Add(Read("000005100", null, new(2024, 5, 31)));
        else if (when == "a later read")
        {
            await DeleteRead(Old, null);
            await Add(Read(Old, null, Newest.AddMonths(3)));
        }

        await Refresh();

        var changed = (await Rows())[1];
        changed.LateFilers.Should().Be(runs ? 4 : 3);
        changed.ComputedAt.Should().Be(runs ? _clock.UtcNow : before);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Refresh_VersionOneCandidate_SkipsEvaluationAndRemovesOpenRows(
        bool staleChain,
        bool downgrade
    )
    {
        await Seed(100m);
        if (downgrade)
        {
            await Refresh();
            (await Rows()).Should().ContainSingle();
            _memory = new();
        }
        await Change(row =>
        {
            row.RuleVersion = 1;
            if (!staleChain)
            {
                row.ChainCusips = null;
                row.ChainStartsOn = null;
            }
        });

        await Refresh();

        (await Rows()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("closed", 2)]
    [InlineData("not common", 0)]
    [InlineData("not followed", 0)]
    public async Task Refresh_CandidateStopsBeingCovered_KeepsItsRowsWhenClosedOnly(
        string state,
        int kept
    )
    {
        await Seed(100m, 100m);
        await Refresh();
        var before = await Rows();
        await Change(row =>
        {
            if (state == "closed")
                row.ClosedOn = new(2025, 6, 1);
            else if (state == "not common")
                row.IsNotCommon = true;
            else
                row.NextCusip = null;
        });
        await Add(Filing(Old, Quarters[1], "late-9", 100m));
        _memory = new();

        await Refresh();

        (await Rows())
            .Should()
            .BeEquivalentTo(before.Take(kept), options => options.Excluding(row => row.Series));
        var series = (await Series()).Should().ContainSingle().Subject;
        (series.IsActive, series.IsConverted, series.DecisionVersion)
            .Should()
            .Be((false, false, 2L));
    }

    [Fact]
    public async Task Refresh_QuarterEndLosesItsLateRows_LosesItsRow()
    {
        await Seed(100m, 100m, 100m);
        await Refresh();
        await using (var context = fixture.CreateDbContext())
            await context
                .Set<CusipArchiveFiling>()
                .Where(row => row.Cusip == Old && row.ReportDate == Quarters[1])
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.PositionsRead, false));
        _memory = new();

        await Refresh();

        (await Rows()).Select(row => row.ReportDate).Should().Equal(Quarters[0], Quarters[2]);
    }

    // Three filers report the old number at each price, one for each quarter-end, against a live price
    // of 100, and everything is read.
    private async Task Seed(params decimal[] latePrices)
    {
        await using var context = fixture.CreateDbContext();
        var issuer = EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        var candidate = Candidate(
            issuer.Id,
            new(
                Old,
                new(2024, 2, 15),
                new(2023, 12, 31),
                Quarters[0],
                [new(Next, new(2024, 2, 16))]
            )
        );
        _candidateId = candidate.Id;
        context.AddRange(issuer, candidate);
        AddReports(context, latePrices);
        await context.SaveChangesAsync();
    }

    private static void AddReports(DbContext context, decimal[] latePrices)
    {
        context.Add(Read(Old, null, Newest));
        foreach (var (price, quarter) in latePrices.Zip(Quarters))
        {
            context.Add(Read(Next, quarter, Newest));
            for (var filer = 0; filer < 3; filer++)
                context.AddRange(
                    Filing(Old, quarter, $"late-{filer}", price),
                    Filing(Next, quarter, $"live-{filer}", 100m)
                );
        }
    }

    private static CusipHandoverCandidate Candidate(Guid issuerId, LateCusipCandidate number) =>
        new()
        {
            EquityIssuerId = issuerId,
            Cusip = number.Cusip,
            Symbol = "CO",
            LastSettledOn = number.LastSettledOn,
            QuarterBefore = number.QuarterBefore,
            QuarterAfter = number.QuarterAfter,
            NextCusip = number.Chain[0].Cusip,
            NextStartsOn = number.Chain[0].StartsOn,
            ChainCusips = [.. number.Chain.Select(next => next.Cusip)],
            ChainStartsOn = [.. number.Chain.Select(next => next.StartsOn)],
            RuleVersion = UnrecordedCusipRule.Version,
        };

    private static CusipArchiveFiling Filing(
        string cusip,
        DateOnly quarter,
        string filer,
        decimal price
    ) =>
        new()
        {
            Cusip = cusip,
            AccessionNumber = $"{filer}-{quarter:yyyyMMdd}",
            FilerCik = filer,
            ReportDate = quarter,
            FilingDate = quarter.AddDays(40),
            PositionsRead = true,
            Shares = 1000,
            FiledValue = (long)(1000 * price),
        };

    private static CusipArchiveRead Read(string cusip, DateOnly? quarter, DateOnly through) =>
        new()
        {
            Cusip = cusip,
            ReportDate = quarter,
            ReadThrough = through,
        };

    private async Task Add(object row)
    {
        await using var context = fixture.CreateDbContext();
        context.Add(row);
        await context.SaveChangesAsync();
    }

    private async Task DeleteRead(string cusip, DateOnly? quarter)
    {
        await using var context = fixture.CreateDbContext();
        await context
            .Set<CusipArchiveRead>()
            .Where(row => row.Cusip == cusip && row.ReportDate == quarter)
            .ExecuteDeleteAsync();
    }

    private async Task Change(Action<CusipHandoverCandidate> alter)
    {
        await using var context = fixture.CreateDbContext();
        alter(
            await context.Set<CusipHandoverCandidate>().SingleAsync(row => row.Id == _candidateId)
        );
        await context.SaveChangesAsync();
    }

    private async Task Refresh()
    {
        await using var context = fixture.CreateDbContext();
        await Service(context).Refresh(CancellationToken.None);
    }

    private LateCusipQuarterService Service(
        EquiblesFinancialDbContext context,
        ILogger<LateCusipQuarterService> logger = null
    ) =>
        new(
            new LateCusipSeriesReader(
                new CusipHandoverCandidateRepository(context),
                new CusipHandoverVerdictRepository(context),
                new FailToDeliverCusipSpanRepository(context),
                new LateCusipSeriesRepository(context),
                new EquityIssuerRepository(context)
            ),
            new LateCusipSeriesRepository(context),
            new CusipHandoverCandidateRepository(context),
            new LateCusipQuarterRepository(context),
            new CusipArchiveReadRepository(context),
            new CusipArchiveFilingRepository(context),
            new EquityIssuerRepository(context),
            new StockSplitRepository(context),
            _memory,
            logger ?? NullLogger<LateCusipQuarterService>.Instance,
            _clock
        );

    private async Task<List<(DateOnly ReportDate, bool IsHeld)>> Held() =>
        (await Rows()).Select(row => (row.ReportDate, row.IsHeld)).ToList();

    private async Task<List<LateCusipQuarter>> Rows()
    {
        await using var context = fixture.CreateDbContext(options =>
            options.UseLazyLoadingProxies(false)
        );
        return await context
            .Set<LateCusipQuarter>()
            .Include(row => row.Series)
            .AsNoTracking()
            .OrderBy(row => row.ReportDate)
            .ToListAsync();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime UtcNow { get; private set; } = new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        public void Advance(TimeSpan by) => UtcNow += by;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
