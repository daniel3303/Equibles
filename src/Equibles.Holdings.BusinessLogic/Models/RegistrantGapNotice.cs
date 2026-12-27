namespace Equibles.Holdings.BusinessLogic.Models;

/// <summary>
/// The quarters for which 13F filings report the ticker's shares while the ticker was another
/// company's. They are not the issuer's holders.
/// </summary>
/// <param name="Ticker">The issuer's main US ticker.</param>
/// <param name="FirstOwnQuarter">The first quarter with holders of the issuer's own.</param>
/// <param name="AffectedQuarters">How many earlier quarters belong to the other company.</param>
/// <param name="IsEvidenceUnread">No filing about the change of company was read yet, so this can still change.</param>
public sealed record RegistrantGapNotice(
    string Ticker,
    DateOnly FirstOwnQuarter,
    int AffectedQuarters,
    bool IsEvidenceUnread
);
