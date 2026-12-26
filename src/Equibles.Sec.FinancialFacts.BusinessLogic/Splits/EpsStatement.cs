namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// A numerator explicitly tied to this EPS line by its own statement, with the event date only
/// when the issuer identifies it. A generic profit line or an inferred date cannot supply this.
/// </summary>
public sealed record EpsStatement(
    decimal Value,
    int? Decimals,
    string Currency,
    DateOnly? EventDate = null
);
