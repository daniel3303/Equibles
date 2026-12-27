namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>One dimensionless comparison fact and its place in the measure's concept order.</summary>
public sealed record ConsolidatedRevenueRow(
    DateOnly? PeriodStart,
    DateOnly PeriodEnd,
    string Unit,
    decimal Value,
    DateOnly FiledDate,
    int ConceptRank,
    Guid ConceptId = default,
    Guid? DocumentId = null,
    Guid FactId = default
);
