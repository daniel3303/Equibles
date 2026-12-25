namespace Equibles.CommonStocks.Data.Models;

/// <summary>The evidence a verdict on an unrecorded number went without.</summary>
[Flags]
public enum CusipUnreadEvidence
{
    None = 0,

    /// <summary>The search for ownership filings that name the number.</summary>
    Search = 1,

    /// <summary>The filing list of a CIK of the issuer.</summary>
    OwnFilingList = 2,

    /// <summary>The filing list of the registrant before it.</summary>
    PredecessorFilingList = 4,

    /// <summary>The filing lists before the day they were read back to.</summary>
    EarlierFilings = 8,

    /// <summary>The holders of the number and of the next one.</summary>
    Holders = 16,
}
