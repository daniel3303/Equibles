namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// A listed historical page. Date bounds are inclusive when known.
/// </summary>
public sealed record SecSubmissionsArchivePage(
    string Name,
    DateOnly? FilingFrom,
    DateOnly? FilingTo,
    int? FilingCount,
    long? SizeBytes
);
