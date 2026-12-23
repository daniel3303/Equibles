namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Identifies the scope of a reported parent in the experimental breakdown API.</summary>
public enum RevenueParentScope
{
    /// <summary>A consolidated issuer total.</summary>
    Consolidated,

    /// <summary>A reported subtotal with explicit dimensional context.</summary>
    ScopedSubtotal,
}
