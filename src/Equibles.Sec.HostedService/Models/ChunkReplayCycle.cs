namespace Equibles.Sec.HostedService.Models;

/// <summary>What one cycle of the chunk replay did.</summary>
public class ChunkReplayCycle
{
    /// <summary>Documents whose stored text was read and cut again.</summary>
    public int Compared { get; set; }

    /// <summary>The stored or new passages of those documents, whichever were more.</summary>
    public int PassagesCompared { get; set; }

    /// <summary>Documents whose passages are today's, so only their version was written.</summary>
    public int Identical { get; set; }

    /// <summary>Documents whose passages said what the text does not and were replaced.</summary>
    public int ReplacedDamaged { get; set; }

    /// <summary>Documents replaced for the places of their cuts alone.</summary>
    public int ReplacedOtherCuts { get; set; }

    /// <summary>Documents whose cuts alone differ, left with their passages.</summary>
    public int Waiting { get; set; }

    /// <summary>Documents whose new passages were not fit to replace the stored ones.</summary>
    public int Refused { get; set; }

    /// <summary>Documents whose comparison or replacement ended in an exception.</summary>
    public int Failed { get; set; }

    /// <summary>
    /// Chunked documents without any passage. They are left without: see
    /// <see cref="Services.ChunkReplayService"/>.
    /// </summary>
    public int WithoutPassages { get; set; }

    /// <summary>Replaced documents, of this cycle and earlier ones, that still await embeddings.</summary>
    public int AwaitingEmbedding { get; set; }

    /// <summary>
    /// When the longest waiting of them was replaced; set only while their number holds the cycle.
    /// </summary>
    public DateTime? OldestAwaitingSince { get; set; }

    /// <summary>Documents another writer held or changed meanwhile.</summary>
    public List<Guid> LeftToOthers { get; } = [];

    /// <summary>Documents whose passages were replaced.</summary>
    public List<Guid> Replaced { get; } = [];

    public int ChunksWritten { get; set; }

    /// <summary>How long each replaced document was locked for its replacement.</summary>
    public List<TimeSpan> LockedFor { get; } = [];

    /// <summary>The form the cycle ended in; null when it compared nothing.</summary>
    public string Form { get; set; }

    /// <summary>Why the cycle took nothing, or stopped before the end; null otherwise.</summary>
    public string Hold { get; set; }
}
