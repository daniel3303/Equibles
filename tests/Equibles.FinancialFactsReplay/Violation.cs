namespace Equibles.FinancialFactsReplay;

/// <summary>One figure the gate fails on: the figure, its filing, and what base and head serve for its period.</summary>
public sealed record Violation(
    ViolationKind Kind,
    long Cik,
    string Name,
    string Concept,
    string Unit,
    DateOnly? PeriodStart,
    DateOnly PeriodEnd,
    decimal Value,
    string Accession,
    string Form,
    decimal? BaseServed,
    decimal? HeadServed,
    string Judges
);
