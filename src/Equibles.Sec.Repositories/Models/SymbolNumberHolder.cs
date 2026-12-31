namespace Equibles.Sec.Repositories.Models;

/// <summary>Whose a number settled under a reused symbol is, seen from the active listing.</summary>
public enum SymbolNumberHolder
{
    /// <summary>No stored number of any company is this one.</summary>
    Nobody,

    /// <summary>The active company's, and no other's.</summary>
    Own,

    /// <summary>The active company's and another's.</summary>
    Shared,

    /// <summary>One other company's, whose only US listing with the exact symbol is delisted.</summary>
    Closed,

    /// <summary>One other company's, which has several US listings with the exact symbol.</summary>
    SeveralListings,

    /// <summary>Other companies' without a closed listing it could be placed under.</summary>
    Others,
}
