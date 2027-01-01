using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What <see cref="LateCusipRule"/> finds at one quarter-end after a number's change.</summary>
public sealed record LateCusipFigures
{
    public required DateOnly ReportDate { get; init; }

    /// <summary>The number of the chain in use at the quarter-end; null when none had started.</summary>
    public string LiveCusip { get; init; }

    public bool IsFirstQuarter { get; init; }

    public int LateFilers { get; init; }

    public int LiveFilers { get; init; }

    /// <summary>The filers of the live number that have a usable price there and no late row.</summary>
    public int LivePriceFilers { get; init; }

    public int FilersWithBoth { get; init; }

    /// <summary>The median price of <see cref="LivePriceFilers"/>; null when they are too few.</summary>
    public decimal? LivePrice { get; init; }

    /// <summary>Why <see cref="Main"/> is not tested; null when it is.</summary>
    public LateCusipUntestedReason? UntestedReason { get; init; }

    /// <summary>
    /// New shares for each old one over the split events since the change; null without one, or when a
    /// ratio is not known.
    /// </summary>
    public decimal? SplitFactor { get; init; }

    /// <summary>The late rows whose count was still from before the split events.</summary>
    public int UnitsConverted { get; init; }

    /// <summary>The late rows whose price fits neither side of the split events; they are tested as filed.</summary>
    public int UnitsUnclear { get; init; }

    /// <summary>Each value in the unit of its filing date, with the counts checked against the split events.</summary>
    public required LateCusipReading Main { get; init; }

    /// <summary>Each value in the unit nearer the live price, with the counts as filed.</summary>
    public required LateCusipReading Nearest { get; init; }

    /// <summary>The two readings disagree on whether the quarter-end is tested, breached, clean or held.</summary>
    public bool ReadingsDiffer =>
        (Main.IsTested, Main.IsBreached, Main.IsClean, Main.IsHeld)
        != (Nearest.IsTested, Nearest.IsBreached, Nearest.IsClean, Nearest.IsHeld);
}
