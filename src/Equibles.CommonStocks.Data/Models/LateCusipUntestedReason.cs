namespace Equibles.CommonStocks.Data.Models;

/// <summary>Why the positions still reported under a replaced number cannot be tested at a quarter-end.</summary>
public enum LateCusipUntestedReason
{
    /// <summary>No number after it had started.</summary>
    NoLiveNumber,

    /// <summary>Too few filers price the number in use.</summary>
    NoLivePrice,

    /// <summary>Too few late rows have a price of their own quarter.</summary>
    TooFewRows,
}
