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

    /// <summary>The passages today's chunker cuts from the document's stored text; none is written.</summary>
    public Task<List<ChunkInfo>> SplitDocument(Document document);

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

    /// <summary>Stamps the current chunker version on a document whose chunks already are its.</summary>
    public Task ConfirmChunks(Document document);
    public Task GenerateEmbeddings(
        List<Chunk> chunks,
        CancellationToken cancellationToken = default
    );
}
