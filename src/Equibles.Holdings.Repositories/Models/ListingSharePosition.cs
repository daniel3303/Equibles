namespace Equibles.Holdings.Repositories.Models;

/// <summary>One 13F common-share row of one listed security, with the filer it belongs to.</summary>
public sealed class ListingSharePosition
{
    public Guid InstitutionalHolderId { get; init; }
    public DateOnly ReportDate { get; init; }

    /// <summary>Null for the issuer's primary listing.</summary>
    public string ListedTicker { get; init; }

    public long Shares { get; init; }
    public long Value { get; init; }

    /// <summary>The value is still pending or cannot be stated.</summary>
    public bool Unvalued { get; init; }

    public DateOnly FilingDate { get; init; }
    public string AccessionNumber { get; init; }
    public string HolderCik { get; init; }
    public string HolderName { get; init; }
    public string HolderStateOrCountry { get; init; }

    /// <summary>Live portfolio denominator when the summary path has already read it.</summary>
    public long EquityAum { get; init; }
}
