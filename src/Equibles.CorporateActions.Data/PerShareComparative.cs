namespace Equibles.CorporateActions.Data;

/// <summary>
/// One issuer's per-share figure as one filing states it. Two of them are comparable only on the
/// same concept, unit (which carries the currency), share class and period.
/// </summary>
public readonly record struct PerShareComparative(
    Guid ConceptId,
    string Unit,
    string ShareClass,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateOnly FiledDate,
    string AccessionNumber,
    decimal Value
);
