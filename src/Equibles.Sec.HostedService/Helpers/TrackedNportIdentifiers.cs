using Equibles.CommonStocks.Repositories;
using Equibles.Sec.Data.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// The identifiers a sweep-discovered Form NPORT-P line is kept by: any tracked security's CUSIP,
/// or, for a line that states no real CUSIP, the ISIN of a security listed in the US. A filer
/// that has no CUSIP for a foreign-domiciled US listing reports it by ISIN alone, and the
/// readers match those lines by the security's ISIN. A derivative rarely states either, so it is
/// kept for being one (<see cref="Keeps"/>).
/// </summary>
internal sealed class TrackedNportIdentifiers
{
    private TrackedNportIdentifiers(HashSet<string> cusips, HashSet<string> usIsins)
    {
        Cusips = cusips;
        UsIsins = usIsins;
    }

    public HashSet<string> Cusips { get; }

    public HashSet<string> UsIsins { get; }

    public bool IsEmpty => Cusips.Count == 0 && UsIsins.Count == 0;

    public static async Task<TrackedNportIdentifiers> Load(
        EquityIssuerRepository stockRepository,
        CancellationToken cancellationToken
    )
    {
        var cusips = await stockRepository
            .GetSecurities()
            .Where(security => security.Cusip != null && security.Cusip != "")
            .Select(security => security.Cusip)
            .ToListAsync(cancellationToken);
        // A security listed only outside the US has no reader matching its lines by ISIN here.
        var usIsins = await stockRepository
            .GetSecurities()
            .Where(security =>
                security.Isin != null
                && security.Isin != ""
                && security.Listings.Any(listing => listing.MarketCountryCode == "US")
            )
            .Select(security => security.Isin)
            .ToListAsync(cancellationToken);
        return new TrackedNportIdentifiers(
            new HashSet<string>(cusips, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(usIsins, StringComparer.OrdinalIgnoreCase)
        );
    }

    /// <summary>
    /// Whether a narrowed schedule keeps the line: a tracked position or any derivative contract.
    /// </summary>
    public bool Keeps(NportHolding holding) => holding.Derivatives.Count > 0 || IsTracked(holding);

    /// <summary>
    /// Whether the line carries a tracked CUSIP, or carries a US-listed security's ISIN with no
    /// real CUSIP stated. A real CUSIP we do not track is not rescued by its ISIN.
    /// </summary>
    public bool IsTracked(NportHolding holding) =>
        (!string.IsNullOrEmpty(holding.Cusip) && Cusips.Contains(holding.Cusip))
        || (
            !NportCusip.IsFiled(holding.Cusip)
            && !string.IsNullOrEmpty(holding.Isin)
            && UsIsins.Contains(holding.Isin)
        );
}
