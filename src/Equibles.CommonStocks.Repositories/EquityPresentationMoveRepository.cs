using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

/// <summary>The trail of presentation moves (<see cref="EquityPresentationMove"/>).</summary>
public class EquityPresentationMoveRepository : BaseRepository<EquityPresentationMove>
{
    public EquityPresentationMoveRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>Moves whose withheld market cap nothing has settled yet, oldest first.</summary>
    public IQueryable<EquityPresentationMove> GetUnsettledWithholdings() =>
        GetAll()
            .Where(move => move.SettledAt == null && move.WithheldMarketCapitalization > 0)
            .OrderBy(move => move.MovedAt)
            .ThenBy(move => move.Id);

    /// <summary>
    /// Lines that once presented their company and present it no longer. A line since moved to another company's
    /// security is not one: its old company's page is no longer its page.
    /// </summary>
    public IQueryable<FormerPresentation> GetFormerPresentations() =>
        GetAll()
            .Where(move =>
                move.Issuer.Presentation != null
                && move.Issuer.Presentation.EquityListingId != move.FromListingId
                && DbContext
                    .Set<EquityListing>()
                    .Any(listing =>
                        listing.Id == move.FromListingId
                        && listing.Security.EquityIssuerId == move.EquityIssuerId
                    )
            )
            .Select(move => new FormerPresentation
            {
                ListingId = move.FromListingId,
                EquityIssuerId = move.EquityIssuerId,
            })
            .Distinct();

    /// <summary>Settles a move's withholding; false when another pass settled it first.</summary>
    public async Task<bool> Settle(
        EquityPresentationMove move,
        DateTime settledAt,
        CancellationToken cancellationToken = default
    )
    {
        var unsettled = GetAll().Where(row => row.Id == move.Id && row.SettledAt == null);
        if (DbContext.Database.IsRelational())
            return await unsettled.ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.SettledAt, settledAt),
                    cancellationToken
                ) == 1;
        var tracked = await unsettled.SingleOrDefaultAsync(cancellationToken);
        if (tracked == null)
            return false;
        tracked.SettledAt = settledAt;
        await DbContext.SaveChangesAsync(cancellationToken);
        return true;
    }
}
