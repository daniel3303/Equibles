using System.Diagnostics;
using Equibles.Sec.Data.Models.Chunks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.BusinessLogic.Search;

// The keyword arm of a search inside one document. The index holds every stored passage, so asking
// it for one document's costs hundreds of times what reading and ranking that document here does.
public partial class HybridChunkSearcher
{
    // Reading and splitting a longer document whole would cost more than the index passes it saves.
    private const int OneDocumentPassageLimit = 2000;

    // A read that needs this long, instead of milliseconds, met a database under load: the index
    // passes have budgets and fallbacks for that.
    private const int OneDocumentReadTimeoutSeconds = 1;

    // Null leaves the search to the index.
    private async Task<ChunkSearchOutcome> SearchOneDocument(
        string query,
        QueryVector queryVector,
        Guid documentId,
        int maxResults,
        bool disjunctiveFallback,
        bool semanticActive,
        CancellationToken cancellationToken
    )
    {
        if (PlainQuery.Read(query) is not { } typed)
        {
            LogLeftToTheIndex("the query's syntax");
            return null;
        }

        PassageWordCounts counts;
        List<Chunk> passages;
        List<RankedPassage> ranked;
        var stopwatch = new Stopwatch();
        try
        {
            counts = _wordCounts.Value;
            stopwatch.Start();
            passages = await ReadPassages(documentId, cancellationToken);
            stopwatch.Stop();
            if (passages.Count > OneDocumentPassageLimit)
            {
                LogLeftToTheIndex("the document's length");
                return null;
            }
            ranked = PassageRanking.Rank(passages, typed, counts);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(exception);
            return null;
        }

        // The same two passes as over the index: passages with every word lead, and only when they
        // cannot fill the request do passages with any word follow.
        var pool = Math.Max(maxResults, _options.CandidatePoolSize);
        var keyword = ranked
            .Where(passage => passage.HoldsAll)
            .Take(pool)
            .Select(passage => passage.Passage)
            .ToList();
        if (
            disjunctiveFallback
            && keyword.Select(chunk => PassageOf(chunk)).Distinct().Count() < maxResults
        )
            keyword = keyword.Union(ranked.Take(pool).Select(passage => passage.Passage)).ToList();

        List<Guid> vectorIds =
            semanticActive && passages.Count > 0
                ? await RankSemantically(
                    fund: null,
                    queryVector,
                    keyword,
                    corpusArmSafe: true,
                    ticker: null,
                    documentId,
                    documentType: null,
                    startDate: null,
                    endDate: null,
                    cancellationToken
                )
                : [];
        var byId = passages.ToDictionary(passage => passage.Id);
        // The document was cut into new passages since they were read above.
        if (vectorIds.Exists(id => !byId.ContainsKey(id)))
            return null;
        var fused = RrfFusion
            .Fuse([keyword.Select(passage => passage.Id).ToList(), vectorIds], _options.RrfK)
            .Select(id => byId[id]);
        var chosen = ApplyPoolControls(fused, 0)
            .Take(maxResults)
            .Select(passage => passage.Id)
            .ToList();

        List<Chunk> results;
        try
        {
            results = await MaterializeInOrder(chosen, [], cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(exception);
            return null;
        }
        // The same, found only here because no vector named a new passage.
        if (results.Count < chosen.Count)
            return null;

        _logger.LogInformation(
            "Document searched in memory: {Passages} passages, {Unlisted} query words outside the list counted from {Counted} passages, read in {ElapsedMs} ms",
            passages.Count,
            typed.SelectMany(word => word.Words).Distinct().Count(word => !counts.Lists(word)),
            counts.Passages,
            stopwatch.ElapsedMilliseconds
        );
        return new ChunkSearchOutcome(results, Incomplete: false);
    }

    // Untracked and without the columns no ranking reads: only the chosen passages are loaded whole.
    private async Task<List<Chunk>> ReadPassages(
        Guid documentId,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(OneDocumentReadTimeoutSeconds));
        return await _chunkRepository
            .GetAll()
            .Where(chunk => chunk.DocumentId == documentId)
            .OrderBy(chunk => chunk.Index)
            .Take(OneDocumentPassageLimit + 1)
            .Select(chunk => new Chunk
            {
                Id = chunk.Id,
                Index = chunk.Index,
                StartLineNumber = chunk.StartLineNumber,
                Content = chunk.Content,
                DocumentType = chunk.DocumentType,
                Ticker = chunk.Ticker,
                ReportingDate = chunk.ReportingDate,
            })
            .ToListAsync(deadline.Token);
    }

    private void LogFailed(Exception exception) =>
        _logger.LogWarning(
            exception,
            "Searching a document in memory failed or timed out; searching the index"
        );

    private void LogLeftToTheIndex(string reason) =>
        _logger.LogInformation("Document search left to the index because of {Reason}", reason);
}
