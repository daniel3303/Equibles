namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// The listed companies a subaward party can name: the exact normalised-name lookup of the
/// United States directory, which of those companies EDGAR places in the United States, and the
/// subsidiary lists of the companies SAM names as owners, by company. Null lists could not be
/// loaded, which says nothing about any owner.
/// </summary>
public sealed record SubcontractIssuerDirectory(
    IReadOnlyDictionary<string, Guid> Names,
    IReadOnlySet<Guid> UnitedStatesDomiciled,
    IReadOnlyDictionary<Guid, SubsidiaryList> SubsidiaryLists = null
)
{
    public SubsidiaryList SubsidiaryListOf(Guid issuerId) =>
        SubsidiaryLists != null && SubsidiaryLists.TryGetValue(issuerId, out var list)
            ? list
            : null;
}
