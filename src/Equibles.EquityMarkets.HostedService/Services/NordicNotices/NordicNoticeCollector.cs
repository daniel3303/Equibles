using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Reads what the exchanges published since the last pass and every page still owed. It runs whether or not the exchange's
// list can be read, so the notices are already here on the day it cannot.
public class NordicNoticeCollector(
    IServiceScopeFactory scopeFactory,
    NordicNoticeArchive archive,
    TimeProvider clock,
    ILogger<NordicNoticeCollector> logger
)
{
    // How long before a market's last good list a notice of an event after it can have been published.
    private static readonly TimeSpan Lead = TimeSpan.FromDays(60);

    // Read again on every pass, for a notice the search takes in after a newer one.
    private static readonly TimeSpan Overlap = TimeSpan.FromDays(1);
    private static readonly TimeSpan FirstPageRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestPageRetry = TimeSpan.FromDays(1);

    // A page, or a search once read back in full, that failed this often in a row no longer keeps what is here from being
    // followed.
    private const int AttemptsAwaited = 3;

    // The newest notice each search named once it was read back in full. In memory: a restart reads back again, which
    // costs the searches alone, since the pages are stored.
    private readonly Dictionary<
        (NasdaqNordicMarket Market, NasdaqNordicCategory Board),
        DateTime
    > _readTo = [];
    private readonly Dictionary<
        (NasdaqNordicMarket Market, NasdaqNordicCategory Board),
        int
    > _missed = [];
    private readonly Dictionary<
        NasdaqNordicNoticeAddress,
        (int Failures, DateTimeOffset RetryAt)
    > _failed = [];

    // The markets whose notices are all here. A market with one missing is not followed: an event could be applied that
    // the missing notice takes back.
    public async Task<IReadOnlyList<NasdaqNordicMarket>> Collect(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<NasdaqNordicNoticeClient>();
        var read = new List<NasdaqNordicMarket>();
        foreach (var market in NasdaqNordicMarket.All)
        {
            if (await Search(client, market, stoppingToken))
                read.Add(market);
        }
        return await ReadPages(client, stoppingToken) ? read : [];
    }

    private async Task<bool> Search(
        NasdaqNordicNoticeClient client,
        NasdaqNordicMarket market,
        CancellationToken stoppingToken
    )
    {
        var complete = true;
        foreach (var board in NasdaqNordicMarket.Categories)
        {
            var searched = (market, board);
            try
            {
                if (!client.IsPaused)
                {
                    await Search(client, market, board, stoppingToken);
                    _missed[searched] = 0;
                    continue;
                }
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                logger.LogWarning(
                    exception,
                    "The notices of {Board} could not be searched",
                    market.NoticeName(board)
                );
            }
            _missed[searched] = _missed.GetValueOrDefault(searched) + 1;
            complete &= _readTo.ContainsKey(searched) && _missed[searched] >= AttemptsAwaited;
        }
        return complete;
    }

    // Newest first, page by page, back to the newest notice of the last complete read.
    private async Task Search(
        NasdaqNordicNoticeClient client,
        NasdaqNordicMarket market,
        NasdaqNordicCategory board,
        CancellationToken cancellationToken
    )
    {
        var newest = _readTo.TryGetValue((market, board), out var readTo)
            ? readTo
            : await LastGoodList(market, cancellationToken) - Lead;
        var since = newest - Overlap;
        var unreadable = 0;
        DateTime? oldest = null;
        for (var start = 0; ; start += NasdaqNordicNoticeClient.SearchPageSize)
        {
            var reply = await client.Search(market, board, start, cancellationToken);
            unreadable += reply.Unreadable;
            if (reply.Items.Count == 0)
                break;
            await archive.StoreItems(
                reply
                    .Items.Where(item => item.IsEquityNotice && item.PublishedAt >= since)
                    .ToList(),
                cancellationToken
            );
            var last = reply.Items.Min(item => item.PublishedAt);
            // A search that stops paging would otherwise be asked for ever.
            if (last >= oldest)
                throw new InvalidDataException("Nasdaq notice search does not page back.");
            oldest = last;
            var first = reply.Items.Max(item => item.PublishedAt);
            newest = first > newest ? first : newest;
            if (last < since)
                break;
        }
        _readTo[(market, board)] = newest;
        if (unreadable > 0)
            logger.LogWarning(
                "{Count} notices of {Board} name no page that can be opened",
                unreadable,
                market.NoticeName(board)
            );
    }

    private async Task<DateTime> LastGoodList(
        NasdaqNordicMarket nasdaq,
        CancellationToken cancellationToken
    )
    {
        var code = NordicNoticeApplier.Market(nasdaq).Code;
        await using var scope = scopeFactory.CreateAsyncScope();
        var refreshedAt = await scope
            .ServiceProvider.GetRequiredService<EquityMarketRegistrationRepository>()
            .GetAll()
            .Where(row => row.Code == code)
            .Select(row => row.DirectoryRefreshedAt)
            .SingleOrDefaultAsync(cancellationToken);
        return refreshedAt ?? clock.GetUtcNow().UtcDateTime;
    }

    // Whether every page is here, or has failed often enough to go on without it.
    private async Task<bool> ReadPages(
        NasdaqNordicNoticeClient client,
        CancellationToken stoppingToken
    )
    {
        var complete = true;
        foreach (var address in await archive.GetUnread(stoppingToken))
        {
            var failure = _failed.GetValueOrDefault(address);
            if (client.IsPaused || failure.RetryAt > clock.GetUtcNow())
            {
                complete &= failure.Failures >= AttemptsAwaited;
                continue;
            }
            try
            {
                await archive.StorePage(
                    address,
                    await client.GetNotice(address, stoppingToken),
                    stoppingToken
                );
                _failed.Remove(address);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                var failures = failure.Failures + 1;
                var wait = EquityMarketDirectoryWorker.RetryWait(
                    FirstPageRetry,
                    LongestPageRetry,
                    failures
                );
                _failed[address] = (failures, clock.GetUtcNow() + wait);
                complete &= failures >= AttemptsAwaited;
                logger.LogWarning(
                    exception,
                    "Notice {Address} could not be read; it is asked for again in {Wait}",
                    address,
                    wait
                );
            }
        }
        return complete;
    }
}
