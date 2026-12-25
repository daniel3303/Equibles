using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>A passage that holds a word of the query, its score, and whether it holds them all.</summary>
internal readonly record struct RankedPassage(Chunk Passage, double Score, bool HoldsAll);
