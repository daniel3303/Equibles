using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Files the fails of listings whose symbol a closed company used before them, each row by its own
/// number: a proven closed company's under its closed listing, whenever it settled, and from before the
/// active listing's start only what is proven to be its own.
/// </summary>
internal sealed class CompanySymbolFails(
    EquiblesFinancialDbContext dbContext,
    EquityIssuerRepository issuers
)
{
    private const int MaxCusipLength = 9;

    /// <summary>
    /// Stores the closed companies' rows of one file, takes the rows they replace off the active
    /// listings, and records the first date kept from each, all in one transaction.
    /// </summary>
    /// <param name="records">Every record of the file under the symbols, in its order.</param>
    /// <returns>The records that are the active listings' own, for the caller to file.</returns>
    public async Task<List<(EquityListingReference Listing, FtdRecord Record)>> File(
        IReadOnlyCollection<(EquityListingReference Listing, FtdRecord Record)> records,
        CancellationToken cancellationToken
    )
    {
        if (records.Count == 0)
            return [];
        // The refresh that records and lifts the starts holds the same locks, taken in the same order.
        await using var transaction = await issuers.BeginDirectoryIdentityHold(cancellationToken);
        await issuers.BeginCusipIdentityWrite(cancellationToken);
        var listingIds = records.Select(row => row.Listing.EquityListingId).Distinct().ToList();
        var starts = await dbContext
            .Set<EquityListingCompanySymbolStart>()
            .Where(start => listingIds.Contains(start.EquityListingId) && start.OwedBefore != null)
            .ToDictionaryAsync(start => (start.EquityListingId, start.Ticker), cancellationToken);
        var holders = await ReusedCompanySymbols.LoadHolders(
            dbContext,
            records.Select(row => row.Listing.ListedTicker),
            records.Select(row => CusipOf(row.Record)).Where(cusip => cusip != null),
            cancellationToken
        );

        var own = new List<(EquityListingReference, FtdRecord)>();
        foreach (var group in records.GroupBy(row => row.Listing))
        {
            var listing = group.Key;
            // A start lifted since the import loaded it keeps nothing from the listing.
            if (!starts.TryGetValue((listing.EquityListingId, listing.ListedTicker), out var start))
            {
                own.AddRange(group);
                continue;
            }
            var placed = group
                .Select(row =>
                {
                    var (holder, closed) = CusipOf(row.Record) is { } cusip
                        ? holders.Of(listing, cusip)
                        : (SymbolNumberHolder.Nobody, null);
                    return (row.Record, Holder: holder, ClosedListingId: closed?.ListingId);
                })
                .ToList();
            var kept = placed
                .Where(row => !IsOwn(row.Holder, row.Record.SettlementDate, start))
                .ToList();
            own.AddRange(placed.Except(kept).Select(row => (listing, row.Record)));
            if (kept.Count == 0)
                continue;

            var first = kept.Min(row => row.Record.SettlementDate);
            if (!(start.FailsSkippedFrom <= first))
                start.FailsSkippedFrom = first;
            var closed = kept.ToLookup(row => row.ClosedListingId, row => row.Record);
            foreach (var closedListingId in closed.Select(rows => rows.Key).OfType<Guid>())
                start.MovedRows += await Move(
                    listing,
                    closedListingId,
                    // As for any listing, the file's last record for a date is the balance of that date.
                    closed[closedListingId]
                        .GroupBy(record => record.SettlementDate)
                        .ToDictionary(day => day.Key, day => day.Last()),
                    placed
                        .Where(row => row.ClosedListingId != closedListingId)
                        .ToLookup(row => row.Record.SettlementDate, row => row.Record),
                    cancellationToken
                );
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return own;
    }

    private static string CusipOf(FtdRecord record)
    {
        var cusip = record.Cusip?.Trim().ToUpperInvariant();
        return cusip is { Length: > 0 and <= MaxCusipLength } ? cusip : null;
    }

    // From the start on, only proof that the number is the closed company's keeps a fail from the active
    // listing: one of a third company can be its own, held by a duplicate of the company not merged yet.
    private static bool IsOwn(
        SymbolNumberHolder holder,
        DateOnly settledOn,
        EquityListingCompanySymbolStart start
    ) =>
        settledOn >= start.OwedBefore
            ? holder != SymbolNumberHolder.Closed
            : holder == SymbolNumberHolder.Own;

    /// <summary>Stores the closed listing's rows and deletes the active listing's rows they replace.</summary>
    /// <param name="others">The file's records of the same symbol that are not this closed listing's.</param>
    /// <returns>The rows that left the active listing.</returns>
    private async Task<int> Move(
        EquityListingReference listing,
        Guid closedListingId,
        IReadOnlyDictionary<DateOnly, FtdRecord> records,
        ILookup<DateOnly, FtdRecord> others,
        CancellationToken cancellationToken
    )
    {
        var ticker = listing.ListedTicker;
        await dbContext
            .Set<FailToDeliver>()
            .UpsertRange(
                records.Values.Select(record => new FailToDeliver
                {
                    EquityListingId = closedListingId,
                    ListedTicker = ticker,
                    SettlementDate = record.SettlementDate,
                    Quantity = record.Quantity,
                    Price = record.Price,
                })
            )
            .On(row => new { row.EquityListingId, row.SettlementDate })
            .WhenMatched(
                (existing, incoming) =>
                    new FailToDeliver { Quantity = incoming.Quantity, Price = incoming.Price }
            )
            .UpdateIf((existing, incoming) => existing.ListedTicker == incoming.ListedTicker)
            .RunAsync(cancellationToken);

        var dates = records.Keys.ToList();
        var stored = await dbContext
            .Set<FailToDeliver>()
            .AsNoTracking()
            .Where(row =>
                row.EquityListingId == listing.EquityListingId
                && row.ListedTicker == ticker
                && dates.Contains(row.SettlementDate)
            )
            .Select(row => new
            {
                row.Id,
                row.SettlementDate,
                row.Quantity,
                row.Price,
            })
            .ToListAsync(cancellationToken);
        // Where the file has another number for the date too, only the figures tell whose the stored row
        // is, and one they do not tell stays.
        var replaced = stored
            .Where(row =>
            {
                bool Same(FtdRecord record) =>
                    record.Quantity == row.Quantity && record.Price == row.Price;
                var rivals = others[row.SettlementDate].ToList();
                return rivals.Count == 0
                    || (Same(records[row.SettlementDate]) && !rivals.Any(Same));
            })
            .Select(row => row.Id)
            .ToList();
        // A closed listing can hold the date under another symbol. That row stands, so this one has no
        // replacement and stays too.
        return await dbContext
            .Set<FailToDeliver>()
            .Where(row =>
                replaced.Contains(row.Id)
                && dbContext
                    .Set<FailToDeliver>()
                    .Any(closed =>
                        closed.EquityListingId == closedListingId
                        && closed.ListedTicker == ticker
                        && closed.SettlementDate == row.SettlementDate
                    )
            )
            .ExecuteDeleteAsync(cancellationToken);
    }
}
