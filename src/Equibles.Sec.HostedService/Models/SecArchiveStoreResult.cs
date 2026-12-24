using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Models;

/// <summary>What storage did with one submission, and the document it created, if any.</summary>
internal sealed record SecArchiveStoreResult(
    SecArchiveStoreOutcome Outcome,
    Guid? NewDocumentId = null
)
{
    /// <summary>True when the filing's content is held, whoever wrote it.</summary>
    public bool Stored =>
        Outcome is SecArchiveStoreOutcome.Stored or SecArchiveStoreOutcome.AlreadyHeld;
}
