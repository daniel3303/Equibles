namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>What a guard said and everything it said it from, so the decision can be checked on its own.</summary>
/// <param name="Figures">
/// The cover page count; or the usual income and earnings per share, with a cover count that had a say; or the cost of the
/// shares.
/// </param>
public sealed record ShareCountScaleGuardReading(
    ShareCountScaleGuard Says,
    IReadOnlyList<ShareCountFigure> Figures
)
{
    /// <summary>
    /// The figures <see cref="Figures"/> were chosen from, themselves included: every cover page count where the filing has
    /// none of its own, and every figure whose middle one is the usual size.
    /// </summary>
    public IReadOnlyList<ShareCountFigure> ChosenFrom { get; init; } = [];

    /// <summary>The stored close the cost was measured with.</summary>
    public decimal? StoredClose { get; init; }

    /// <summary>That close on the share basis of the filing.</summary>
    public decimal? Close { get; init; }

    /// <summary>The adjustments taken out of the stored close.</summary>
    public IReadOnlyList<ShareCountSplit> TakenOut { get; init; } = [];

    public static ShareCountScaleGuardReading Silent { get; } =
        new(ShareCountScaleGuard.Silent, []);
}
