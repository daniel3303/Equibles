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
    /// still listed or its successor is not, when their symbols are equal, when either is a second line (a quotation its
    /// company never asked for), or when the claim is already recorded.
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

    /// <summary>
    /// Takes back what the register was read to say of the venues' lines, except the claims it still proves, so a claim
    /// never outlives its proof. A notice's claim is the notice's to withdraw.
    /// </summary>
    public virtual async Task RetractRegister(
        IReadOnlyCollection<string> venues,
        IReadOnlyCollection<EquityListingSuccessionInput> proven,
        CancellationToken cancellationToken = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var claims = await RegisterClaims(issuers, venues).ToListAsync(cancellationToken);
        var unproven = claims.Where(claim => !StillProven(claim)).ToList();
        if (unproven.Count == 0)
            return;
        // Every claim is stored under its successor's issuer row, so the rows are locked one at a time as a claim is.
        foreach (var claim in unproven)
        {
            await using var write = scopeFactory.CreateAsyncScope();
            var held = write.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            await using var transaction = await held.BeginDirectoryIdentityHold(
                claim.Listing.Security.EquityIssuerId,
                cancellationToken
            );
            var current = await RegisterClaims(held, venues)
                .SingleOrDefaultAsync(
                    row =>
                        row.MarketIdentifierCode == claim.MarketIdentifierCode
                        && row.ReplacedIsin == claim.ReplacedIsin,
                    cancellationToken
                );
            if (current == null || StillProven(current))
                continue;
            held.RemoveListingSuccession(current);
            await held.SaveChanges();
            if (transaction != null)
                await transaction.CommitAsync(cancellationToken);
        }

        bool StillProven(EquityListingSuccession claim) =>
            StillNames(claim, claim.Listing)
            && proven.Any(pair =>
                pair.MarketIdentifierCode == claim.MarketIdentifierCode
                && pair.ReplacedIsin == claim.ReplacedIsin
                && pair.SuccessorIsin == claim.SuccessorIsin
                && pair.EffectiveOn == claim.EffectiveOn
            );
    }

    private static IQueryable<EquityListingSuccession> RegisterClaims(
        EquityIssuerRepository issuers,
        IReadOnlyCollection<string> venues
    ) =>
        issuers
            .GetListingSuccessions()
            .Include(claim => claim.Listing)
                .ThenInclude(listing => listing.Security)
            .Where(claim =>
                claim.Evidence == EquityListingSuccessionEvidence.InstrumentRegister
                && venues.Contains(claim.MarketIdentifierCode)
            );

    private static bool StillNames(EquityListingSuccession claim, EquityListing successor) =>
        claim.EquityListingId == successor.Id
        && claim.SuccessorIsin == successor.Security.Isin
        && claim.EquityIssuerId == successor.Security.EquityIssuerId;

    // Adds the claim to the caller's unit of work, which holds the directory. A notice governs what the register was read
    // to say of the same replaced line or the same successor, and nothing else: another line's claim under the same symbol
    // stands on its own evidence, and the symbol then names neither.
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
                && (row.ReplacedIsin == isin || row.EquityListingId == successor.Id)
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
                && StillNames(recorded, successor)
            )
                return false;
        }
        else if (related.Count > 0)
            return false;
        // The successor answers its own symbol as a live line does, and a second line (one the company never asked for)
        // neither replaces a line nor is replaced by one: the share's home line says what became of it.
        if (ticker == successor.Ticker || replaced.IsSecondLine || successor.IsSecondLine)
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
        recorded.SuccessorIsin = successor.Security.Isin;
        recorded.EquityIssuerId = successor.Security.EquityIssuerId;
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
