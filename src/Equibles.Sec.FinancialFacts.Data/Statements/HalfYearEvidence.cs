using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One figure of an issuer as evidence of how often it reports: which filing states it over which
/// days. Its value does not matter, so many figures of one filing are one piece of evidence.
/// </summary>
/// <param name="IsConsolidated">False for a segment's or another dimension's figure.</param>
public sealed record HalfYearEvidence(
    string AccessionNumber,
    DocumentType Form,
    int FiscalYear,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    bool IsConsolidated,
    HalfYearEvidenceKind Kind
);
