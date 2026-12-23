using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Which passages a search about one fund may return, where filings cover several funds: first those that hold a part
/// of its own, then those that hold no part of another fund. A passage that crosses a boundary counts for both funds.
/// </summary>
public sealed class FundPassageScope
{
    private FundPassageScope(string seriesId, IReadOnlyCollection<Guid> ownChunkIds)
    {
        SeriesId = seriesId;
        OwnChunkIds = ownChunkIds;
    }

    public string SeriesId { get; }

    /// <summary>The chunks that hold a part of the fund; null in the scope that leaves out its siblings.</summary>
    public IReadOnlyCollection<Guid> OwnChunkIds { get; }

    public static FundPassageScope Own(string seriesId, IReadOnlyCollection<Guid> chunkIds) =>
        new(seriesId, chunkIds);

    /// <summary>The fund's own passages without the ones already looked at.</summary>
    public FundPassageScope Except(IReadOnlyCollection<Guid> chunkIds) =>
        new(SeriesId, OwnChunkIds.Except(chunkIds).ToList());

    public static FundPassageScope WithoutSiblings(string seriesId) => new(seriesId, null);

    internal IQueryable<Chunk> Apply(IQueryable<Chunk> chunks, EquiblesFinancialDbContext context)
    {
        if (OwnChunkIds != null)
            return chunks.Where(chunk => OwnChunkIds.Contains(chunk.Id));
        var sections = context.Set<DocumentFundSection>();
        var funds = context.Set<DocumentFundSeries>();
        return chunks.Where(chunk =>
            !sections.Any(section =>
                section.DocumentId == chunk.DocumentId
                && section.SeriesId != SeriesId
                && section.StartPosition < chunk.EndPosition
                && section.EndPosition > chunk.StartPosition
            )
            // A filing that declares its funds without this one is about other funds from end to end.
            && (
                !funds.Any(fund => fund.DocumentId == chunk.DocumentId)
                || funds.Any(fund =>
                    fund.DocumentId == chunk.DocumentId && fund.SeriesId == SeriesId
                )
            )
        );
    }

    // The same rule read from the embedding's side: a second join to Chunk could cost the vector search its plan.
    internal IQueryable<Embedding> Apply(
        IQueryable<Embedding> embeddings,
        EquiblesFinancialDbContext context
    )
    {
        if (OwnChunkIds != null)
            return embeddings.Where(embedding => OwnChunkIds.Contains(embedding.ChunkId));
        var sections = context.Set<DocumentFundSection>();
        var funds = context.Set<DocumentFundSeries>();
        return embeddings.Where(embedding =>
            !sections.Any(section =>
                section.DocumentId == embedding.Chunk.DocumentId
                && section.SeriesId != SeriesId
                && section.StartPosition < embedding.Chunk.EndPosition
                && section.EndPosition > embedding.Chunk.StartPosition
            )
            && (
                !funds.Any(fund => fund.DocumentId == embedding.Chunk.DocumentId)
                || funds.Any(fund =>
                    fund.DocumentId == embedding.Chunk.DocumentId && fund.SeriesId == SeriesId
                )
            )
        );
    }
}
