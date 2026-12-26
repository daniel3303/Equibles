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
        CancellationToken token
    )
    {
        // A retried scan starts over, so it must not report an earlier attempt's round.
        progress.Validated = [];
        if (maxResults <= 0)
            return [];
        var ranked = matching.OrderByDescending(chunk => EF.Functions.Score(chunk.Id));
        if (fund == null && ticker == null && startDate == null && endDate == null)
            return await ranked.Take(maxResults).ToListAsync(token);

        var scoped = ParentScope(context, fund, ticker, startDate, endDate);
        var limit = Math.Max(InitialCandidateCount, maxResults);
        var ceiling = Math.Max(maximumCandidateCount, maxResults);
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
            if (result.Count == maxResults || candidates.Count < limit)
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

    private static IQueryable<Chunk> ParentScope(
        EquiblesFinancialDbContext context,
        FundPassageScope fund,
        string ticker,
        DateOnly? startDate,
        DateOnly? endDate
    )
    {
        IQueryable<Document> documents = context.Set<Document>();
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
