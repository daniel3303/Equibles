using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// A caller may ask for a result without the holdings whose splits the price history does not
/// confirm. Nobody gets one unasked, and none leaves out more than a trace of the portfolio.
/// </summary>
public class HoldingsBacktestCalculatorPartialTests
{
    private const string Large = "LARGE";
    private const string Tiny = "TINY";
    private const string Small = "SMALL";
    private const string Benchmark = "SPY";

    private static readonly DateOnly FirstReport = new(2025, 6, 30);
    private static readonly DateOnly SecondReport = new(2025, 9, 30);
    private static readonly DateOnly FirstDay = HoldingsBacktestCalculator.RebalanceDateOf(
        FirstReport
    );
    private static readonly DateOnly SecondDay = HoldingsBacktestCalculator.RebalanceDateOf(
        SecondReport
    );
    private static readonly DateOnly End = SecondDay.AddDays(20);

    private readonly Dictionary<string, Series> _series = new()
    {
        [Large] = new Series(Large),
        [Tiny] = new Series(Tiny),
        [Small] = new Series(Small),
        [Benchmark] = new Series(Benchmark),
    };

    [Fact]
    public void CalculateBySeries_TinyHoldingCrossesItsSplit_BuysTheRestWithTheWholePortfolio()
    {
        _series[Large].MovesTo(110m, SecondDay.AddDays(5));
        _series[Tiny].MovesTo(10m, SecondDay.AddDays(3)).Splits(SecondDay.AddDays(3));

        var result = Run(Portfolio(SecondReport, (Large, 999_600), (Tiny, 400)));

        result.Points[0].PortfolioValue.Should().Be(100m);
        result.Points[^1].PortfolioValue.Should().Be(110m);
        result.HasUncertifiedSplitPrices.Should().BeFalse();
        result.LeftOut.MaximumPercent.Should().Be(0.04m);
        result.LeftOut.Splits.Should().Equal(new BacktestBlockingSplit(Tiny, SecondDay.AddDays(3)));
        result.Coverage.AverageLongPercent.Should().Be(99.96m);
        result.Coverage.AverageUnpricedPercent.Should().Be(0m);
    }

    [Fact]
    public void CalculateBySeries_NobodyAskedForAPartialResult_RefusesTheWindow()
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));

        var result = Run(
            [Portfolio(SecondReport, (Large, 999_600), (Tiny, 400))],
            allowPartial: false
        );

        result.HasUncertifiedSplitPrices.Should().BeTrue();
        result.Points.Should().BeEmpty();
        result.LeftOut.Should().BeNull();
    }

    [Fact]
    public void CalculateBySeries_NothingCrosses_IsNotPartial()
    {
        var result = Run(Portfolio(SecondReport, (Large, 999_600), (Tiny, 400)));

        result.Points.Should().NotBeEmpty();
        result.LeftOut.Should().BeNull();
    }

    [Theory]
    [InlineData(300, 200, true)]
    [InlineData(300, 201, false)]
    public void CalculateBySeries_SeveralHoldingsCross_CountsThemTogetherAgainstTheLimit(
        long tiny,
        long small,
        bool partial
    )
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));
        _series[Small].Splits(SecondDay.AddDays(4));

        var result = Run(
            Portfolio(SecondReport, (Large, 1_000_000 - tiny - small), (Tiny, tiny), (Small, small))
        );

        (result.LeftOut != null).Should().Be(partial);
        result.HasUncertifiedSplitPrices.Should().Be(!partial);
        result.BlockingSplits.Should().HaveCount(partial ? 0 : 2);
    }

    // Options are not part of what the clone buys, so they must not make a holding look smaller.
    [Fact]
    public void CalculateBySeries_BookIsMostlyOptions_MeasuresTheHoldingAgainstWhatTheCloneBuys()
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));
        var portfolio = Portfolio(SecondReport, (Large, 99_600), (Tiny, 400));
        portfolio.Positions.Add(
            new BacktestPosition
            {
                CommonStockId = IdOf(Large),
                Value = 900_000,
                IsOption = true,
            }
        );

        Run(portfolio).HasUncertifiedSplitPrices.Should().BeTrue();
    }

    [Fact]
    public void CalculateBySeries_BenchmarkSplitsToo_RefusesTheWindow()
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));
        _series[Benchmark].Splits(SecondDay.AddDays(9));

        var result = Run(Portfolio(SecondReport, (Large, 999_600), (Tiny, 400)));

        result.HasUncertifiedSplitPrices.Should().BeTrue();
        result.LeftOut.Should().BeNull();
    }

    // The first portfolio sells the holding before it splits, so its gain there still counts.
    [Fact]
    public void CalculateBySeries_SplitInTheSecondPortfolio_KeepsTheHoldingInTheFirst()
    {
        _series[Tiny].MovesTo(200m, FirstDay.AddDays(10)).Splits(SecondDay.AddDays(3));

        var result = Run(
            Portfolio(FirstReport, (Large, 900_000), (Tiny, 100_000)),
            Portfolio(SecondReport, (Large, 999_899), (Tiny, 101))
        );

        result.Points[^1].PortfolioValue.Should().Be(110m);
        // 0.0101 percent: stated as "at most", so it is rounded up.
        result.LeftOut.MaximumPercent.Should().Be(0.02m);
        result.Coverage.MinimumLongPercent.Should().Be(99.99m);
        result.Coverage.QuartersMeasured.Should().Be(2);
    }

    // Other runs, the fund scores among them, read the same positions afterwards.
    [Fact]
    public void CalculateBySeries_PartialResult_LeavesTheCallersPortfoliosAsTheyWere()
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));
        var portfolio = Portfolio(SecondReport, (Large, 999_600), (Tiny, 400));

        Run(portfolio).LeftOut.Should().NotBeNull();

        portfolio.Positions.Should().HaveCount(2).And.OnlyContain(p => p.IsCloneable);
        Run([portfolio], allowPartial: false).HasUncertifiedSplitPrices.Should().BeTrue();
    }

    [Fact]
    public void CalculateBySeries_FilerStoppedFiling_StatesWhereThePartialResultEnds()
    {
        _series[Tiny].Splits(SecondDay.AddDays(3));
        var staleAfter = SecondDay.AddDays(HoldingsBacktestCalculator.StaleTailDays);

        var result = HoldingsBacktestCalculator.CalculateBySeries(
            [Portfolio(SecondReport, (Large, 999_600), (Tiny, 400))],
            SecondDay,
            staleAfter.AddDays(100),
            SeriesOf,
            _series[Benchmark],
            allowPartial: true
        );

        result.LeftOut.Should().NotBeNull();
        result.EndDate.Should().Be(staleAfter);
        result.TruncatedAt.Should().Be(staleAfter);
    }

    private BacktestResult Run(params BacktestQuarterSnapshot[] portfolios) =>
        Run(portfolios, allowPartial: true);

    private BacktestResult Run(BacktestQuarterSnapshot[] portfolios, bool allowPartial) =>
        HoldingsBacktestCalculator.CalculateBySeries(
            portfolios,
            HoldingsBacktestCalculator.RebalanceDateOf(portfolios[0].ReportDate),
            End,
            SeriesOf,
            _series[Benchmark],
            allowPartial
        );

    private Series SeriesOf(Guid stockId, string listedTicker) =>
        _series.Values.Single(series => IdOf(series.Ticker) == stockId);

    private static BacktestQuarterSnapshot Portfolio(
        DateOnly reportDate,
        params (string Ticker, long Value)[] positions
    ) =>
        new()
        {
            ReportDate = reportDate,
            Positions = positions
                .Select(p => new BacktestPosition
                {
                    CommonStockId = IdOf(p.Ticker),
                    Shares = 10_000,
                    Value = p.Value,
                })
                .ToList(),
        };

    private static Guid IdOf(string ticker) =>
        new(ticker.PadRight(16).Select(letter => (byte)letter).ToArray());

    /// <summary>A listing that closes at 100 every day until it moves, with splits nobody confirmed.</summary>
    private sealed class Series(string ticker) : IBacktestPriceSeries
    {
        private readonly List<DateOnly> _splits = [];
        private decimal _movedTo = 100m;
        private DateOnly _movedOn = DateOnly.MaxValue;

        public string Ticker { get; } = ticker;

        public Series MovesTo(decimal price, DateOnly date)
        {
            (_movedTo, _movedOn) = (price, date);
            return this;
        }

        public Series Splits(DateOnly date)
        {
            _splits.Add(date);
            return this;
        }

        public decimal? PriceOn(DateOnly date) => date >= _movedOn ? _movedTo : 100m;

        public DateOnly? CloseDateOn(DateOnly date) => date;

        public IEnumerable<BacktestBlockingSplit> UncertifiedSplits(DateOnly from, DateOnly to) =>
            _splits
                .Where(split => split > from && split <= to)
                .Select(split => new BacktestBlockingSplit(Ticker, split));
    }
}
