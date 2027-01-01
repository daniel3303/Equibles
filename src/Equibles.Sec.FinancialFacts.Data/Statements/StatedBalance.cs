namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What <see cref="SingleFilingSheets.ReadRows{T}"/> needs of a consolidated figure a reader projected.</summary>
public readonly record struct StatedBalance(
    Guid IssuerId,
    Guid ConceptId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Unit,
    string AccessionNumber
);
