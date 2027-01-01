using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.FundSections;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;

namespace Equibles.Sec.BusinessLogic.Processing;

[Service(ServiceLifetime.Scoped, typeof(IDocumentProcessor))]
public class DocumentProcessor : IDocumentProcessor
{
    private readonly ChunkRepository _chunkRepository;
    private readonly EmbeddingRepository _embeddingRepository;
    private readonly IEmbeddingClient _embeddingClient;
    private readonly ChunkingStrategy _chunkingStrategy;
    private readonly EmbeddingConfig _embeddingConfig;
    private readonly IFileManager _fileManager;
    private readonly ILogger<DocumentProcessor> _logger;

    public DocumentProcessor(
        ChunkRepository chunkRepository,
        EmbeddingRepository embeddingRepository,
        IEmbeddingClient embeddingClient,
        ChunkingStrategy chunkingStrategy,
        IOptions<EmbeddingConfig> embeddingConfig,
        IFileManager fileManager,
        ILogger<DocumentProcessor> logger
    )
    {
        _chunkRepository = chunkRepository;
        _embeddingRepository = embeddingRepository;
        _embeddingClient = embeddingClient;
        _chunkingStrategy = chunkingStrategy;
        _embeddingConfig = embeddingConfig.Value;
        _fileManager = fileManager;
        _logger = logger;
    }

    public async Task ProcessDocuments(
        List<Document> documents,
        CancellationToken cancellationToken
    )
    {
        var attempted = 0;
        var progressed = 0;

        foreach (var document in documents)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Cancellation requested, stopping document processing");
                break;
            }

            attempted++;
            try
            {
                await ProcessDocument(document, cancellationToken);
                progressed++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error chunking document {DocumentId}", document.Id);
            }
        }

        // Same systemic-outage guard as GenerateEmbeddings, with one deliberate difference:
        // deterministic non-outcomes (blank content, content that chunks to zero) count as
        // progress — they are logged and can never succeed, so faulting on them would wedge
        // the worker on a single poison document at the frontier. Only thrown failures count
        // (blob store unreachable, content missing), and only when EVERY attempted document
        // threw: that is a systemic outage the worker must back off from and eventually
        // report — instead of dissolving into per-document logs while the pending count sits
        // frozen with no surfaced error. A batch cut short by cancellation is not a signal.
        if (!cancellationToken.IsCancellationRequested && attempted > 0 && progressed == 0)
        {
            throw new InvalidOperationException(
                $"Chunking failed for all {attempted} documents in the batch — the content "
                    + "store is likely unavailable. Backing off this cycle."
            );
        }
    }

    public Task ProcessDocument(Document document, CancellationToken cancellationToken = default) =>
        ChunkDocument(document);

    public async Task<ChunkComparison> CompareChunks(
        Document document,
        IReadOnlyList<ChunkInfo> stored
    )
    {
        var text = await GetDocumentContent(document);
        var passages = _chunkingStrategy.SplitIntoChunks(text);
        if (stored.SequenceEqual(passages))
            return new ChunkComparison(ChunkDifference.None, passages);

        var difference = _chunkingStrategy.HoldTheirText(text, stored)
            ? ChunkDifference.CutPoints
            : ChunkDifference.Damaged;
        return new ChunkComparison(
            difference,
            passages,
            _chunkingStrategy.FindFault(text, passages)
        );
    }

    public async Task ReplaceChunks(
        Document document,
        List<ChunkInfo> passages,
        CancellationToken cancellationToken = default
    )
    {
        await _chunkRepository
            .GetAll()
            .Where(chunk => chunk.DocumentId == document.Id)
            .ExecuteDeleteAsync(cancellationToken);
        AddChunks(document, passages);
        await KeepChunks(document, Document.CurrentChunkerVersion);
    }

    public Task KeepChunks(Document document, int chunkerVersion)
    {
        StampVersion(document, chunkerVersion);
        return _chunkRepository.SaveChanges();
    }

    public async Task GenerateEmbeddings(List<Chunk> chunks, CancellationToken cancellationToken)
    {
        // Group by document for logging
        var chunksByDocument = chunks.GroupBy(c => c.DocumentId);

        var totalChunks = 0;
        var embeddedDocuments = new List<EmbeddedDocument>();

        foreach (var group in chunksByDocument)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Cancellation requested, stopping embedding generation");
                break;
            }

            var documentChunks = group.ToList();
            totalChunks += documentChunks.Count;
            try
            {
                var embeddings = await GenerateEmbeddingsForChunks(documentChunks);
                if (embeddings.Count > 0)
                {
                    embeddedDocuments.Add(
                        new EmbeddedDocument(group.Key, documentChunks.Count, embeddings)
                    );
                }
                else
                {
                    _logger.LogInformation(
                        "Generated embeddings for 0/{Count} chunks of document {DocumentId}",
                        documentChunks.Count,
                        group.Key
                    );
                }
            }
            catch (Exception ex)
            {
                // Do not rethrow here: an unexpected failure on one document must
                // not abort embedding for the remaining documents. Log and move
                // on; the chunks stay unembedded and are retried on a later pass.
                _logger.LogWarning(
                    ex,
                    "Skipping embeddings for document {DocumentId} after an unexpected "
                        + "error; continuing with the rest",
                    group.Key
                );
            }
        }

        var totalEmbedded = await SaveEmbeddings(embeddedDocuments);

        // Distinguish a few poison chunks (isolated above, so the backlog keeps
        // draining) from a systemic outage. If we attempted chunks but embedded
        // none, the embedding server is down: throw so the worker's base loop
        // logs it loudly, reports it, and backs off for a cycle — instead of
        // hot-looping on the same batch with zero progress and no error. A batch
        // cut short by cancellation is shutdown, not an outage signal.
        if (!cancellationToken.IsCancellationRequested && totalChunks > 0 && totalEmbedded == 0)
        {
            throw new InvalidOperationException(
                $"No embeddings were produced for any of {totalChunks} chunks — "
                    + "the embedding server is likely down. Backing off this cycle."
            );
        }
    }

    private async Task ChunkDocument(Document document)
    {
        if (document == null)
        {
            _logger.LogWarning("Document is null, skipping processing");
            return;
        }

        if (document.Chunks.Any())
        {
            _logger.LogInformation("Document {DocumentId} already chunked, skipping", document.Id);
            await MarkChunked(document);
            return;
        }

        _logger.LogInformation(
            "Chunking document {DocumentId} for {Company} ({Ticker})",
            document.Id,
            document.Issuer.Name,
            document.Issuer.Presentation?.Listing?.Ticker
        );

        var content = await GetDocumentContent(document);
        if (string.IsNullOrWhiteSpace(content))
        {
            _logger.LogWarning("Document {DocumentId} has no content", document.Id);
            StampVersion(document);
            await MarkChunked(document);
            return;
        }

        var chunks = AddChunks(document, _chunkingStrategy.SplitIntoChunks(content));
        // Positions speak of this text, so the funds' sections are found wherever its chunks are cut.
        DocumentFunds.Locate(document, content);
        StampVersion(document);
        await MarkChunked(document);
        _logger.LogInformation(
            "Created {ChunkCount} chunks for document {DocumentId}",
            chunks.Count,
            document.Id
        );
    }

    private async Task<string> GetDocumentContent(Document document)
    {
        if (document.Content == null)
        {
            throw new Exception("Document content is null");
        }

        return Encoding.UTF8.GetString(await _fileManager.GetContent(document.Content));
    }

    private List<Chunk> AddChunks(Document document, List<ChunkInfo> chunkInfos)
    {
        var allChunks = new List<Chunk>();
        var currentTime = DateTime.UtcNow;

        for (var i = 0; i < chunkInfos.Count; i++)
        {
            var chunk = new Chunk
            {
                Document = document,
                DocumentType = document.DocumentType,
                // Upper-invariant at the write: the vector arm's ticker filter is an EXACT
                // equality against the Chunk ticker btree index (EmbeddingRepository), so the
                // stored case must be an invariant, not a convention. Mechanical case
                // normalization only — the symbol itself is authoritative.
                Ticker = UsEquityDirectory.MainLine(document.Issuer)?.Ticker?.ToUpperInvariant(),
                ReportingDate = DateTime.SpecifyKind(
                    document.ReportingDate.ToDateTime(TimeOnly.MinValue),
                    DateTimeKind.Utc
                ),
                Index = i,
                StartPosition = chunkInfos[i].StartPosition,
                EndPosition = chunkInfos[i].EndPosition,
                StartLineNumber = chunkInfos[i].StartLineNumber,
                Content = chunkInfos[i].Content,
                CreationTime = currentTime,
            };

            _chunkRepository.Add(chunk);
            allChunks.Add(chunk);
        }

        return allChunks;
    }

    private static void StampVersion(
        Document document,
        int chunkerVersion = Document.CurrentChunkerVersion
    )
    {
        document.ChunkerVersion = chunkerVersion;
        document.ChunkReplayFailedAt = null;
    }

    private async Task MarkChunked(Document document)
    {
        document.ChunkedAt = DateTime.UtcNow;
        await _chunkRepository.SaveChanges();
    }

    /// <summary>
    /// Embeds the given chunks and stages the successful ones for the batch save. Entries
    /// the embedding client could not produce (null, positionally aligned to the input) are
    /// skipped, so an empty result means nothing in this document could be embedded.
    /// </summary>
    private async Task<List<Embedding>> GenerateEmbeddingsForChunks(List<Chunk> chunks)
    {
        var chunkContents = chunks.Select(c => c.Content).ToList();

        var embeddings = await _embeddingClient.GenerateEmbeddings(chunkContents);

        // embeddings is positionally aligned to chunks; an entry is null when
        // that chunk could not be embedded (e.g. the model returned a NaN
        // vector and Ollama 500'd). Skip those chunks instead of failing the
        // whole batch — they simply stay unembedded and can be retried later.
        var count = Math.Min(chunks.Count, embeddings.Count);
        var added = new List<Embedding>();
        for (int i = 0; i < count; i++)
        {
            if (embeddings[i] == null)
            {
                continue;
            }

            var embedding = new Embedding
            {
                Chunk = chunks[i],
                Model = _embeddingConfig.ModelName,
                Vector = new Vector(embeddings[i]),
                VectorDimension = embeddings[i].Length,
                CreationTime = DateTime.UtcNow,
            };
            added.Add(embedding);
        }

        // Staged only once every row is built, so a document that fails midway leaves none behind.
        added.ForEach(embedding => _embeddingRepository.Add(embedding));
        return added;
    }

    // One save for the whole batch: a save per document cost a database round trip each, which
    // halved this lane once the database sat 35 ms away. If that save fails, each document is
    // saved on its own again, so one document's bad rows never cost the others theirs.
    private async Task<int> SaveEmbeddings(List<EmbeddedDocument> documents)
    {
        if (documents.Count == 0)
        {
            return 0;
        }

        try
        {
            await _embeddingRepository.SaveChanges();
            documents.ForEach(LogEmbedded);
            return documents.Sum(document => document.Embeddings.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Saving embeddings for {Count} documents together failed; saving each on its own",
                documents.Count
            );
        }

        // Removing a row never saved only stops tracking it.
        documents.ForEach(document => _embeddingRepository.Delete(document.Embeddings));
        var saved = 0;
        foreach (var document in documents)
        {
            document.Embeddings.ForEach(embedding => _embeddingRepository.Add(embedding));
            try
            {
                await _embeddingRepository.SaveChanges();
                LogEmbedded(document);
                saved += document.Embeddings.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _embeddingRepository.Delete(document.Embeddings);
                _logger.LogWarning(
                    ex,
                    "Skipping embeddings for document {DocumentId} after an unexpected "
                        + "error; continuing with the rest",
                    document.DocumentId
                );
            }
        }

        return saved;
    }

    private void LogEmbedded(EmbeddedDocument document) =>
        _logger.LogInformation(
            "Generated embeddings for {Embedded}/{Count} chunks of document {DocumentId}",
            document.Embeddings.Count,
            document.ChunkCount,
            document.DocumentId
        );

    private sealed record EmbeddedDocument(
        Guid DocumentId,
        int ChunkCount,
        List<Embedding> Embeddings
    );
}
