namespace Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;

/// <summary>What a tool's reading asks of an <see cref="INotedFigureSource"/> beyond the issuer and the concepts.</summary>
public sealed record NotedFigureReadContext
{
    /// <summary>
    /// The day the answer is given as of; null reads everything held today. The host decides from what was filed by
    /// that day alone: a later filing may neither add a figure nor take away, relabel or replace an earlier one.
    /// </summary>
    public DateOnly? KnownOn { get; init; }
}
