namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// A cover page, or a balance sheet that stands in for it, that very probably still counts the wrong shares, in a
/// report without the figures to prove the right count. Neither number may then stand for the company's shares
/// outstanding: not the report's, and not the last proven one, which misses every sale and buyback since.
/// </summary>
/// <param name="Reason">What was wrong with the count when it was last proven.</param>
/// <param name="CoverShares">The common stock the report states.</param>
/// <param name="MovedShares">The shares it counts beyond, or leaves out of, the right count by the last proof.</param>
/// <param name="ProvenAsOf">
/// The day of the last count known to be right, or null where this report alone shows that a class is missing.
/// </param>
public sealed record UnprovenShareCount(
    ShareCountCorrectionReason Reason,
    decimal CoverShares,
    decimal MovedShares,
    DateOnly? ProvenAsOf
);

/// <summary>
/// What a company's reports show about the count of one cover page. Exactly one of the two is set: the corrected
/// count, or why no count is known.
/// </summary>
public sealed record ShareCountFinding(ShareCountCorrection Correction, UnprovenShareCount Unproven)
{
    public static ShareCountFinding Of(ShareCountCorrection correction) => new(correction, null);

    public static ShareCountFinding Of(UnprovenShareCount unproven) => new(null, unproven);
}
