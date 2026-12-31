using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// What the four imports file under a fund's symbol around its recorded start, with the setting on and
/// off, and after the start moves earlier or lifts.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundSymbolImportTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string OwnCusip = "555555550";

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // The imports file through the current US market day, which is still the day before in the first
    // hours after midnight UTC. They read this same instant, so no midnight falls between the two.
    private static readonly DateOnly Today = UsMarketCalendar.EasternDate(Now);

    private EquityListing _fund;

    private static TimeProvider MarketClock()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return clock;
    }

    // Must share the imports' clock: a date owed since a later instant is not due when they run again.
    private async Task RefreshStarts()
    {
        await using var db = Fixture.CreateDbContext();
        await new ReusedFundSymbolService(
            db,
            new EquityIssuerRepository(db),
            new BackfillStateRepository(db),
            new FinraImportPartitionRepository(db),
            new FinraListingCoverageRepository(db),
            new ShortInterestSettlementRepository(db),
            new ListingSymbolStartDeriver(
                new EquityListingRepository(db),
                new EquityIssuerTickerEvidenceRepository(db),
                new DailyShortVolumeRepository(db)
            ),
            MarketClock(),
            Options.Create(new WorkerOptions { ReconcileReusedFundSymbols = true }),
            Substitute.For<ILogger<ReusedFundSymbolService>>()
        ).Refresh(CancellationToken.None);
    }

    // Confirmed, with the fund's own price as far after the start as the grace.
    private async Task SeedFund(
        DateOnly startsOn,
        DateOnly? withdrawnFrom = null,
        bool acting = true
    )
    {
        _fund = Fund(DbContext, startsOn.AddDays(FundSymbolStartRule.GraceDays));
        ArchiveRead(DbContext);
        DbContext.Add(
            new EquityListingFundSymbolStart
            {
                EquityListingId = _fund.Id,
                Ticker = Ticker,
                FirstTradedOn = startsOn.AddDays(FundSymbolStartRule.GraceDays),
                StartsOn = startsOn,
                ConfirmedAt = DateTime.UtcNow,
                OwedBefore = acting ? startsOn : null,
                WithdrawnFrom = withdrawnFrom,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task ImportShortVolume(bool acts, DateOnly from)
    {
        var client = Substitute.For<IFinraClient>();
        client
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns([
                new ShortVolumeRecord
                {
                    Symbol = Ticker,
                    ShortVolume = 5,
                    TotalVolume = 100,
                },
            ]);
        var options = FundImports.Worker(acts, from);
        var scopes = FundImports.Scopes(Fixture, options);
        await using var db = Fixture.CreateDbContext();
        await new ShortVolumeImportService(
            scopes,
            Substitute.For<ILogger<ShortVolumeImportService>>(),
            client,
            new TickerMapService(scopes, workerOptions: Options.Create(options)),
            FundImports.Errors(),
            Options.Create(options),
            Options.Create(
                new FinraScraperOptions
                {
                    ShortVolumeBackfillDatesPerCycle = 1000,
                    OwedHistoryCoalesceDays = 0,
                }
            ),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(db)),
            MarketClock()
        ).Import(CancellationToken.None);
    }

    private Task ImportShortInterest(bool acts, params DateOnly[] dates) =>
        FundImports.ImportShortInterest(
            Fixture,
            FundImports.Worker(acts, dates.Min()),
            FundImports.ShortInterestSource(dates.ToDictionary(date => date, _ => new[] { Ticker }))
        );

    private async Task ImportOffExchangeVolume(bool acts, DateOnly from)
    {
        var client = Substitute.For<IFinraClient>();
        client
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns([
                Weekly("T1", "ATS_W_SMBL", 5),
                Weekly("T2", "OTC_W_SMBL", 0),
                Weekly("OTCE", "OTC_W_SMBL", 0),
            ]);
        var options = FundImports.Worker(acts, from);
        var scopes = FundImports.Scopes(Fixture, options);
        await using var db = Fixture.CreateDbContext();
        await new OffExchangeVolumeImportService(
            scopes,
            Substitute.For<ILogger<OffExchangeVolumeImportService>>(),
            client,
            new TickerMapService(scopes, workerOptions: Options.Create(options)),
            FundImports.Errors(),
            Options.Create(options),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(db)),
            MarketClock()
        ).Import(CancellationToken.None);
    }

    private static OffExchangeWeeklyRecord Weekly(string tier, string type, long quantity) =>
        new()
        {
            Symbol = Ticker,
            TierIdentifier = tier,
            SummaryTypeCode = type,
            TotalWeeklyShareQuantity = quantity,
            TotalWeeklyTradeCount = 1,
        };

    private FtdImportService Fails(bool acts, params (DateOnly Date, string Cusip)[] lines) =>
        FundImports.Fails(
            Fixture,
            FundImports.Worker(acts, lines.Min(line => line.Date)),
            [.. lines.Select(line => new FundImports.FailLine(line.Date, line.Cusip))]
        );

    private async Task<List<DateOnly>> Filed(Table table)
    {
        await using var db = Fixture.CreateDbContext();
        return (await Rows(db, table))
            .Where(row => row.Listing == _fund.Id)
            .Select(row => row.Date)
            .Order()
            .ToList();
    }

    private static DateOnly WeekStart(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    private static List<DateOnly> TradingDays(DateOnly from) =>
        Enumerable
            .Range(0, Today.DayNumber - from.DayNumber + 1)
            .Select(from.AddDays)
            .Where(UsMarketCalendar.IsTradingDay)
            .ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortVolumeImport_AroundTheStart_FilesEarlierDatesOnlyWithTheSettingOff(
        bool acts
    )
    {
        var from = Today.AddDays(-20);
        var startsOn = TradingDays(from)[4];
        await SeedFund(startsOn);

        await ImportShortVolume(acts, from);

        (await Filed(Table.DailyShortVolume))
            .Should()
            .Equal(TradingDays(from).Where(date => !acts || date >= startsOn));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortInterestImport_AroundTheStart_FilesEarlierDatesOnlyWithTheSettingOff(
        bool acts
    )
    {
        var startsOn = Today.AddDays(-30);
        await SeedFund(startsOn);

        await ImportShortInterest(acts, startsOn.AddDays(-1), startsOn);

        (await Filed(Table.ShortInterest))
            .Should()
            .Equal(acts ? [startsOn] : [startsOn.AddDays(-1), startsOn]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OffExchangeImport_AroundTheStart_CountsAWeekFromItsLastDay(bool acts)
    {
        // The start is the Sunday that ends its week, so that week is the fund's.
        var week = WeekStart(Today).AddDays(-28);
        await SeedFund(week.AddDays(6));

        await ImportOffExchangeVolume(acts, week.AddDays(-7));

        (await Filed(Table.OffExchangeVolume))
            .Should()
            .StartWith(acts ? week : week.AddDays(-7))
            .And.HaveCount(acts ? 5 : 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContradictedStart_GuardsNoDate(bool confirmed)
    {
        var startsOn = Today.AddDays(-30);
        await SeedFund(startsOn);
        if (confirmed)
            Settled(DbContext, startsOn.AddDays(-90), startsOn, OwnCusip);
        else
            (await DbContext.Set<EquityListingFundSymbolStart>().SingleAsync()).ConfirmedAt = null;
        await DbContext.SaveChangesAsync();

        await ImportShortInterest(true, startsOn.AddDays(-1), startsOn);

        (await Filed(Table.ShortInterest)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task FailsImport_AroundTheStart_FilesEarlierDatesOnlyWithTheSettingOff(
        bool acts,
        bool replay
    )
    {
        var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
        var startsOn = month.AddDays(9);
        await SeedFund(startsOn);
        if (replay)
            await ReplayedThrough(month.AddDays(-1));
        var import = Fails(acts, (startsOn.AddDays(-1), EarlierCusip), (startsOn, OwnCusip));

        if (replay)
            await import.BackfillListedRecords(CancellationToken.None);
        else
            await import.Import(CancellationToken.None);

        (await Filed(Table.FailToDeliver))
            .Should()
            .Equal(acts ? [startsOn] : [startsOn.AddDays(-1), startsOn]);
    }

    // The sweeps' places right before the file that holds the next day.
    private async Task ReplayedThrough(DateOnly date)
    {
        await using var db = Fixture.CreateDbContext();
        var floor = FailsArchive.FrontierOf(
            $"cnsfails{date:yyyyMM}{(date.Day < 16 ? 'a' : 'b')}.zip"
        );
        await db.Set<BackfillState>().ExecuteDeleteAsync();
        foreach (
            var name in new[]
            {
                FtdImportService.ListedRecordSweepCursorName,
                FtdImportService.ListedCusipSweepCursorName,
                FailsArchive.SettlementSweepCursorName,
            }
        )
            db.Add(new BackfillState { Name = name, Floor = floor });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task FailsSweeps_SettingOn_StillDateEveryNumberAndRecordTheListedOne()
    {
        // The fund is one series of its trust, whose main line is another.
        var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
        var startsOn = month.AddDays(9);
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970003",
            Ticker: "MAINX",
            Name: "Sample Series Trust",
            EntityType: "investment",
            SecondaryTickers: [Ticker],
            ReferenceTickers: [Ticker],
            PriceHistoryBackfilledTickers: [Ticker]
        );
        _fund = UsEquityDirectory.GetOrAddListing(trust, Ticker);
        DbContext.Add(trust);
        Price(DbContext, _fund.Id, startsOn.AddDays(30));
        DbContext.Add(
            new EquityListingFundSymbolStart
            {
                EquityListingId = _fund.Id,
                Ticker = Ticker,
                FirstTradedOn = startsOn.AddDays(30),
                StartsOn = startsOn,
                ConfirmedAt = DateTime.UtcNow,
                OwedBefore = startsOn,
            }
        );
        await DbContext.SaveChangesAsync();
        await ReplayedThrough(month.AddDays(-1));
        var earlier = startsOn.AddDays(-5);
        var import = Fails(true, (earlier, EarlierCusip), (startsOn, OwnCusip));

        await import.BackfillListedTickerCusips(CancellationToken.None);
        await import.BackfillListedCusipSettlementDates(CancellationToken.None);
        await import.BackfillListedRecords(CancellationToken.None);

        await using var db = Fixture.CreateDbContext();
        (
            await db.Set<FailToDeliverCusipSpan>()
                .OrderBy(span => span.Cusip)
                .Select(span => new { span.Cusip, span.FirstSettledOn })
                .ToListAsync()
        )
            .Should()
            .Equal(
                new { Cusip = EarlierCusip, FirstSettledOn = earlier },
                new { Cusip = OwnCusip, FirstSettledOn = startsOn }
            );
        (await db.Set<EquityListingCusipEvidence>().Select(row => row.Cusip).ToListAsync())
            .Should()
            .Contain(OwnCusip);
        (await Filed(Table.FailToDeliver)).Should().Equal(startsOn);
    }

    [Fact]
    public async Task EveryImport_StartConfirmedWhileOffAndNotRefreshedSince_RefusesNoDate()
    {
        // The setting is on, but no refresh has recorded that the start guards anything: a date refused
        // now could never be returned.
        var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
        var startsOn = month.AddDays(20);
        var from = month.AddDays(1);
        await SeedFund(startsOn, acting: false);
        await ReplayedThrough(month.AddDays(-1));

        await ImportEverything(from, [(from, OwnCusip), (startsOn, OwnCusip)], from, startsOn);

        (await Filed(Table.DailyShortVolume)).Should().Equal(TradingDays(from));
        (await Filed(Table.ShortInterest)).Should().Equal(from, startsOn);
        (await Filed(Table.OffExchangeVolume)).Should().Contain(WeekStart(from));
        (await Filed(Table.FailToDeliver)).Should().Equal(from, startsOn);
    }

    // withdrawnDay: the day of the month the first withdrawn row had. The new start is on the tenth.
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    [InlineData(false, 15)]
    [InlineData(false, null)]
    public async Task ReopenedDates_StartMovedEarlierOrLifted_AreFiledAgainByEveryImport(
        bool lifted,
        int? withdrawnDay
    )
    {
        var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
        var startsOn = month.AddDays(20);
        var again = month.AddDays(9);
        var from = month.AddDays(1);
        await SeedFund(
            startsOn,
            withdrawnFrom: withdrawnDay is { } day ? month.AddDays(day - 1) : null
        );
        (DateOnly, string)[] fails = [(from, OwnCusip), (again, OwnCusip), (startsOn, OwnCusip)];
        await ReplayedThrough(month.AddDays(-1));
        await ImportEverything(from, fails, from, again, startsOn);
        foreach (var table in Enum.GetValues<Table>())
            (await Filed(table)).Should().OnlyContain(date => date.AddDays(6) >= startsOn);

        if (lifted)
            await DbContext
                .Set<EquityListing>()
                .Where(listing => listing.Id == _fund.Id)
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.PriceHistoryBackfilled, false)
                );
        else
            Price(DbContext, _fund.Id, again.AddDays(FundSymbolStartRule.GraceDays));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await RefreshStarts();

        await ImportEverything(from, fails, from, again, startsOn);

        (await Filed(Table.DailyShortVolume))
            .Should()
            .Contain(TradingDays(lifted ? from : again).Where(date => date < startsOn));
        (await Filed(Table.ShortInterest)).Should().Contain(again);
        (await Filed(Table.OffExchangeVolume)).Should().Contain(WeekStart(again));
        (await Filed(Table.FailToDeliver)).Should().Contain(again);
    }

    private async Task ImportEverything(
        DateOnly from,
        (DateOnly, string)[] fails,
        params DateOnly[] settlements
    )
    {
        await ImportShortVolume(true, from);
        await ImportShortInterest(true, settlements);
        await ImportOffExchangeVolume(true, from);
        await Fails(true, fails).BackfillListedRecords(CancellationToken.None);
    }

    [Fact]
    public async Task ReopenedDates_StartContradicted_AreFiledAgainFromTheCrossingSpanLessTheGrace()
    {
        var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
        var startsOn = month.AddDays(20);
        var returnedFrom = month.AddDays(-15);
        var from = returnedFrom.AddDays(-14);
        await SeedFund(startsOn, withdrawnFrom: from);
        (DateOnly, string)[] fails = [(returnedFrom, OwnCusip), (startsOn, OwnCusip)];
        await ReplayedThrough(from.AddMonths(-1));
        await ImportEverything(from, fails, returnedFrom, startsOn);
        foreach (var table in Enum.GetValues<Table>())
            (await Filed(table)).Should().OnlyContain(date => date.AddDays(6) >= startsOn);

        Settled(DbContext, returnedFrom.AddDays(FundSymbolStartRule.GraceDays), startsOn, OwnCusip);
        await DbContext.SaveChangesAsync();
        await RefreshStarts();

        await ImportEverything(from, fails, returnedFrom, startsOn);

        (await Filed(Table.DailyShortVolume)).Should().Equal(TradingDays(returnedFrom));
        (await Filed(Table.ShortInterest)).Should().Equal(returnedFrom, startsOn);
        (await Filed(Table.OffExchangeVolume))
            .Should()
            .Contain(WeekStart(returnedFrom))
            .And.NotContain(WeekStart(from));
        (await Filed(Table.FailToDeliver)).Should().Equal(returnedFrom, startsOn);
    }
}
