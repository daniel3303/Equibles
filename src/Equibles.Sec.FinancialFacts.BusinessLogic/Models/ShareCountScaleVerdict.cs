using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// How one contradicted share count is read from one day to another, and why. Its proofs and its guard are those of the
/// first day, so nothing filed later ever stands behind it.
/// </summary>
/// <param name="Factor">What the filed count is multiplied by; null when the proofs disagree on it.</param>
public sealed record ShareCountScaleVerdict(
    ShareCountFamily Family,
    ShareCountFigure Count,
    ShareCountScaleOutcome Outcome,
    ShareCountScaleReason Reason,
    decimal? Factor,
    IReadOnlyList<ShareCountScaleProof> Proofs,
    ShareCountScaleGuardReading Guard
)
{
    /// <summary>
    /// The figures that support the count as filed: earnings with their earnings per share, cover page counts on the same
    /// shares, or counts of the programme it adds up with whose own price speaks for their filed scale. Any of them stops a
    /// correction.
    /// </summary>
    public IReadOnlyList<ShareCountFigure> ForFiled { get; init; } = [];

    /// <summary>
    /// The programme's counts that it adds up with as filed. They add up at every scale, so they only matter where no price
    /// speaks.
    /// </summary>
    public IReadOnlyList<ShareCountFigure> AddingUp { get; init; } = [];

    /// <summary>The prices that made counts of the programme support the one as filed.</summary>
    public IReadOnlyList<ShareCountScaleGuardReading> SupportingPrices { get; init; } = [];

    /// <summary>The splits recorded by the first day, which were looked at for one as large as the scale.</summary>
    public IReadOnlyList<ShareCountSplit> Splits { get; init; } = [];

    /// <summary>The first day on which what had been filed supports the verdict.</summary>
    public DateOnly KnownFrom { get; init; }

    /// <summary>The day later evidence changed it; null while it stands.</summary>
    public DateOnly? KnownUntil { get; init; }

    public bool Stands => KnownUntil == null;

    /// <summary>The count at its proven scale, or null when it is not corrected.</summary>
    public decimal? Proven =>
        Outcome == ShareCountScaleOutcome.ReadAtProvenScale ? Count.Value * Factor : null;
}
