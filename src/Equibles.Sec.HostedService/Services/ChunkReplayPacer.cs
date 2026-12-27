using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// What the chunk replay remembers between cycles: how many chunks it may write now, and which
/// replaced documents still wait for embeddings. A restart forgets the second, which only leaves
/// those documents out of the timings; the replay's limits are read from the database.
/// </summary>
internal sealed class ChunkReplayPacer(ChunkReplayOptions options)
{
    // Pauses are not made up for in one burst of index writes.
    private const int MaxCyclesSaved = 2;

    // A passage the model cannot embed would keep its document here for good.
    private static readonly TimeSpan EmbeddingWait = TimeSpan.FromDays(1);

    private readonly Dictionary<Guid, DateTimeOffset> _awaitingEmbedding = [];
    private double _allowance;
    private DateTimeOffset? _refilledAt;

    public IReadOnlyCollection<Guid> AwaitingEmbedding => _awaitingEmbedding.Keys;

    /// <summary>
    /// The chunks a cycle may write from now. A document is never split over cycles, so one may
    /// write more than was left; what it overdrew is waited out.
    /// </summary>
    public int Allowance(DateTimeOffset now)
    {
        var perCycle = (double)options.ChunksPerHour * options.IntervalMinutes / 60;
        var earned = _refilledAt is { } last
            ? options.ChunksPerHour * (now - last).TotalHours
            : perCycle;
        _refilledAt = now;
        _allowance = Math.Min(_allowance + earned, perCycle * MaxCyclesSaved);
        return Math.Max((int)_allowance, 0);
    }

    public void Record(ChunkReplayCycle cycle, DateTimeOffset now)
    {
        _allowance -= cycle.ChunksWritten;
        foreach (var documentId in cycle.Replaced)
            _awaitingEmbedding[documentId] = now;
    }

    public void Settle(IEnumerable<Guid> embedded, DateTimeOffset now)
    {
        foreach (var documentId in embedded)
            _awaitingEmbedding.Remove(documentId);
        foreach (
            var overdue in _awaitingEmbedding
                .Where(entry => now - entry.Value > EmbeddingWait)
                .Select(entry => entry.Key)
                .ToList()
        )
            _awaitingEmbedding.Remove(overdue);
    }
}
