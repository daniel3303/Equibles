using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// The only writer of <see cref="EquityListingSuccession"/>. It decides nothing about whether one line replaced another;
/// it checks that both lines are stored as the evidence describes them and keeps one claim per replaced line.
/// </summary>
[Service]
public class EquityListingSuccessionManager(IServiceScopeFactory scopeFactory)
{
    /// <summary>
    /// Records a succession between two lines already stored. Returns false, storing nothing, while the replaced line is
    /// still listed or its successor is not, when their symbols are equal, or when the claim is already recorded.
    /// </summary>
    public virtual async Task<bool> Record(
        EquityListingSuccessionInput input,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuerId = await Successors(issuers, input)
            .Select(line => (Guid?)line.Security.EquityIssuerId)
            .FirstOrDefaultAsync(cancellationToken);
        if (issuerId == null)
            return false;
        await using var transaction = await issuers.BeginDirectoryIdentityHold(
            issuerId.Value,
            cancellationToken
        );
        if (transaction == null)
            throw new InvalidOperationException(
                "A listing succession requires an independent relational transaction."
            );
        var successors = await Successors(issuers, input).Take(2).ToListAsync(cancellationToken);
        if (successors is not [var successor])
            return false;
        var replaced = await issuers
            .GetListings()
            .Include(line => line.Security)
            .Where(line =>
                line.MarketIdentifierCode == input.MarketIdentifierCode
                && line.Security.Isin == input.ReplacedIsin
            )
            .ToListAsync(cancellationToken);
        if (
            replaced.Count == 0
            || replaced.Any(line =>
                line.Active
                || line.IdentityState != EquityIdentityState.Verified
                || line.Security.EquityIssuerId != successor.Security.EquityIssuerId
                || line.Ticker != replaced[0].Ticker
            )
            || input.StatedTicker != null && input.StatedTicker != replaced[0].Ticker
        )
            return false;
        var stored = await Store(
            issuers,
            replaced[0],
            successor,
            input.Evidence,
            input.EvidenceSource,
            input.EffectiveOn,
            cancellationToken
        );
        await issuers.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return stored;
    }

    // Adds the claim to the caller's unit of work, which holds the directory. A notice governs: it takes the place of what
    // the register was read to say of either line or of the symbol, and the register never answers beside one.
    internal static async Task<bool> Store(
        EquityIssuerRepository issuers,
        EquityListing replaced,
        EquityListing successor,
        EquityListingSuccessionEvidence evidence,
        string evidenceSource,
        DateOnly effectiveOn,
        CancellationToken cancellationToken
    )
    {
        var (venue, isin, ticker) = (
            replaced.MarketIdentifierCode,
            replaced.Security.Isin,
            replaced.Ticker
        );
        var related = await issuers
            .GetListingSuccessions()
            .Where(row =>
                row.MarketIdentifierCode == venue
                && (
                    row.ReplacedIsin == isin
                    || row.Ticker == ticker
                    || row.EquityListingId == successor.Id
                )
            )
            .ToListAsync(cancellationToken);
        var recorded = related.SingleOrDefault(row => row.ReplacedIsin == isin);
        if (evidence == EquityListingSuccessionEvidence.ExchangeNotice)
        {
            foreach (
                var read in related.Where(row =>
                    row.Evidence == EquityListingSuccessionEvidence.InstrumentRegister
                    && row != recorded
                )
            )
                issuers.RemoveListingSuccession(read);
            if (
                recorded?.Evidence == EquityListingSuccessionEvidence.ExchangeNotice
                && recorded.EquityListingId == successor.Id
            )
                return false;
        }
        else if (
            recorded != null
            || related.Any(row =>
                row.Evidence == EquityListingSuccessionEvidence.ExchangeNotice
                || row.EquityListingId == successor.Id
            )
        )
            return false;
        // The successor answers its own symbol as a live line does.
        if (ticker == successor.Ticker)
        {
            if (recorded != null)
                issuers.RemoveListingSuccession(recorded);
            return false;
        }
        if (recorded == null)
        {
            recorded = new EquityListingSuccession
            {
                MarketIdentifierCode = venue,
                ReplacedIsin = isin,
            };
            issuers.AddListingSuccession(recorded);
        }
        recorded.Ticker = ticker;
        recorded.Listing = successor;
        recorded.EquityListingId = successor.Id;
        recorded.Evidence = evidence;
        recorded.EvidenceSource = evidenceSource;
        recorded.EffectiveOn = effectiveOn;
        recorded.RecordedAt = DateTime.UtcNow;
        return true;
    }

    private static IQueryable<EquityListing> Successors(
        EquityIssuerRepository issuers,
        EquityListingSuccessionInput input
    ) =>
        issuers
            .GetListings()
            .Include(line => line.Security)
            .Where(line =>
                line.Active
                && line.IdentityState == EquityIdentityState.Verified
                && line.MarketIdentifierCode == input.MarketIdentifierCode
                && line.Security.Isin == input.SuccessorIsin
            )
            .OrderBy(line => line.Id);
}
