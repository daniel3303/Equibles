namespace Equibles.Sec.BusinessLogic.Processing;

/// <summary>How a document's stored passages differ from the ones today's chunker cuts.</summary>
public enum ChunkDifference
{
    None,

    /// <summary>
    /// Every stored passage says what its stretch of the text says; only the places of the cuts are
    /// others.
    /// </summary>
    CutPoints,

    /// <summary>
    /// A stored passage says what the text does not: cells run together, line breaks lost, the rest
    /// of a tag, a wrong line, or a stretch no passage holds.
    /// </summary>
    Damaged,
}
