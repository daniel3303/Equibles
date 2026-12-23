using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

public class IsinShareClassLookupRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<IsinShareClassLookup>(dbContext)
{
    /// <summary>
    /// ISINs of actively listed securities, never asked or due again, the longest-waiting first, whose
    /// issuer holds no CIK (only such an issuer can be the venue half of a company that also trades in
    /// the US under an SEC registration), or whose security trades outside the US while its issuer holds
    /// an active US line on a security without an ISIN (the same share's US line, split from it). A US
    /// share's ISIN beside the issuer's other US lines, such as its preferreds, is never one, and a second line does
    /// not make a US share trade outside the US.
    /// </summary>
    public Task<List<string>> GetDue(DateTime now, int take, CancellationToken cancellationToken) =>
        DbContext
            .Set<EquitySecurity>()
            .Where(security =>
                security.Isin != null
                && (
                    security.Issuer.Cik == null
                    || security.Listings.Any(listing =>
                        listing.Active && !listing.IsSecondLine && listing.MarketCountryCode != "US"
                    )
                        && security.Issuer.Securities.Any(other =>
                            other.Isin == null
                            && other.Listings.Any(listing =>
                                listing.Active && listing.MarketCountryCode == "US"
                            )
                        )
                )
                && security.Listings.Any(listing => listing.Active)
            )
            .Select(security => security.Isin)
            .Distinct()
            .Where(isin => !GetAll().Any(row => row.Isin == isin && row.NextAttemptAt > now))
            .OrderBy(isin =>
                GetAll()
                    .Where(row => row.Isin == isin)
                    .Select(row => (DateTime?)row.NextAttemptAt)
                    .FirstOrDefault()
                ?? DateTime.MinValue
            )
            .ThenBy(isin => isin)
            .Take(take)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The named ISINs whose answer is not due again yet and, when <paramref name="since"/> is given, was
    /// answered at or after it.
    /// </summary>
    public IQueryable<string> GetAnswered(
        IReadOnlyCollection<string> isins,
        DateTime now,
        DateTime? since = null
    ) =>
        GetAll()
            .Where(row =>
                isins.Contains(row.Isin)
                && row.NextAttemptAt > now
                && (since == null || row.CheckedAt >= since)
            )
            .Select(row => row.Isin);

    public IQueryable<IsinShareClassLookup> GetByIsins(IEnumerable<string> isins) =>
        GetAll().Where(row => isins.Contains(row.Isin));
}
