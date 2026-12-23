#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// A raw direct observation and its member on the sole breakdown axis. The filing IDs
/// include any coherent accession/document link established by the batch. Observations
/// from rejected links carry their reported IDs. A nonempty <paramref name="Parents"/>
/// contains the original parents of its reconciled direct scheme.
/// </summary>
public sealed record RevenueRenameObservation(
    DimensionalRevenueEvidence Source,
    string Member,
    string? AccessionNumber,
    string? DocumentId,
    IReadOnlyList<RevenueParentEvidence> Parents
);
