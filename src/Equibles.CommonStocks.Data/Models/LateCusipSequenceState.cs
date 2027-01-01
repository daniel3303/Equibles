namespace Equibles.CommonStocks.Data.Models;

/// <summary>What the positions still reported under a number after its last day say of it.</summary>
public enum LateCusipSequenceState
{
    /// <summary>The number is not watched.</summary>
    Missing = 0,

    /// <summary>An elapsed quarter-end has not been decided, or the chain after the number is not complete.</summary>
    Undecided = 1,

    /// <summary>Every quarter-end is decided, and one is at another share's price.</summary>
    Held = 2,

    /// <summary>Every quarter-end is decided and none is held.</summary>
    Clean = 3,
}
