namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>What a guard said and the figures it said it from, so the decision can be checked on its own.</summary>
/// <param name="Figures">
/// The cover page count; or the usual income and earnings per share, with a cover count that had a say; or the cost of the
/// shares.
/// </param>
/// <param name="Close">The close the cost was measured with, on the share basis of the filing.</param>
public sealed record ShareCountScaleGuardReading(
    ShareCountScaleGuard Says,
    IReadOnlyList<ShareCountFigure> Figures,
    decimal? Close = null
)
{
    public static ShareCountScaleGuardReading Silent { get; } =
        new(ShareCountScaleGuard.Silent, []);
}
