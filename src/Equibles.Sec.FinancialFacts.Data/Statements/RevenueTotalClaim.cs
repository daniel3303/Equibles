namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One filing's revenue total for one period, proven by the filing's own figures.
/// <paramref name="PartConceptIds"/> are the tags ranked above the total's that state something else,
/// and <paramref name="PlaceConceptId"/> the first of them, the tag the alias would read. Where the filing
/// states the total alone, the parts are those another filing states beside it for the period, and there
/// can be none.
/// <paramref name="NeedsStatement"/> is true where the figures alone are not enough and the filing's
/// income statement must state the same total.
/// </summary>
public sealed record RevenueTotalClaim(
    RevenueFiling Filing,
    Guid PlaceConceptId,
    IReadOnlySet<Guid> PartConceptIds,
    Guid TotalConceptId,
    decimal Part,
    decimal Total,
    RevenueIdentities Identities,
    bool NeedsStatement
);
