namespace Equibles.Sec.HostedService.Configuration;

/// <summary>
/// The pace of the pass that holds stored passages against the current chunker (see
/// <see cref="Services.ChunkReplayService"/>). Every chunk written also writes the search index and
/// is embedded again.
/// </summary>
public class ChunkReplayOptions
{
    public const string SectionName = "ChunkReplay";

    public bool Enabled { get; set; } = true;

    public int IntervalMinutes { get; set; } = 5;

    /// <summary>
    /// Values of the document types to walk first, in this order; the others follow. It says when a
    /// document is compared, never whether it is replaced.
    /// </summary>
    public List<string> FormOrder { get; set; } = [];

    /// <summary>
    /// Also replaces passages that say what the text says and are only cut elsewhere than today.
    /// While off, such documents wait at <see cref="Data.Models.Document.OtherCutsChunkerVersion"/>.
    /// </summary>
    public bool ReplaceOtherCuts { get; set; }

    /// <summary>Chunks written an hour, spread over the cycles of that hour.</summary>
    public int ChunksPerHour { get; set; } = 5_000;

    /// <summary>
    /// Passages compared in one cycle. Comparing writes no chunk, so the hourly pace alone would not
    /// bound the texts read.
    /// </summary>
    public int MaxPassagesPerCycle { get; set; } = 17_500;

    /// <summary>
    /// Replaced documents that may be without an embedding for some passage at once. Without an
    /// embedding server nothing awaits one, and this bound does not apply.
    /// </summary>
    public int MaxDocumentsAwaitingEmbedding { get; set; } = 100;

    /// <summary>
    /// Chunks that may wait for an embedding, whoever wrote them; the pass writes only up to it.
    /// </summary>
    public int MaxEmbeddingBacklog { get; set; } = 5_000;
}
