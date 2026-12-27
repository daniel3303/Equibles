using Equibles.Finra.Data.Models;
using Equibles.Integrations.Finra.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>The adapter attests these bounds and exact reconciliations for this response.</summary>
public sealed record FinraDailyListConnectedCapture(
    FinraDailyListPage Page,
    DateOnly From,
    DateOnly Through,
    string SourceRevision,
    IReadOnlyList<FinraDailyListObservation> Reconciled
);
