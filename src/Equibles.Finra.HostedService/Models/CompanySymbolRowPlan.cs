using Equibles.Sec.Repositories.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>Where the rows stored under one reused symbol go.</summary>
/// <param name="Destinations">What each closed listing says about rows moved to it.</param>
public sealed record CompanySymbolRowPlan(
    ReusedCompanySymbol Symbol,
    IReadOnlyDictionary<Guid, DestinationStarts> Destinations
);
