using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What <see cref="FinancialFactSeriesShaper.SelectAnnual"/> decided for one fiscal year, with the evidence behind it.
/// Every list is in an order the input rows do not affect. A year with no full-year flow has no winner and empty lists.
/// </summary>
public sealed class AnnualFactSelection
{
    internal static readonly AnnualFactSelection Empty = new();

    /// <summary>The fact that states the year, or null when the year is withheld or has no full-year flow.</summary>
    public FinancialFact Winner { get; internal init; }

    /// <summary>
    /// Every fact tied for first through accession, duplicates included. They all state the winner's
    /// value and unit, unless the year is withheld.
    /// </summary>
    public IReadOnlyList<FinancialFact> EquallyRanked { get; internal init; } = [];

    /// <summary>
    /// Every fact tied for first on period end, form rank, concept priority and filing date, before
    /// accession separates same-day filings. Read a question accession must not settle, such as the
    /// currency of the year, off this list.
    /// </summary>
    public IReadOnlyList<FinancialFact> TiedBeforeAccession { get; internal init; } = [];

    /// <summary>The distinct figures equally ranked facts disagree on; empty unless the year is withheld.</summary>
    public IReadOnlyList<(decimal Value, string Unit)> ConflictingValues { get; internal init; } =
    [];

    /// <summary>True when equally ranked facts disagree, so no figure is published for the year.</summary>
    public bool IsWithheld => ConflictingValues.Count > 0;
}
