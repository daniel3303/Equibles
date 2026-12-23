namespace Equibles.Sec.HostedService.Configuration;

/// <summary>
/// The pace of the pass that brings passages cut by an earlier chunker up to the current one (see
/// <see cref="Services.ChunkReplayService"/>). Every chunk written also writes the search index
/// and is embedded again.
/// </summary>
public class ChunkReplayOptions
{
    public bool Enabled { get; set; } = true;

    public int IntervalMinutes { get; set; } = 5;

    /// <summary>Chunks written an hour, spread over the cycles of that hour.</summary>
    public int ChunksPerHour { get; set; } = 5_000;

    /// <summary>
    /// Documents compared in one cycle. One whose passages come out unchanged writes no chunk, so
    /// the hourly pace alone would not bound the texts read.
    /// </summary>
    public int MaxDocumentsPerCycle { get; set; } = 200;

    /// <summary>Replayed documents that may be without an embedding for some passage at once.</summary>
    public int MaxDocumentsAwaitingEmbedding { get; set; } = 100;

    /// <summary>Chunks waiting for an embedding, whoever wrote them, from which the pass waits.</summary>
    public int MaxEmbeddingBacklog { get; set; } = 5_000;
}
