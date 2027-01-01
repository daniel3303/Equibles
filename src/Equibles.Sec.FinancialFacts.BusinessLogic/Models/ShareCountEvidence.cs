namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>Everything an issuer's share counts are judged on.</summary>
/// <param name="Figures">
/// All consolidated figures of <see cref="ShareCountScale.UsGaapTagsRead"/> and the cover page count, as filed.
/// </param>
/// <param name="Splits">Every recorded split.</param>
/// <param name="Filings">What is known of the filings' share classes; a filing left out counts as unread.</param>
/// <param name="TypicalClose">
/// A typical close in dollars between two days, on today's share basis, or null when none is known.
/// </param>
public sealed record ShareCountEvidence(
    IReadOnlyCollection<ShareCountFigure> Figures,
    IReadOnlyCollection<ShareCountSplit> Splits,
    IReadOnlyCollection<ShareCountFiling> Filings = null,
    Func<DateOnly, DateOnly, decimal?> TypicalClose = null
);
