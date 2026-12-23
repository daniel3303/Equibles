#nullable enable

using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Experimental rename evidence for one exact raw axis and reporting scope.</summary>
public sealed record RevenueAxisRenameEvidence(
    string IssuerId,
    string Axis,
    IReadOnlyList<ParsedXbrlDimension> Qualifiers,
    string Unit,
    RevenueBreakdownMeasure Measure,
    string Concept,
    string? ConceptNamespace,
    IReadOnlyList<RevenueRenameObservation> Observations,
    IReadOnlyList<RevenueRenamePairEvidence> Pairs,
    RevenueRenameAnalysisStatus Status
);
