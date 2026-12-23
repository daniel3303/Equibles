using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Processing;

public interface IDocumentProcessor
{
    public Task ProcessDocuments(
        List<Document> documents,
        CancellationToken cancellationToken = default
    );
    public Task ProcessDocument(Document document, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cuts the document's stored text as today and says how its stored passages differ; nothing is
    /// written.
    /// </summary>
    public Task<ChunkComparison> CompareChunks(Document document, IReadOnlyList<ChunkInfo> stored);

    /// <summary>
    /// Replaces the document's chunks, and the embeddings that hang on them, with these passages
    /// and stamps the chunker version. The caller's transaction holds the document's row lock, so
    /// readers go from the old chunks to the new ones without a gap.
    /// </summary>
    public Task ReplaceChunks(
        Document document,
        List<ChunkInfo> passages,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Keeps the document's chunks and records that they were compared: with
    /// <see cref="Document.CurrentChunkerVersion"/> when they are today's, or
    /// <see cref="Document.OtherCutsChunkerVersion"/> when only their cuts are others.
    /// </summary>
    public Task KeepChunks(Document document, int chunkerVersion);
    public Task GenerateEmbeddings(
        List<Chunk> chunks,
        CancellationToken cancellationToken = default
    );
}
