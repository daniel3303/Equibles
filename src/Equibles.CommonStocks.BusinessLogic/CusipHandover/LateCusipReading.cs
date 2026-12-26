namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The price test of one quarter-end under one way of reading the filed values.</summary>
public sealed record LateCusipReading
{
    /// <summary>The late rows with a usable price.</summary>
    public int PricedRows { get; init; }

    /// <summary>Those that repeat an earlier price and so say nothing about this quarter-end.</summary>
    public int StaleRows { get; init; }

    /// <summary>Those at the live number's price.</summary>
    public int FitRows { get; init; }

    /// <summary>The most of the others that agree with each other on a price.</summary>
    public int GroupSize { get; init; }

    /// <summary>The median price of that group; null when there is none.</summary>
    public decimal? GroupPrice { get; init; }

    public bool IsTested { get; init; }

    /// <summary>Enough late rows share a price that is not the issuer's.</summary>
    public bool IsBreached { get; init; }

    /// <summary>Tested without a breach, with enough rows at the live number's price to count towards a release.</summary>
    public bool IsClean { get; init; }

    /// <summary>A breach here or earlier stands: no two clean tests in a row have followed it.</summary>
    public bool IsHeld { get; init; }
}
