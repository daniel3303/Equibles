using Equibles.EquityMarkets.HostedService.Services.NordicNotices;
using Equibles.Integrations.NasdaqNordic;

namespace Equibles.EquityMarkets.HostedService;

// Follows the Nordic exchange's notices all the time, and applies them to a market only while its share list fails.
public class NordicNoticeWorker(
    NordicNoticeCollector collector,
    NordicNoticeArchive archive,
    NordicNoticeApplier applier,
    TimeProvider clock,
    ILogger<NordicNoticeWorker> logger
) : BackgroundService
{
    // Events are announced days or hours ahead, and the register and GLEIF, asked again for one that waits, change by the
    // day.
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, DateOnly> _reportedOn = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            do
            {
                IReadOnlyList<NasdaqNordicMarket> read = [];
                await Isolate(
                    "collection",
                    async token => read = await collector.Collect(token),
                    stoppingToken
                );
                foreach (var nasdaq in read)
                {
                    await Isolate(
                        nasdaq.Slug,
                        token => ApplyAndReport(nasdaq, token),
                        stoppingToken
                    );
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    private async Task ApplyAndReport(NasdaqNordicMarket nasdaq, CancellationToken stoppingToken)
    {
        var result = await applier.Apply(nasdaq, stoppingToken);
        if (result == null)
            return;
        var market = NordicNoticeApplier.Market(nasdaq);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        if (_reportedOn.TryGetValue(market.Code, out var reported) && reported == today)
            return;
        _reportedOn[market.Code] = today;
        var unread = (await archive.GetUnread(stoppingToken)).Count;
        if (
            result.UnexplainedStarts.Count
                + result.UnexplainedEnds.Count
                + result.Pending.Count
                + unread
            == 0
        )
            return;
        logger.LogWarning(
            "{Market} is followed from exchange notices while its list cannot be read. Shares the register starts without a notice or line: {Starts}. Lines it ends that were kept: {Ends}. Notices waiting: {Pending}. Notice pages not read yet, all markets: {Unread}",
            market.Code,
            Named(result.UnexplainedStarts),
            Named(result.UnexplainedEnds),
            Named(result.Pending),
            unread
        );
    }

    private static string Named(IReadOnlyCollection<string> subjects) =>
        subjects.Count == 0 ? "none" : string.Join("; ", subjects);

    private async Task Isolate(
        string step,
        Func<CancellationToken, Task> run,
        CancellationToken stoppingToken
    )
    {
        try
        {
            await run(stoppingToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            logger.LogError(exception, "The Nordic notice pass failed at {Step}", step);
        }
    }
}
