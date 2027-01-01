using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

/// <summary>
/// One filing of a family, an original Form 3, 4 or 5 or an amendment of it, with the rows it
/// reports. A row's <see cref="InsiderTransaction.ReportedPricePerShare"/> holds its filed price.
/// </summary>
public sealed record InsiderFamilyFiling(
    string AccessionNumber,
    DateOnly FilingDate,
    bool IsAmendment,
    bool DeclaresNoSecurities,
    IReadOnlyList<InsiderTransaction> Rows
);

/// <summary>
/// An earlier row an amendment replaced. <paramref name="Amended"/> is null for a holding, and where
/// several rows of one trade key were replaced together, as the filings do not say which became which.
/// </summary>
public sealed record InsiderRowReplacement(
    InsiderTransaction Original,
    InsiderTransaction Amended,
    InsiderReplacementRule Rule
);

/// <summary>Why an amendment took an earlier row's place.</summary>
public enum InsiderReplacementRule
{
    /// <summary>A trade equal in every value, or of the same key.</summary>
    SameTrade,

    /// <summary>A trade whose day or code was corrected, at the same shares and price.</summary>
    DayOrCode,

    /// <summary>A trade corrected in one part of its key.</summary>
    OnePartOfTheKey,

    /// <summary>One of several trades restated as their sum under one holder.</summary>
    FoldedHolders,

    /// <summary>A holding of a holder the amendment lists again.</summary>
    SameHolder,

    /// <summary>A holding added to another holder's.</summary>
    FoldedHolding,

    /// <summary>A holding restated by a shorter list that names other holders only.</summary>
    FewerHolders,

    /// <summary>A holding whose holder's balance an amended trade states.</summary>
    ClosedByTrade,

    /// <summary>A holding cleared by a declaration that no securities are owned.</summary>
    NoSecuritiesDeclared,
}

/// <summary>How much of an amendment's trades one original accounts for.</summary>
public enum InsiderTradeCoverage
{
    /// <summary>The amendment reports no trade, so they say nothing about its original.</summary>
    NoTrades,

    /// <summary>No trade of the amendment restates one of the original.</summary>
    None,

    Some,

    /// <summary>Every trade of the amendment restates its own trade of the original.</summary>
    Every,
}
