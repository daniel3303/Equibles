namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// The listed companies a subaward party can name: the exact normalised-name lookup of the
/// United States directory, and which of those companies EDGAR places in the United States.
/// </summary>
public sealed record SubcontractIssuerDirectory(
    IReadOnlyDictionary<string, Guid> Names,
    IReadOnlySet<Guid> UnitedStatesDomiciled
);
