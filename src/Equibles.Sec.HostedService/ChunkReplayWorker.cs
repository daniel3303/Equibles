using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Runs <see cref="ChunkReplayService"/> at the pace of <see cref="ChunkReplayOptions"/>, and never
/// chains one cycle into the next: each writes the BM25-indexed chunk table.
/// </summary>
public class ChunkReplayWorker : BaseScraperWorker
{
    private readonly ChunkReplayOptions _options;
    private readonly ChunkReplayPacer _pacer;
    private readonly TimeProvider _timeProvider;

    protected override string WorkerName => "Chunk replay";
    protected override TimeSpan SleepInterval => TimeSpan.FromMinutes(_options.IntervalMinutes);
    protected override ErrorSource ErrorSource => ErrorSource.DocumentProcessor;

    // Between the cycles of the other paced writer of chunks, ChunkTickerConvergenceWorker, which
    // starts at 20 minutes and has the same interval.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(22);

    protected override bool UsesCycleGate => true;

    public ChunkReplayWorker(
        ILogger<ChunkReplayWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<ChunkReplayOptions> options,
        TimeProvider timeProvider
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
        _pacer = new ChunkReplayPacer(_options);
        _timeProvider = timeProvider;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ChunkReplayService>();
        var embedded = await service.FindEmbedded(_pacer.AwaitingEmbedding, stoppingToken);
        _pacer.Settle(embedded.Keys, _timeProvider.GetUtcNow());

        var cycle = await service.Replay(
            _pacer.Allowance(_timeProvider.GetUtcNow()),
            stoppingToken
        );
        _pacer.Record(cycle, _timeProvider.GetUtcNow());

        // Nobody is ever without passages here, so the times are the lock a replacement held and
        // the wait of its new passages for vector search.
        var locked = cycle.LockedFor.Select(time => time.TotalMilliseconds).Order().ToList();
        var waits = embedded.Values.Select(time => time.TotalSeconds).Order().ToList();
        Logger.LogInformation(
            "Chunk replay cycle: {Compared} compared ({PassagesCompared} passages, up to form {Form}), "
                + "{Identical} identical, {ReplacedDamaged} replaced as damaged, "
                + "{ReplacedOtherCuts} replaced for their cuts, {Waiting} waiting with other cuts, "
                + "{WithoutPassages} left without passages, "
                + "{Refused} refused by the guard, {Failed} failed, {LeftToOthers} left to other writers, "
                + "{ChunksWritten} chunks written, {Completed} documents fully embedded; "
                + "locked ms {LockMedian}/{LockP95}/{LockWorst}, "
                + "embedded after s {EmbedMedian}/{EmbedP95}/{EmbedWorst} (median/p95/worst); "
                + "{AwaitingEmbedding} awaiting embeddings; hold: {Hold}, oldest awaiting since {OldestAwaitingSince}",
            cycle.Compared,
            cycle.PassagesCompared,
            cycle.Form ?? "none",
            cycle.Identical,
            cycle.ReplacedDamaged,
            cycle.ReplacedOtherCuts,
            cycle.Waiting,
            cycle.WithoutPassages,
            cycle.Refused,
            cycle.Failed,
            cycle.LeftToOthers.Count,
            cycle.ChunksWritten,
            embedded.Count,
            Percentile(locked, 0.5),
            Percentile(locked, 0.95),
            Percentile(locked, 1),
            Percentile(waits, 0.5),
            Percentile(waits, 0.95),
            Percentile(waits, 1),
            cycle.AwaitingEmbedding,
            cycle.Hold ?? "none",
            cycle.OldestAwaitingSince
        );
    }

    // Nearest rank of ascending values; null when the cycle measured none.
    internal static double? Percentile(IReadOnlyList<double> ascending, double share) =>
        ascending.Count == 0
            ? null
            : Math.Round(ascending[Math.Max((int)Math.Ceiling(share * ascending.Count) - 1, 0)], 1);
}
