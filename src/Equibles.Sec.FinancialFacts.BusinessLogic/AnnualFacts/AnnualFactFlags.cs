namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>What the tools say beside an <see cref="AnnualFact"/>.</summary>
[Flags]
public enum AnnualFactFlags
{
    None = 0,

    /// <summary>
    /// The figure carries the sign its filing's own totals prove, opposite to the tag; the tools add the note they
    /// add for such a net income (OwnersProfitSign).
    /// </summary>
    SignCorrected = 1,
}
