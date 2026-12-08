namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// Narrows a list of Form D notices. Every member is optional; text matches ignore case.
/// </summary>
public record FormDOfferingFilter
{
    /// <summary>Words of the issuer's name, or its CIK.</summary>
    public string Search { get; init; }

    /// <summary>The industry group as filed, e.g. "Pooled Investment Fund".</summary>
    public string IndustryGroup { get; init; }

    public DateOnly? FiledFrom { get; init; }

    public DateOnly? FiledTo { get; init; }
}
