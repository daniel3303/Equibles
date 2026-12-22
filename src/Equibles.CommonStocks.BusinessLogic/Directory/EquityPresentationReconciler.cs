using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Recurring reconciliation of <see cref="EquityPresentationRule"/>: the importer and the snapshot reconcile apply the
/// rule as they write, but a settled row is never re-imported and other writers withdraw lines too, so a company can
/// still be left presented by a line that cannot present it. Trading moves daily and the importer never reads prices,
/// so only this pass hands a company to a far busier line of its market, or from a silent US line to its trading home
/// listing and back. Each call moves bounded batches.
/// </summary>
[Service]
public class EquityPresentationReconciler(IServiceScopeFactory scopeFactory)
{
    // Bounds one transaction under the global directory lock; a larger backlog drains over later calls.
    internal const int BatchSize = 200;

    // Bounds one read of issuer graphs and their trading while the busier pass weighs every company.
    internal const int WeighChunk = 500;

    public virtual Task<int> Reconcile(
        IReadOnlyCollection<string> extendedSessionCodes,
        CancellationToken token = default
    ) => Reconcile(extendedSessionCodes, null, token);

    /// <summary>
    /// Moves one batch; <paramref name="marketCurrencies"/> maps each catalog venue code to its market's currency.
    /// </summary>
    public virtual Task<int> Reconcile(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        CancellationToken token = default
    ) => Reconcile(extendedSessionCodes, marketCurrencies, null, token);

    /// <summary>
    /// Moves one batch; <paramref name="ordinaryPresentedCodes"/> are the venue codes of the markets where a company's
    /// ordinary share presents it ahead of its preferred share.
    /// </summary>
    public virtual async Task<int> Reconcile(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        IReadOnlyCollection<string> ordinaryPresentedCodes,
        CancellationToken token = default
    ) =>
        await ReplaceUnfit(extendedSessionCodes, marketCurrencies, ordinaryPresentedCodes, token)
        + await PreferBusier(extendedSessionCodes, marketCurrencies, ordinaryPresentedCodes, token)
        + await WeighSilentUs(extendedSessionCodes, marketCurrencies, token);

    private async Task<int> ReplaceUnfit(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        IReadOnlyCollection<string> ordinaryPresentedCodes,
        CancellationToken token
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var nominated = await issuers
            .GetReplaceablePresentationIssuerIds(
                extendedSessionCodes,
                marketCurrencies,
                ordinaryPresentedCodes
            )
            .Take(BatchSize)
            .ToListAsync(token);
        if (nominated.Count == 0)
            return 0;
        return await Write(
            issuers,
            nominated,
            graphs =>
                EquityPresentationRule.Apply(
                    graphs,
                    extendedSessionCodes,
                    marketCurrencies,
                    ordinaryPresentedCodes
                ),
            token
        );
    }

    private async Task<int> PreferBusier(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        IReadOnlyCollection<string> ordinaryPresentedCodes,
        CancellationToken token
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var weighed = await issuers
            .GetSharedMarketPresentationIssuerIds(extendedSessionCodes)
            .ToListAsync(token);
        var activity = new Dictionary<Guid, EquityLineActivity>();
        var moving = new List<Guid>();
        foreach (var chunk in weighed.Chunk(WeighChunk).TakeWhile(_ => moving.Count < BatchSize))
            moving.AddRange(
                await Weigh(
                    chunk,
                    activity,
                    extendedSessionCodes,
                    marketCurrencies,
                    ordinaryPresentedCodes,
                    today,
                    token
                )
            );
        if (moving.Count == 0)
            return 0;
        return await Write(
            issuers,
            moving.Take(BatchSize).ToList(),
            graphs =>
                EquityPresentationRule.ApplyBusier(
                    graphs,
                    activity,
                    extendedSessionCodes,
                    today,
                    marketCurrencies,
                    ordinaryPresentedCodes
                ),
            token
        );
    }

    // Reads one chunk's graphs and trading in a scope of its own, so weighing every company never tracks them all.
    private async Task<List<Guid>> Weigh(
        IReadOnlyCollection<Guid> chunk,
        Dictionary<Guid, EquityLineActivity> activity,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        IReadOnlyCollection<string> ordinaryPresentedCodes,
        DateOnly today,
        CancellationToken token
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var graphs = await scope
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .GetByIds(chunk)
            .ToListAsync(token);
        var lines = graphs
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Select(listing => listing.Id)
            .ToList();
        var since = today.AddDays(-EquityPresentationRule.VolumeDays);
        var traded = await scope
            .ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>()
            .GetAllSeries()
            .Where(price =>
                lines.Contains(price.EquityListingId)
                && price.Date >= since
                && price.Close > 0
                && price.Volume > 0
            )
            .GroupBy(price => price.EquityListingId)
            .Select(group => new
            {
                ListingId = group.Key,
                LastTradedOn = group.Max(price => price.Date),
                Volume = group.Sum(price => price.Volume),
            })
            .ToListAsync(token);
        foreach (var row in traded)
            activity[row.ListingId] = new EquityLineActivity(row.LastTradedOn, row.Volume);
        return graphs
            .Where(issuer =>
                EquityPresentationRule.Busier(
                    issuer,
                    activity,
                    extendedSessionCodes,
                    today,
                    marketCurrencies,
                    ordinaryPresentedCodes
                ) != null
            )
            .Select(issuer => issuer.Id)
            .ToList();
    }

    // Gives a company whose US line is silent to its trading home listing, and gives it back once the US line trades again.
    private async Task<int> WeighSilentUs(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        CancellationToken token
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var prices = scope.ServiceProvider.GetRequiredService<EquityDailyStockPriceRepository>();
        var clock = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var sessions = new Dictionary<Guid, IReadOnlyCollection<DateOnly>>();
        var weighed = await SilentUsCompanies(issuers, prices, extendedSessionCodes, today, token);
        weighed.AddRange(await issuers.GetStandInPresentationIssuerIds().ToListAsync(token));
        var moving = new List<Guid>();
        foreach (var chunk in weighed.Chunk(WeighChunk).TakeWhile(_ => moving.Count < BatchSize))
        {
            var graphs = await issuers
                .GetByIds(chunk)
                .AsNoTrackingWithIdentityResolution()
                .ToListAsync(token);
            await ReadSessions(prices, graphs, sessions, today, token);
            moving.AddRange(
                graphs
                    .Where(issuer =>
                        EquityPresentationRule.SilentUsMove(
                            issuer,
                            sessions,
                            extendedSessionCodes,
                            today,
                            marketCurrencies
                        ) != null
                    )
                    .Select(issuer => issuer.Id)
            );
        }
        if (moving.Count == 0)
            return 0;
        return await Write(
            issuers,
            moving.Take(BatchSize).ToList(),
            graphs =>
                EquityPresentationRule.ApplySilentUs(
                    graphs,
                    sessions,
                    extendedSessionCodes,
                    today,
                    marketCurrencies
                ),
            token
        );
    }

    // A line SEC lists on an exchange that never held a session is a new listing or a gap in the stored prices, not a line
    // nobody trades, so it keeps its company; so does every line that never traded while SEC's directory is empty.
    private static async Task<List<Guid>> SilentUsCompanies(
        EquityIssuerRepository issuers,
        EquityDailyStockPriceRepository prices,
        IReadOnlyCollection<string> extendedSessionCodes,
        DateOnly today,
        CancellationToken token
    )
    {
        var traded = prices.GetAllSeries().Where(price => price.Close > 0 && price.Volume > 0);
        var since = today.AddDays(-EquityPresentationRule.SilentDays);
        var silent = await issuers
            .GetUsPresentationsBesideHomeLines(extendedSessionCodes)
            .Where(row =>
                !traded.Any(price =>
                    price.EquityListingId == row.EquityListingId && price.Date > since
                )
            )
            .OrderBy(row => row.EquityIssuerId)
            .Select(row => new
            {
                row.EquityIssuerId,
                row.Issuer.Cik,
                row.Listing.Ticker,
                EverTraded = traded.Any(price => price.EquityListingId == row.EquityListingId),
            })
            .ToListAsync(token);
        var untraded = silent.Where(row => !row.EverTraded).ToList();
        var onExchange =
            untraded.Count == 0
                ? null
                : await issuers.GetUsExchangeListed(
                    untraded.Select(row => (row.EquityIssuerId, row.Cik, row.Ticker)).ToList(),
                    token
                );
        return silent
            .Where(row =>
                row.EverTraded || (onExchange != null && !onExchange.Contains(row.EquityIssuerId))
            )
            .Select(row => row.EquityIssuerId)
            .ToList();
    }

    // Every weighed line gets an entry, so a line added after this read is never taken for a silent one.
    private static async Task ReadSessions(
        EquityDailyStockPriceRepository prices,
        IReadOnlyCollection<EquityIssuer> graphs,
        Dictionary<Guid, IReadOnlyCollection<DateOnly>> sessions,
        DateOnly today,
        CancellationToken token
    )
    {
        var lines = graphs
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Select(listing => listing.Id)
            .ToList();
        var since = today.AddDays(-EquityPresentationRule.SilenceHistoryDays);
        var days = await prices
            .GetAllSeries()
            .Where(price =>
                lines.Contains(price.EquityListingId)
                && price.Date > since
                && price.Close > 0
                && price.Volume > 0
            )
            .Select(price => new { price.EquityListingId, price.Date })
            .ToListAsync(token);
        var byLine = days.ToLookup(day => day.EquityListingId, day => day.Date);
        foreach (var line in lines)
            sessions[line] = byLine[line].ToList();
    }

    // Locks the chosen companies and applies the move to their current graphs in one transaction.
    private static async Task<int> Write(
        EquityIssuerRepository issuers,
        List<Guid> chosen,
        Func<List<EquityIssuer>, int> apply,
        CancellationToken token
    )
    {
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(token);
        if (transaction == null)
            throw new InvalidOperationException(
                "Presentation reconciliation requires an independent relational transaction."
            );
        await issuers.LockIssuersForNoKeyUpdate(chosen, token);
        var moved = apply(await issuers.GetByIds(chosen).ToListAsync(token));
        await issuers.SaveChanges();
        await transaction.CommitAsync(token);
        return moved;
    }
}
