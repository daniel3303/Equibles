namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Pre-resolved concept ids for the four standard alias sets checked by
/// <see cref="OperatingIncomeMistag"/>, so the verdict can bind <c>uuid[]</c> parameters instead of
/// querying <c>FinancialConcept</c>.
/// </summary>
public readonly record struct OperatingIncomeMistagConceptIds(
    Guid[] IncomeIds,
    Guid[] TotalIds,
    Guid[] RevenueIds,
    Guid[] TopLineIds
);
