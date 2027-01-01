namespace Equibles.Sec.BusinessLogic.Processing;

/// <summary>
/// The passages today's chunker cuts from a document's stored text, set against the ones it has.
/// </summary>
/// <param name="Difference">How the stored passages differ from today's.</param>
/// <param name="Passages">Today's passages.</param>
/// <param name="Fault">Why today's passages may not replace the stored ones; null when they may.</param>
public record ChunkComparison(
    ChunkDifference Difference,
    List<ChunkInfo> Passages,
    string Fault = null
);
