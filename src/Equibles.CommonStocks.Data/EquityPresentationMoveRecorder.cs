using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.CommonStocks.Data;

/// <summary>
/// Records each move of a company's presentation in the save that makes it, whichever writer moved it
/// (<see cref="EquityPresentationMove"/>). A move onto a line of another security, currency or quote unit also withholds
/// the presented security's market cap in that save: the stored pair is stated in the presented line's currency and
/// unit, so no reader may see it beside the new line before a restatement or the price feed states it there.
/// </summary>
public sealed class EquityPresentationMoveRecorder : SaveChangesInterceptor
{
    public static EquityPresentationMoveRecorder Instance { get; } = new();

    private EquityPresentationMoveRecorder() { }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result
    )
    {
        // Without async the recording never awaits, so this wait never blocks on I/O.
        if (eventData.Context is { } context)
            Record(context, async: false, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is { } context)
            await Record(context, async: true, cancellationToken);
        return result;
    }

    private static async Task Record(
        DbContext context,
        bool async,
        CancellationToken cancellationToken
    )
    {
        var tracker = context.ChangeTracker;
        var detect = tracker.AutoDetectChangesEnabled;
        List<EntityEntry<EquityIssuerPresentation>> presentations;
        List<EquityPresentationMove> recorded;
        // Only a presentation row can carry a move, so the rest of a large graph is never scanned here.
        tracker.AutoDetectChangesEnabled = false;
        try
        {
            presentations = tracker.Entries<EquityIssuerPresentation>().ToList();
            recorded = tracker
                .Entries<EquityPresentationMove>()
                .Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity)
                .ToList();
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = detect;
        }
        foreach (var entry in presentations)
        {
            // A writer may move only the navigation (presentation.Listing = line); this fixes up the key it implies.
            if (detect)
                entry.DetectChanges();
            if (entry.State != EntityState.Modified)
                continue;
            var listing = entry.Property(presentation => presentation.EquityListingId);
            var from = listing.OriginalValue;
            var to = listing.CurrentValue;
            var issuerId = entry.Entity.EquityIssuerId;
            // A save retried after a failure still tracks the row its first attempt added.
            if (
                from == to
                || recorded.Any(move =>
                    move.EquityIssuerId == issuerId
                    && move.FromListingId == from
                    && move.ToListingId == to
                )
            )
                continue;
            var move = new EquityPresentationMove
            {
                EquityIssuerId = issuerId,
                FromListingId = from,
                ToListingId = to,
                MovedAt = DateTime.UtcNow,
            };
            var fromLine = await Find<EquityListing>(context, from, async, cancellationToken);
            var toLine = await Find<EquityListing>(context, to, async, cancellationToken);
            if (toLine != null && Restates(fromLine, toLine))
            {
                var security = await Find<EquitySecurity>(
                    context,
                    toLine.EquitySecurityId,
                    async,
                    cancellationToken
                );
                if (security is { MarketCapitalization: > 0 })
                {
                    move.WithheldSharesOutstanding = security.SharesOutstanding;
                    move.WithheldMarketCapitalization = security.MarketCapitalization;
                    context
                        .Entry(security)
                        .Property(withheld => withheld.MarketCapitalization)
                        .CurrentValue = 0;
                }
            }
            context.Add(move);
            recorded.Add(move);
        }
    }

    // The pair counts its security's shares and is priced in the presented line's currency and unit; a line whose
    // currency is unknown proves nothing.
    private static bool Restates(EquityListing from, EquityListing to) =>
        from == null
        || from.EquitySecurityId != to.EquitySecurityId
        || Currency(from) is not { } currency
        || !string.Equals(currency, Currency(to), StringComparison.Ordinal)
        || (from.QuoteUnitMultiplier ?? 1m) != (to.QuoteUnitMultiplier ?? 1m);

    // A U.S. line may store no currency; it trades in dollars.
    private static string Currency(EquityListing line) =>
        line.TradingCurrency ?? (line.MarketCountryCode == "US" ? "USD" : null);

    private static async ValueTask<T> Find<T>(
        DbContext context,
        Guid id,
        bool async,
        CancellationToken cancellationToken
    )
        where T : class =>
        async
            ? await context.Set<T>().FindAsync([id], cancellationToken)
            : context.Set<T>().Find(id);
}
