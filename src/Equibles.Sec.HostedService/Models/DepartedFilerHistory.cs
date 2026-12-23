namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// A departed filer, its retired listing's delisting date, and when its last full enumeration began
/// (null when it was never enumerated).
/// </summary>
internal sealed record DepartedFilerCandidate(
    Guid IssuerId,
    DateOnly? DelistedOn,
    DateTime? LastSyncedAt
);

/// <summary>A departed filer due its history pass, read through <paramref name="FiledThrough"/>.</summary>
internal sealed record DepartedFilerTarget(Guid IssuerId, DateOnly FiledThrough);

/// <summary>
/// One cycle's departed filer selection: the filers it reads, how many were due a first pass and a
/// refresh, and the two kinds it skips (no delisting date to bound the read; a bound before the sync
/// floor).
/// </summary>
internal sealed record DepartedFilerSelection(
    IReadOnlyList<DepartedFilerTarget> Selected,
    int NeverEnumerated,
    int Refreshes,
    int Undated,
    int BeforeFloor
);

/// <summary>State of the departed filer pass in flight.</summary>
internal sealed class DepartedFilerPass(DateOnly filedThrough)
{
    public DateOnly FiledThrough { get; } = filedThrough;

    // True when the record, a filing list or a listed filing could not be read, so the filer is not stamped.
    public bool Unread { get; set; }
}
