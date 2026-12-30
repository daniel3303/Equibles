namespace Equibles.Holdings.Repositories.Models;

public class BacktestResult
{
    public DateOnly StartDate { get; set; }

    public DateOnly EndDate { get; set; }

    public List<BacktestPoint> Points { get; set; } = [];

    public BacktestStrategySummary PortfolioSummary { get; set; } = new();

    public BacktestStrategySummary BenchmarkSummary { get; set; } = new();

    public string Reason { get; set; }

    public bool HasUncertifiedSplitPrices { get; set; }

    /// <summary>
    /// Every split behind <see cref="HasUncertifiedSplitPrices"/>, of all portfolios the window
    /// would hold and of the benchmark, oldest first.
    /// </summary>
    public List<BacktestBlockingSplit> BlockingSplits { get; set; } = [];

    /// <summary>
    /// Set when this is a partial result, which only a caller that asked for one receives. A
    /// surface shows <see cref="BacktestLeftOut.Note"/> with every figure of it, and nothing that
    /// ranks or compares filers reads it.
    /// </summary>
    public BacktestLeftOut LeftOut { get; set; }

    /// <summary>
    /// The holdings whose listing ended while the clone held them, or null when there are none. A
    /// surface shows <see cref="BacktestUnresolvedExits.Note"/> with the return, because the return
    /// carries them at their last traded close.
    /// </summary>
    public BacktestUnresolvedExits UnresolvedExits { get; set; }

    /// <summary>
    /// How much of the filer's reported book the simulation actually tracked. Null when nothing was
    /// simulated. A surface that shows the return must show this too — see
    /// <see cref="BacktestCoverage"/>.
    /// </summary>
    public BacktestCoverage Coverage { get; set; }

    /// <summary>
    /// Set when the requested window ran past the point where the filer's portfolio stopped being
    /// current and the simulation was cut short there. Null when the window was honoured in full.
    /// </summary>
    public DateOnly? TruncatedAt { get; set; }
}
