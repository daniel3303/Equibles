using System.Diagnostics;
using Equibles.Data;
using Equibles.ParadeDB.EntityFrameworkCore;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

internal static class ChunkRankedScope
{
    private const int InitialCandidateCount = 64;
    internal const int MaximumCandidateCount = 65536;

    // How often one search ranks again because passages it had ranked were replaced before it read
    // them. Each time takes another replacement in those milliseconds.
    internal const int MaximumRereads = 2;

    internal static async Task<List<Chunk>> Read(
        EquiblesFinancialDbContext context,
        IQueryable<Chunk> matching,
        int maxResults,
        FundPassageScope fund,
        string ticker,
        DateOnly? startDate,
        DateOnly? endDate,
        Stopwatch elapsed,
        int budgetSeconds,
        ChunkRankedProgress progress,
        int maximumCandidateCount,
        CancellationToken token,
        IDocumentReadVisibility visibility
    )
    {
        // A retried scan starts over, so it must not report an earlier attempt's round.
        progress.Validated = [];
        if (maxResults <= 0)
            return [];
        var ranked = matching.OrderByDescending(chunk => EF.Functions.Score(chunk.Id));
        var hasParentScope = fund != null || ticker != null || startDate != null || endDate != null;
        if (!hasParentScope && visibility == null)
            return await ranked.Take(maxResults).ToListAsync(token);

        var scoped = hasParentScope
            ? ParentScope(context, fund, ticker, startDate, endDate, visibility)
            : ChunkRepository.FilterVisible(context.Set<Chunk>(), context, visibility);
        var limit = Math.Max(InitialCandidateCount, maxResults);
        var ceiling = Math.Max(maximumCandidateCount, maxResults);
        var rereads = 0;
        while (true)
        {
            SetRemainingBudget(context, elapsed, budgetSeconds, progress, token);
            // A join in this statement disables the index's TopK scan. Read only ranked keys;
            // validate the complete parent scope before admitting any candidate to the answer.
            var candidates = await ranked.Take(limit).Select(chunk => chunk.Id).ToListAsync(token);
            SetRemainingBudget(context, elapsed, budgetSeconds, progress, token);
            var allowed = await scoped
                .Where(chunk => candidates.Contains(chunk.Id))
                .ToListAsync(token);
            var byId = allowed.ToDictionary(chunk => chunk.Id);
            var result = candidates
                .Distinct()
                .Where(byId.ContainsKey)
                .Take(maxResults)
                .Select(id => byId[id])
                .ToList();
            // Every in-scope match ranked inside this prefix is here, so the round is a true top
            // of the answer that a later timeout can still return.
            progress.Validated = result;
            var complete = result.Count == maxResults || candidates.Count < limit;
            if ((complete || limit == ceiling) && rereads < MaximumRereads)
            {
                // Ranked above the last passage of the answer, or anywhere when it is short.
                var unread = candidates
                    .TakeWhile(id => result.Count < maxResults || id != result[^1].Id)
                    .Where(id => !byId.ContainsKey(id))
                    .ToList();
                if (unread.Count > 0)
                {
                    SetRemainingBudget(context, elapsed, budgetSeconds, progress, token);
                    // Gone, not out of scope: the document's new passages were not ranked yet.
                    if (await AnyRemoved(context.Set<Chunk>(), unread, token))
                    {
                        rereads++;
                        continue;
                    }
                }
            }
            if (complete)
                return result;
            if (limit == ceiling)
                throw new ChunkSearchTimeoutException(
                    "BM25 candidate budget exhausted before the filing scope was complete.",
                    null,
                    result
                );
            // Re-read the ranked prefix: score ties need not keep their order across queries.
            // Combining offset pages could skip or duplicate tied candidates.
            limit = (int)Math.Min((long)limit * 2, ceiling);
        }
    }

    /// <summary>Whether any of these passages is no longer stored.</summary>
    internal static async Task<bool> AnyRemoved(
        IQueryable<Chunk> chunks,
        IReadOnlyCollection<Guid> ids,
        CancellationToken token
    )
    {
        var distinct = ids.Distinct().ToList();
        return await chunks.CountAsync(chunk => distinct.Contains(chunk.Id), token)
            < distinct.Count;
    }

    private static IQueryable<Chunk> ParentScope(
        EquiblesFinancialDbContext context,
        FundPassageScope fund,
        string ticker,
        DateOnly? startDate,
        DateOnly? endDate,
        IDocumentReadVisibility visibility
    )
    {
        IQueryable<Document> documents = context.Set<Document>();
        if (visibility != null)
            documents = visibility.Apply(documents);
        if (ticker != null)
            documents = documents.ForListingSymbol(ticker, context);
        if (startDate is { } start)
            documents = documents.Where(document => document.ReportingDate >= start);
        if (endDate is { } end)
            documents = documents.Where(document => document.ReportingDate <= end);
        var documentIds = documents.Select(document => document.Id);
        var chunks = context.Set<Chunk>().Where(chunk => documentIds.Contains(chunk.DocumentId));
        return fund == null ? chunks : fund.Apply(chunks, context);
    }

    private static void SetRemainingBudget(
        EquiblesFinancialDbContext context,
        Stopwatch elapsed,
        int budgetSeconds,
        ChunkRankedProgress progress,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var remaining = TimeSpan.FromSeconds(budgetSeconds) - elapsed.Elapsed;
        if (remaining <= TimeSpan.Zero)
            throw new ChunkSearchTimeoutException(
                $"BM25 chunk search exceeded its {budgetSeconds}s statement budget.",
                null,
                progress.Validated
            );
        context.Database.SetCommandTimeout((int)Math.Ceiling(remaining.TotalSeconds));
    }
}
