using Equibles.Sec.FinancialFacts.Data.Enums;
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

    public InlinePresentationReading ForRegistrant(
        RegistrantClaim claim,
        FilingRegistrants registrants,
        string issuerCik
    )
    {
        if (claim == null || Conflicts.Count == 0)
            return this;
        if (claim.Role == FilingRegistrantRole.Unresolved)
            return Empty;

        if (claim.Role == FilingRegistrantRole.CoRegistrant)
        {
            var owned = new List<InlinePresentationConflict>();
            foreach (var conflict in Conflicts)
            {
                var fact = RegistrantOwnership.OwnFigure(conflict.Fact, claim.Member, issuerCik);
                if (fact != null)
                    owned.Add(conflict with { Fact = fact });
            }
            return this with { Conflicts = owned };
        }

        // The filer's extraction also indexes the other registrants' full-dimensional tags. Only
        // their own copies can attest to the presentation of those figures under the reduced key.
        var otherMembers = registrants.Members.Select(member => member.Member).ToHashSet();
        return this with
        {
            Conflicts = Conflicts
                .Where(conflict =>
                    !conflict.Fact.Dimensions.Any(dimension =>
                        dimension.Axis == RegistrantOwnership.LegalEntityAxis
                        && otherMembers.Contains(dimension.Member)
                    )
                )
                .ToList(),
        };
    }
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
    IReadOnlyList<IReadOnlyList<InlinePresentationOccurrence>> CycleGroups,
    decimal? PersistedValue = null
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
    bool AgreesWithTag,
    string ProvenPresentedMember
);
