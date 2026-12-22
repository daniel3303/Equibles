using Equibles.EquityMarkets.HostedService.Configuration;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Reads one feed a turn and the pages still owed. It runs whether or not the exchange's list can be read, since a feed
// holds only its newest twenty items and a notice missed today cannot be asked for by date later.
public class NordicNoticeCollector(
    IServiceScopeFactory scopeFactory,
    NordicNoticeArchive archive,
    IOptions<EquityMarketsScraperOptions> options,
    TimeProvider clock,
    ILogger<NordicNoticeCollector> logger
)
{
    // Leaves room for the next feed turn at one page every five seconds.
    private const int PagesPerTurn = 10;
    private static readonly TimeSpan FirstPageRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestPageRetry = TimeSpan.FromDays(1);

    private readonly Dictionary<
        NasdaqNordicNoticeFeed,
        HashSet<NasdaqNordicNoticeAddress>
    > _lastRead = [];
    private readonly Dictionary<
        NasdaqNordicNoticeAddress,
        (int Failures, DateTimeOffset RetryAt)
    > _failed = [];
    private readonly HashSet<string> _refusedAddresses = new(StringComparer.Ordinal);
    private NasdaqNordicNoticeFeed _turn = NasdaqNordicNoticeFeed.MainMarket;

    public async Task Collect(CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<NasdaqNordicNoticeClient>();
        if (client.IsPaused)
            return;
        var feed = _turn;
        _turn =
            feed == NasdaqNordicNoticeFeed.MainMarket
                ? NasdaqNordicNoticeFeed.FirstNorth
                : NasdaqNordicNoticeFeed.MainMarket;
        try
        {
            await ReadFeed(client, feed, stoppingToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            logger.LogWarning(exception, "The {Feed} notice feed could not be read", feed);
        }
        await ReadPages(client, stoppingToken);
    }

    private async Task ReadFeed(
        NasdaqNordicNoticeClient client,
        NasdaqNordicNoticeFeed feed,
        CancellationToken cancellationToken
    )
    {
        var reply = await client.GetFeed(feed, cancellationToken);
        await archive.StoreItems(
            reply.Items.Where(item => item.IsEquityNotice).ToList(),
            cancellationToken
        );
        if (reply.Unreadable > 0)
            logger.LogWarning(
                "{Count} items of the {Feed} notice feed name no notice that can be opened",
                reply.Unreadable,
                feed
            );
        var addresses = reply.Items.Select(item => item.Address).ToHashSet();
        // The whole feed turned over between two reads, so notices between them were never seen.
        if (_lastRead.TryGetValue(feed, out var previous) && !previous.Overlaps(addresses))
            logger.LogWarning(
                "The {Feed} notice feed shares no item with its previous read; notices published in between were missed",
                feed
            );
        _lastRead[feed] = addresses;
    }

    private async Task ReadPages(NasdaqNordicNoticeClient client, CancellationToken stoppingToken)
    {
        var owed = await archive.GetUnread(stoppingToken);
        foreach (var address in RequestedAddresses().Except(owed).ToList())
        {
            var read = await archive.HasPage(address, stoppingToken);
            if (!read)
                owed.Add(address);
        }
        var now = clock.GetUtcNow();
        foreach (
            var address in owed.Where(address =>
                    !_failed.TryGetValue(address, out var failure) || failure.RetryAt <= now
                )
                .Take(PagesPerTurn)
        )
        {
            if (client.IsPaused)
                return;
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
                var failures = _failed.GetValueOrDefault(address).Failures + 1;
                var wait = EquityMarketDirectoryWorker.RetryWait(
                    FirstPageRetry,
                    LongestPageRetry,
                    failures
                );
                _failed[address] = (failures, now + wait);
                logger.LogWarning(
                    exception,
                    "Notice {Address} could not be read; it is asked for again in {Wait}",
                    address,
                    wait
                );
            }
        }
    }

    private IEnumerable<NasdaqNordicNoticeAddress> RequestedAddresses()
    {
        foreach (var requested in options.Value.NordicNoticeAddresses ?? [])
        {
            if (NasdaqNordicNoticeAddress.TryParse(requested) is { } address)
                yield return address;
            else if (_refusedAddresses.Add(requested ?? ""))
                logger.LogWarning(
                    "{Option} names {Address}, which is no notice page of the exchange's own host",
                    nameof(EquityMarketsScraperOptions.NordicNoticeAddresses),
                    requested
                );
        }
    }
}
