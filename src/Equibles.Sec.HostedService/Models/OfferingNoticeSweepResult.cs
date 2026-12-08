namespace Equibles.Sec.HostedService.Models;

/// <param name="Stored">Notices stored or enriched this cycle.</param>
/// <param name="Linked">Stored notices newly linked to a held issuer.</param>
/// <param name="MoreWorkQueued">The request budget ran out with days still to read.</param>
public record OfferingNoticeSweepResult(int Stored, int Linked, bool MoreWorkQueued);
