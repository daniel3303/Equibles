namespace Equibles.Sec.HostedService.Models;

/// <summary>A departed filer with no filing sync stamp, and its retired listing's delisting date.</summary>
internal sealed record DepartedFilerCandidate(Guid IssuerId, DateOnly? DelistedOn);

/// <summary>A departed filer due its history pass, read through <paramref name="FiledThrough"/>.</summary>
internal sealed record DepartedFilerTarget(Guid IssuerId, DateOnly FiledThrough);

/// <summary>
/// One cycle's departed filer selection: the filers it reads, how many were due, and the two kinds
/// it skips (no delisting date to bound the read; a bound before the sync floor).
/// </summary>
internal sealed record DepartedFilerSelection(
    IReadOnlyList<DepartedFilerTarget> Selected,
    int Waiting,
    int Undated,
    int BeforeFloor
);

/// <summary>State of the departed filer pass in flight.</summary>
internal sealed class DepartedFilerPass(DateOnly filedThrough)
{
    public DateOnly FiledThrough { get; } = filedThrough;

    // True when EDGAR did not serve the record or a filing list, so the filer is not stamped.
    public bool Unread { get; set; }
}
