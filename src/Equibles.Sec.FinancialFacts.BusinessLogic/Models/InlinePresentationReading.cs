using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

internal sealed record InlinePresentationReading(
    int FactsJudged,
    int LabelsMatched,
    int SuspectedCount,
    IReadOnlyList<InlinePresentationConflict> Conflicts
)
{
    public static InlinePresentationReading Empty { get; } = new(0, 0, 0, []);
}

internal sealed record InlinePresentationConflict(
    ParsedXbrlFact Fact,
    string Axis,
    string FiledMember,
    string PresentedMember,
    string PresentedLabel,
    FactPresentationConflictKind Kind,
    FactPresentationConflictStatus Status,
    FactPresentationConflictReason Reason,
    InlinePresentationEvidence Evidence
);

internal sealed record InlinePresentationEvidence(
    IReadOnlyList<InlinePresentationOccurrence> Occurrences,
    IReadOnlyList<IReadOnlyList<InlinePresentationOccurrence>> CycleGroups
);

internal sealed record InlinePresentationOccurrence(
    int TableOrdinal,
    string TableFingerprint,
    int RowOrdinal,
    int ColumnOrdinal,
    string ContextId,
    string ContextXml,
    string Concept,
    string Unit,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Axis,
    string FiledMember,
    string Label,
    decimal Value,
    bool AgreesWithTag
);
