using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>The listed company a subaward party names, and what named it.</summary>
internal readonly record struct SubcontractPartyDecision(
    Guid? IssuerId,
    GovernmentSubcontractPartyMatch Match
)
{
    internal static readonly SubcontractPartyDecision None = new(
        null,
        GovernmentSubcontractPartyMatch.None
    );
}
