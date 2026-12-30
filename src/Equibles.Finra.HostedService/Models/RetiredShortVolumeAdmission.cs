using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>
/// A retired listing and the dates, both inclusive, its symbol can name it. A date another listing
/// holds the symbol on is still left out (<see cref="RetiredShortVolumePlan.AdmittedOn"/>).
/// </summary>
public sealed record RetiredShortVolumeAdmission(
    EquityListingReference Listing,
    DateOnly From,
    DateOnly Through
);
