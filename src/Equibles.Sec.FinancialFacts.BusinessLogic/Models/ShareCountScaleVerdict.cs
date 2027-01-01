using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>How one contradicted share count is read, and why.</summary>
/// <param name="Factor">What the filed count is multiplied by; null when the proofs disagree on it.</param>
public sealed record ShareCountScaleVerdict(
    ShareCountFamily Family,
    ShareCountFigure Count,
    ShareCountScaleOutcome Outcome,
    ShareCountScaleReason Reason,
    decimal? Factor,
    IReadOnlyList<ShareCountScaleProof> Proofs,
    ShareCountScaleGuard Guard
)
{
    /// <summary>The count at its proven scale, or null when it is not corrected.</summary>
    public decimal? Proven =>
        Outcome == ShareCountScaleOutcome.ReadAtProvenScale ? Count.Value * Factor : null;

    /// <summary>The first day on which every proof and the count itself had been filed.</summary>
    public DateOnly KnownOn => Proofs.Select(proof => proof.KnownOn).Append(Count.Filed).Max();
}
