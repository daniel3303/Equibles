using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>One proof of a scale and the figures it rests on.</summary>
/// <param name="Factor">What the filed count is multiplied by.</param>
/// <param name="InOwnFiling">The filing that states the count states the whole proof.</param>
public sealed record ShareCountScaleProof(
    ShareCountScaleProofKind Kind,
    decimal Factor,
    bool InOwnFiling,
    IReadOnlyList<ShareCountFigure> Figures
)
{
    /// <summary>Figures that had to agree without proving anything: the other cover page counts of the window.</summary>
    public IReadOnlyList<ShareCountFigure> Checked { get; init; } = [];

    /// <summary>The filings read to know that no class of stock is stated, for a cover page count.</summary>
    public IReadOnlyList<ShareCountFiling> Filings { get; init; } = [];

    /// <summary>The day the last of its figures was filed.</summary>
    public DateOnly KnownOn => Figures.Max(figure => figure.Filed);
}
