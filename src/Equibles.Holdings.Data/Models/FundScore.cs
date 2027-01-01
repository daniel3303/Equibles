using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// The most recent price-return score for an institutional filer: the hypothetical buy-and-hold
/// result of its reported 13F portfolio over a rolling window, measured against a benchmark.
/// One row per (holder, window length, benchmark) — recomputed in place, so this always holds
/// the latest score rather than a history. Alpha is the portfolio's annualised return (CAGR)
/// minus the benchmark's CAGR over the same simulated window.
/// </summary>
[Index(
    nameof(InstitutionalHolderId),
    nameof(WindowYears),
    nameof(BenchmarkTicker),
    IsUnique = true
)]
[Index(nameof(WindowYears), nameof(BenchmarkTicker), nameof(AlphaPercent))]
public class FundScore
{
    // 4: certified splits are crossed and holdings with no close on the buy date are left out.
    // 5: a score exists only for a representative clone (BacktestCoverage.IsRepresentative) over
    // at least a year, for a filer that still files.
    // 6: a listing that had ended before a rebalance is no longer bought at its last close.
    public const int CurrentCalculationVersion = 6;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid InstitutionalHolderId { get; set; }
    public virtual InstitutionalHolder InstitutionalHolder { get; set; }

    /// <summary>Benchmark the portfolio was measured against, e.g. "SPY".</summary>
    [MaxLength(16)]
    public string BenchmarkTicker { get; set; }

    /// <summary>Length of the rolling window in years, e.g. 3.</summary>
    public int WindowYears { get; set; }

    /// <summary>
    /// Basis contract used to compute this row. Version 3 uses exact-listing raw closes,
    /// excludes dividends, and never compares across a captured split.
    /// </summary>
    public int CalculationVersion { get; set; } = CurrentCalculationVersion;

    /// <summary>First day of the simulated window (the backtest's resolved start).</summary>
    public DateOnly WindowStart { get; set; }

    /// <summary>Last day of the simulated window (the backtest's resolved end).</summary>
    public DateOnly WindowEnd { get; set; }

    /// <summary>Portfolio price return over the window, excluding dividends.</summary>
    [Precision(18, 4)]
    public decimal PortfolioTotalReturnPercent { get; set; }

    /// <summary>Annualised portfolio price return over the window, excluding dividends.</summary>
    [Precision(18, 4)]
    public decimal PortfolioCagrPercent { get; set; }

    /// <summary>Benchmark price return over the window, excluding dividends.</summary>
    [Precision(18, 4)]
    public decimal BenchmarkTotalReturnPercent { get; set; }

    /// <summary>Annualised benchmark price return over the window, excluding dividends.</summary>
    [Precision(18, 4)]
    public decimal BenchmarkCagrPercent { get; set; }

    /// <summary>Portfolio CAGR minus benchmark CAGR — the alpha the ranking sorts on.</summary>
    [Precision(18, 4)]
    public decimal AlphaPercent { get; set; }

    /// <summary>Largest peak-to-trough portfolio decline over the window, as a percentage.</summary>
    [Precision(18, 4)]
    public decimal MaxDrawdownPercent { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
