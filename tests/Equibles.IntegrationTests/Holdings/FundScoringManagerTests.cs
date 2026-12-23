using System.Globalization;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;

namespace Equibles.IntegrationTests.Holdings;

public class FundScoringManagerTests : IDisposable
{
    private static readonly DateOnly AsOf = new(2026, 1, 2);
    private static readonly DateOnly WindowStart = new(2023, 1, 2); // AsOf minus 3 years

    // The last day whose three-year window still starts on the closes seeded for 2022-12-20.
    private static readonly DateOnly NextVisit = AsOf.AddDays(1);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly FundScoreRepository _fundScoreRepository;
    private readonly FundScoringManager _manager;

    public FundScoringManagerTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new CommonStocksModuleConfiguration(),
            new PricesModuleConfiguration()
        );
        _holderRepository = new InstitutionalHolderRepository(_dbContext);
        _fundScoreRepository = new FundScoreRepository(_dbContext);
        _manager = new FundScoringManager(
            new InstitutionalHoldingRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            new BacktestPriceLoader(
                new EquityDailyStockPriceRepository(_dbContext),
                new EquityIssuerRepository(_dbContext),
                new StockSplitRepository(_dbContext),
                new BacktestPriceSeriesCache()
            ),
            _fundScoreRepository
        );
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task ScoreHolder_PortfolioDoublesAgainstFlatBenchmark_PersistsPositiveAlpha()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().NotBeNull();
        // The single held stock doubles over the window => ~+100% raw-closing-price return.
        score.PortfolioTotalReturnPercent.Should().BeApproximately(100m, 0.5m);
        // Flat benchmark => ~0% return, so the portfolio's whole CAGR is alpha.
        score.BenchmarkTotalReturnPercent.Should().BeApproximately(0m, 0.01m);
        score.PortfolioCagrPercent.Should().BeGreaterThan(0m);
        score.AlphaPercent.Should().Be(score.PortfolioCagrPercent - score.BenchmarkCagrPercent);
        score.AlphaPercent.Should().BeGreaterThan(0m);
        score.WindowStart.Should().Be(WindowStart);
        score.WindowEnd.Should().Be(AsOf);
        score.BenchmarkTicker.Should().Be("SPY");
        score.WindowYears.Should().Be(3);
    }

    [Fact]
    public async Task ScoreHolder_Recomputed_UpdatesInPlaceWithoutDuplicating()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();

        await _manager.ScoreHolder(holder, AsOf, windowYears: 3, benchmarkTicker: "SPY");
        await _manager.ScoreHolder(holder, AsOf, windowYears: 3, benchmarkTicker: "SPY");

        StoredScores(holder).Should().HaveCount(1);
    }

    // Three quarters of the reported value in put options leave a clone that tracks a quarter of
    // the book: the ranking has no coverage line, so the score is removed rather than shown.
    [Fact]
    public async Task ScoreHolder_BookMostlyOptions_StoresNoScoreAndRemovesTheEarlierOne()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        (await _manager.ScoreHolder(holder, AsOf, windowYears: 3, benchmarkTicker: "SPY"))
            .Should()
            .NotBeNull();
        var equity = _dbContext
            .Set<InstitutionalHolding>()
            .Where(holding => holding.InstitutionalHolderId == holder.Id)
            .ToList();
        foreach (var holding in equity)
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        InstitutionalHolderId = holder.Id,
                        EquityIssuerId = holding.EquityIssuerId,
                        ReportDate = holding.ReportDate,
                        FilingDate = holding.FilingDate,
                        OptionType = OptionType.Put,
                        Shares = 3000,
                        Value = 300_000,
                    }
                );
        }
        _dbContext.SaveChanges();

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
        StoredScores(holder).Should().BeEmpty();
    }

    // The simulation ends 150 days after a filer's last rebalance. Such a window is a past book
    // nobody can clone today, and it must not rank beside managers measured to the scoring date.
    [Fact]
    public async Task ScoreHolder_FilerStoppedFiling_StoresNoScoreAndRemovesTheEarlierOne()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        (await _manager.ScoreHolder(holder, AsOf, windowYears: 3, benchmarkTicker: "SPY"))
            .Should()
            .NotBeNull();
        RemoveReports(holder, report => report > new DateOnly(2024, 12, 31));

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
        StoredScores(holder).Should().BeEmpty();
    }

    // A filer whose first report matured five months before the scoring date: annualising that
    // stretch extrapolates it, so the filer is scored once its window spans a year.
    [Fact]
    public async Task ScoreHolder_HistoryShorterThanAYear_StoresNoScore()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        RemoveReports(holder, report => report < new DateOnly(2025, 6, 30));

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
        StoredScores(holder).Should().BeEmpty();
    }

    [Fact]
    public async Task ScoreHolder_UnknownBenchmark_ReturnsNull()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "NOSUCHTICKER"
        );

        score.Should().BeNull();
    }

    [Fact]
    public async Task ScoreHolder_HolderWithNoHoldings_ReturnsNull()
    {
        SeedBenchmark();
        var holder = new InstitutionalHolder { Cik = "0009999999", Name = "Empty Fund" };
        _holderRepository.Add(holder);
        await _holderRepository.SaveChanges();

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
    }

    [Fact]
    public async Task ScoreHolder_Later13DGStakeOnMooningStock_ScoresThe13FPortfolioOnly()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();

        // A Schedule 13D stake filed after the last 13F quarter, on a stock that then 50x's.
        // Treated as a portfolio snapshot it would rotate the whole simulation into that stock;
        // it must be ignored because a 13D/G describes a single stake, not the fund's portfolio.
        EquityIssuer moon = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MOON",
            Name: "Mooning Co"
        );
        _dbContext.Set<EquityIssuer>().Add(moon);
        AddPrice(moon, new DateOnly(2025, 6, 1), 1m);
        AddPrice(moon, AsOf, 50m);
        Add13DStake(holder, moon, eventDate: new DateOnly(2025, 6, 1));

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().NotBeNull();
        // Same result as without the 13D row: the 13F portfolio doubles => ~+100% price return.
        score.PortfolioTotalReturnPercent.Should().BeApproximately(100m, 0.5m);
    }

    [Fact]
    public async Task ScoreHolder_CapturedSplit_StartsAtTheFirstRebalanceWithAPostSplitClose()
    {
        SeedBenchmark();
        EquityIssuer held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SPLT",
            Name: "Split Co"
        );
        _dbContext.Set<EquityIssuer>().Add(held);
        var splitDate = new DateOnly(2024, 7, 2);
        var firstComparableClose = splitDate.AddDays(1);
        AddPrice(held, firstComparableClose, close: 50m, adjustedClose: 500m);
        AddPrice(held, AsOf, close: 75m, adjustedClose: 1m);
        _dbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = held.Id,
                    PriceSeriesTicker = held.Presentation.Listing.Ticker,
                    EffectiveDate = splitDate,
                    Numerator = 2m,
                    Denominator = 1m,
                }
            );

        var holder = new InstitutionalHolder { Cik = "0002222222", Name = "Split Fund" };
        _dbContext.Set<InstitutionalHolder>().Add(holder);
        for (
            var reportDate = new DateOnly(2022, 9, 30);
            reportDate <= AsOf;
            reportDate = reportDate.AddMonths(3)
        )
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        InstitutionalHolderId = holder.Id,
                        EquityIssuerId = held.Id,
                        ListedTicker = held.Presentation.Listing.Ticker,
                        ReportDate = reportDate,
                        FilingDate = reportDate.AddDays(41),
                        Shares = 1_000,
                        Value = 100_000,
                    }
                );
        }
        _dbContext.SaveChanges();

        var score = await _manager.ScoreHolder(holder, AsOf, benchmarkTicker: "SPY");

        score.Should().NotBeNull();
        // The holding has no close on the earlier rebalance dates, so the clone first buys it at
        // the rebalance of the quarter reported after the close, never in cash before it.
        score
            .WindowStart.Should()
            .Be(HoldingsBacktestCalculator.RebalanceDateOf(new DateOnly(2024, 6, 30)));
        score.PortfolioTotalReturnPercent.Should().BeApproximately(50m, 0.01m);
    }

    // Benchmark stock exists but has no prices in the window — a transient data gap, not a
    // structural "nothing to score". The previous score must survive the failed cycle, since
    // pruning here would wipe the whole leaderboard whenever the price feed lags, until it is too
    // old to be shown. A row of an older version is shown nowhere and waits to be overwritten.
    [Theory]
    [InlineData(FundScore.CurrentCalculationVersion, FundScoreRepository.MaxAgeDays, true)]
    [InlineData(FundScore.CurrentCalculationVersion, FundScoreRepository.MaxAgeDays + 1, false)]
    [InlineData(FundScore.CurrentCalculationVersion - 1, FundScoreRepository.MaxAgeDays + 1, true)]
    public async Task ScoreHolder_BenchmarkPricesMissing_ReturnsNullAndKeepsTheScoreUntilItExpires(
        int version,
        int daysOld,
        bool kept
    )
    {
        EquityIssuer benchmark = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SPY",
            Name: "S&P 500 ETF"
        );
        _dbContext.Set<EquityIssuer>().Add(benchmark);

        EquityIssuer held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAA",
            Name: "Alpha Co"
        );
        _dbContext.Set<EquityIssuer>().Add(held);
        AddPrice(held, new DateOnly(2022, 12, 20), 100m);
        AddPrice(held, AsOf, 200m);

        var holder = new InstitutionalHolder { Cik = "0001234567", Name = "Doubler Capital" };
        _dbContext.Set<InstitutionalHolder>().Add(holder);
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(
                new InstitutionalHolding
                {
                    InstitutionalHolderId = holder.Id,
                    EquityIssuerId = held.Id,
                    ReportDate = new DateOnly(2022, 9, 30),
                    FilingDate = new DateOnly(2022, 11, 10),
                    Shares = 1000,
                    Value = 100_000,
                }
            );

        _dbContext
            .Set<FundScore>()
            .Add(
                new FundScore
                {
                    InstitutionalHolderId = holder.Id,
                    WindowYears = 3,
                    BenchmarkTicker = "SPY",
                    WindowStart = WindowStart,
                    WindowEnd = AsOf.AddDays(-daysOld),
                    CalculationVersion = version,
                    AlphaPercent = 42m,
                }
            );
        _dbContext.SaveChanges();

        var score = await _manager.ScoreHolder(
            holder,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
        StoredScores(holder).Should().HaveCount(kept ? 1 : 0);
    }

    // The clone of today crosses the new split and is refused. The stored score ended before it,
    // so it stays, under the day and the time it was calculated.
    [Fact]
    public async Task ScoreHolder_UnconfirmedSplitAfterTheStoredWindow_KeepsTheScore()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        var calculatedAt = (await _manager.ScoreHolder(holder, AsOf)).CreationTime;
        await AddSplit("AAA", NextVisit, capturedAt: DateTime.UtcNow.AddMinutes(1));

        var score = await _manager.ScoreHolder(holder, NextVisit);

        score.Should().BeNull();
        var kept = StoredScores(holder).Should().ContainSingle().Subject;
        kept.WindowEnd.Should().Be(AsOf);
        kept.CreationTime.Should().Be(calculatedAt);
    }

    // Captured late, the split turns out to lie inside the window the stored score measured.
    [Fact]
    public async Task ScoreHolder_UnconfirmedSplitInsideTheStoredWindow_DeletesTheScore()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        await _manager.ScoreHolder(holder, AsOf);
        await AddSplit("AAA", AsOf.AddDays(-3), capturedAt: DateTime.UtcNow.AddMinutes(1));

        var score = await _manager.ScoreHolder(holder, NextVisit);

        score.Should().BeNull();
        StoredScores(holder).Should().BeEmpty();
    }

    // The filer's page may show a return without so small a holding, but a score is ranked against
    // others and never leaves one out.
    [Fact]
    public async Task ScoreHolder_UnconfirmedSplitOfATinyHolding_StoresNoScore()
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        AddQuarterlyPosition(holder, AddFlatStock("BBB"), value: 1);
        _dbContext.SaveChanges();
        await AddSplit("BBB", new DateOnly(2024, 6, 3), capturedAt: DateTime.UtcNow);

        var score = await _manager.ScoreHolder(holder, AsOf);

        score.Should().BeNull();
        StoredScores(holder).Should().BeEmpty();
    }

    // While AAA's new split refuses the clone, another split is confirmed. When the stored score
    // read closes across it, they have been rewritten since, and the score no longer holds.
    [Theory]
    [InlineData("BBB", "2024-06-03", true, false)] // held in the window
    [InlineData("SPY", "2024-06-03", true, false)] // the benchmark
    [InlineData("BBB", "2024-06-03", false, true)] // confirmed before the calculation
    [InlineData("BBB", "2022-12-01", true, true)] // before the first close the score read
    [InlineData("CCC", "2024-06-03", true, true)] // not held
    public async Task ScoreHolder_OtherSplitConfirmed_KeepsTheScoreWhileItsClosesAreTheSame(
        string ticker,
        string effectiveDate,
        bool afterTheCalculation,
        bool kept
    )
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        AddFlatStock("CCC");
        AddQuarterlyPosition(holder, AddFlatStock("BBB"));
        _dbContext.SaveChanges();
        var effective = DateOnly.Parse(effectiveDate, CultureInfo.InvariantCulture);
        var captured = DateTime.UtcNow.AddDays(-30);
        if (!afterTheCalculation)
            await AddSplit(ticker, effective, captured, confirmedAt: captured);
        (await _manager.ScoreHolder(holder, AsOf)).Should().NotBeNull();
        if (afterTheCalculation)
            await AddSplit(ticker, effective, captured, DateTime.UtcNow.AddMinutes(1));
        await AddSplit("AAA", NextVisit, capturedAt: DateTime.UtcNow.AddMinutes(1));

        var score = await _manager.ScoreHolder(holder, NextVisit);

        score.Should().BeNull();
        StoredScores(holder).Should().HaveCount(kept ? 1 : 0);
    }

    // What a page shows while today's clone is refused. The day the split takes effect must lie
    // after the window the score measured, and a refusal for want of data is no reason to show it.
    [Theory]
    [InlineData(1, 3, true, true)]
    [InlineData(0, 3, true, false)]
    [InlineData(1, 5, true, false)]
    [InlineData(1, 3, false, false)]
    public async Task GetLastConfirmed_RefusedClone_ReturnsTheScoreThatPrecedesTheSplit(
        int splitDaysAfterTheWindow,
        int windowYears,
        bool refusedBySplit,
        bool shown
    )
    {
        var holder = SeedDoublingPortfolioAgainstFlatBenchmark();
        var windowEnd = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
        _dbContext
            .Set<FundScore>()
            .Add(
                new FundScore
                {
                    InstitutionalHolderId = holder.Id,
                    WindowYears = 3,
                    BenchmarkTicker = "SPY",
                    WindowStart = windowEnd.AddYears(-3),
                    WindowEnd = windowEnd,
                }
            );
        _dbContext.SaveChanges();
        var refused = new BacktestResult { HasUncertifiedSplitPrices = refusedBySplit };
        if (refusedBySplit)
            refused.BlockingSplits.Add(new("AAA", windowEnd.AddDays(splitDaysAfterTheWindow)));

        var score = await _manager.GetLastConfirmed(holder, refused, windowYears);

        (score != null).Should().Be(shown);
    }

    [Fact]
    public async Task ScoreHolder_FilerWithOnly13DGStakes_ReturnsNullAndDeletesStaleScore()
    {
        SeedBenchmark();
        EquityIssuer moon = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MOON",
            Name: "Mooning Co"
        );
        _dbContext.Set<EquityIssuer>().Add(moon);
        AddPrice(moon, new DateOnly(2025, 6, 1), 1m);
        AddPrice(moon, AsOf, 50m);

        var activist = new InstitutionalHolder { Cik = "0007654321", Name = "Activist Person" };
        _dbContext.Set<InstitutionalHolder>().Add(activist);
        _dbContext.SaveChanges();
        Add13DStake(activist, moon, eventDate: new DateOnly(2025, 6, 1));

        // A score persisted before 13D/G rows were excluded from scoring.
        _dbContext
            .Set<FundScore>()
            .Add(
                new FundScore
                {
                    InstitutionalHolderId = activist.Id,
                    WindowYears = 3,
                    BenchmarkTicker = "SPY",
                    WindowStart = WindowStart,
                    WindowEnd = AsOf,
                    AlphaPercent = 444_167m,
                }
            );
        _dbContext.SaveChanges();

        var score = await _manager.ScoreHolder(
            activist,
            AsOf,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        score.Should().BeNull();
        // The stale score is pruned, not just skipped — otherwise the leaderboard keeps it.
        StoredScores(activist).Should().BeEmpty();
    }

    private void Add13DStake(InstitutionalHolder holder, EquityIssuer stock, DateOnly eventDate)
    {
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(
                new InstitutionalHolding
                {
                    InstitutionalHolderId = holder.Id,
                    EquityIssuerId = stock.Id,
                    ReportDate = eventDate,
                    FilingDate = eventDate.AddDays(5),
                    FilingType = FilingType.Schedule13D,
                    Shares = 1_000_000,
                    Value = 1_000_000,
                }
            );
        _dbContext.SaveChanges();
    }

    // Whatever its age: these windows end long before the day the test runs on.
    private IQueryable<FundScore> StoredScores(InstitutionalHolder holder) =>
        _fundScoreRepository.GetAll().Where(score => score.InstitutionalHolderId == holder.Id);

    // An unconfirmed split comes with the first close on the new basis.
    private async Task AddSplit(
        string ticker,
        DateOnly effective,
        DateTime capturedAt,
        DateTime? confirmedAt = null
    )
    {
        var stock = await new EquityIssuerRepository(_dbContext).GetUsByTicker(ticker);
        _dbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.EquityListingId,
                    PriceSeriesTicker = ticker,
                    EffectiveDate = effective,
                    Numerator = 2m,
                    Denominator = 1m,
                    CreationTime = capturedAt,
                    PriceAdjustmentAppliedTime = confirmedAt,
                }
            );
        if (confirmedAt == null)
            AddPrice(stock, effective, 100m);
        _dbContext.SaveChanges();
    }

    private EquityIssuer AddFlatStock(string ticker)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        AddPrice(stock, new DateOnly(2022, 12, 20), 100m);
        AddPrice(stock, AsOf, 100m);
        return stock;
    }

    private InstitutionalHolder SeedDoublingPortfolioAgainstFlatBenchmark()
    {
        SeedBenchmark();

        EquityIssuer held = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAA",
            Name: "Alpha Co"
        );
        _dbContext.Set<EquityIssuer>().Add(held);
        AddPrice(held, new DateOnly(2022, 12, 20), 100m);
        AddPrice(held, AsOf, 200m); // doubles over the window

        var holder = new InstitutionalHolder { Cik = "0001234567", Name = "Doubler Capital" };
        _dbContext.Set<InstitutionalHolder>().Add(holder);

        AddQuarterlyPosition(holder, held);
        _dbContext.SaveChanges();
        return holder;
    }

    // The first report's rebalance (ReportDate + 45 days) lands before the window start, so the
    // portfolio is held from day one of the window; the filer then keeps reporting the same
    // position every quarter through AsOf, which is what a filer that still exists does. The
    // repetition is load-bearing rather than decorative: the simulation stops 150 days after a
    // filer's last rebalance, so a lone 2022 filing would be treated as a filer that
    // deregistered and the window would end in early 2023 instead of at AsOf.
    private void AddQuarterlyPosition(
        InstitutionalHolder holder,
        EquityIssuer held,
        long value = 100_000
    )
    {
        for (
            var reportDate = new DateOnly(2022, 9, 30);
            reportDate <= AsOf;
            reportDate = reportDate.AddMonths(3)
        )
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        InstitutionalHolderId = holder.Id,
                        EquityIssuerId = held.Id,
                        ReportDate = reportDate,
                        FilingDate = reportDate.AddDays(41),
                        Shares = 1000,
                        Value = value,
                    }
                );
        }
    }

    private void RemoveReports(InstitutionalHolder holder, Func<DateOnly, bool> reportDates)
    {
        var holdings = _dbContext.Set<InstitutionalHolding>();
        holdings.RemoveRange(
            holdings
                .Where(holding => holding.InstitutionalHolderId == holder.Id)
                .AsEnumerable()
                .Where(holding => reportDates(holding.ReportDate))
        );
        _dbContext.SaveChanges();
    }

    private void SeedBenchmark()
    {
        EquityIssuer benchmark = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "SPY",
            Name: "S&P 500 ETF"
        );
        _dbContext.Set<EquityIssuer>().Add(benchmark);
        AddPrice(benchmark, new DateOnly(2022, 12, 20), 100m);
        AddPrice(benchmark, AsOf, 100m); // flat over the window
        _dbContext.SaveChanges();
    }

    private void AddPrice(
        EquityIssuer stock,
        DateOnly date,
        decimal close,
        decimal? adjustedClose = null
    )
    {
        _dbContext
            .Set<EquityDailyStockPrice>()
            .Add(
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        stock.Presentation.Listing.Ticker
                    ),
                    SourceTicker = stock.Presentation.Listing.Ticker,
                    Date = date,
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = adjustedClose ?? close,
                    Volume = 1_000,
                }
            );
    }
}
