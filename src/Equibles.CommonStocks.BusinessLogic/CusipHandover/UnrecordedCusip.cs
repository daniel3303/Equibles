namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// A number the fails archive has and no record holds, offered to one issuer. Being offered proves
/// nothing about whose number it is.
/// </summary>
public sealed record UnrecordedCusip
{
    public required Guid IssuerId { get; init; }

    public required string Cusip { get; init; }

    /// <summary>The issuer's main symbol when the number traded under it, else the latest symbol it was offered through.</summary>
    public required string Symbol { get; init; }

    /// <summary>The issuer's own cover page states the symbol while the number traded under it.</summary>
    public bool IsStated { get; init; }

    /// <summary>On one symbol, the number ends where one of the issuer's numbers begins.</summary>
    public bool IsContinued { get; init; }

    public DateOnly FirstSettledOn { get; init; }

    /// <summary>Last settlement day of the stretch, further symbols of the same number included.</summary>
    public DateOnly LastSettledOn { get; init; }

    public string NextCusip { get; init; }

    public DateOnly? NextStartsOn { get; init; }

    /// <summary>The number of the chain that trades at <see cref="QuarterAfter"/>; the next one can be replaced before it.</summary>
    public string NextCusipAtQuarterAfter { get; init; }

    /// <summary>The last quarter-end before the handover.</summary>
    public DateOnly QuarterBefore { get; init; }

    /// <summary>The quarter-end that follows <see cref="QuarterBefore"/>: the first after the handover, or its own day.</summary>
    public DateOnly QuarterAfter { get; init; }

    /// <summary>The next number and those that replace it in turn, in the order they start; empty when nothing follows.</summary>
    public IReadOnlyList<ChainedCusip> Chain { get; init; } = [];

    /// <summary>
    /// The numbers whose holders show whether this one's went on: those of the chain that trade at a
    /// quarter-end of the window from <see cref="QuarterAfter"/> on, or each of the issuer's own when
    /// nothing follows. The window is <see cref="UnrecordedCusipRule.ComparedQuarters"/>.
    /// </summary>
    public IReadOnlyList<string> ComparedCusips { get; init; } = [];
}
