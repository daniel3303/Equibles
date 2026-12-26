using Equibles.CommonStocks.Data.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// A host's own evidence against creating, reactivating or maintaining an SEC company-directory
/// symbol claim on an issuer (<see cref="CompanySyncService"/>). With none registered nothing is suppressed.
/// </summary>
public interface ISecCompanyTickerSuppression
{
    /// <summary>
    /// Returns issuer-symbol claims that SEC's company directory must not create, reactivate,
    /// or maintain for the named issuer. Symbols are normalized with <see cref="TickerNormalizer.NormalizeDashListed"/>.
    /// </summary>
    Task<IReadOnlyCollection<SuppressedCompanyTicker>> GetSuppressedClaims(
        DbContext dbContext,
        CancellationToken cancellationToken
    );
}
