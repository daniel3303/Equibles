namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// Narrows a list of crowdfunding offerings. Every member is optional; text matches ignore case.
/// </summary>
public record CrowdfundingOfferingFilter
{
    /// <summary>Words of the issuer's name, or its CIK.</summary>
    public string Search { get; init; }

    /// <summary>Words of the funding portal's name, or its CIK.</summary>
    public string FundingPortal { get; init; }

    /// <summary>The security category as filed, e.g. "Common Stock" or "Debt".</summary>
    public string SecurityType { get; init; }

    /// <summary>The state or country of the issuer's address as filed, e.g. "CA".</summary>
    public string State { get; init; }

    /// <summary>Lowest target amount in US dollars.</summary>
    public decimal? MinTargetAmount { get; init; }

    /// <summary>Highest target amount in US dollars.</summary>
    public decimal? MaxTargetAmount { get; init; }

    public DateOnly? FiledFrom { get; init; }

    public DateOnly? FiledTo { get; init; }
}
