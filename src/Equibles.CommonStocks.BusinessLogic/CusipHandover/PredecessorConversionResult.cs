namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

public enum PredecessorConversionResult
{
    Converted,

    /// <summary>The proof, read again under the locks, no longer holds.</summary>
    NotProven,

    /// <summary>Another issuer holds one of the numbers, or the one it led to.</summary>
    HeldElsewhere,

    /// <summary>The number identifies a listing that still trades.</summary>
    StillTrading,

    /// <summary>The issuer, or the record that held the number, is gone.</summary>
    Gone,
}
