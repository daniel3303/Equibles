using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>Reads the funds a filing covers and where each one is in its stored text.</summary>
public class DocumentFundSectionRepository : BaseRepository<DocumentFundSection>
{
    public DocumentFundSectionRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<DocumentFundSection> GetByDocuments(IReadOnlyCollection<Guid> documentIds) =>
        GetAll().Where(section => documentIds.Contains(section.DocumentId));

    public IQueryable<DocumentFundSeries> GetDeclaredFunds(IReadOnlyCollection<Guid> documentIds) =>
        DbContext.Set<DocumentFundSeries>().Where(fund => documentIds.Contains(fund.DocumentId));

    // Apply the fallback predicate only to these excerpts. Bind them as one text[] so ordinality
    // distinguishes equal text at different offsets, including two parts of one passage.
    internal virtual async Task<List<int>> MatchingParts(
        string query,
        string[] parts,
        CancellationToken cancellationToken
    )
    {
        const string sql = """
            SELECT (part.ordinal - 1)::int AS "Value"
            FROM unnest({0}::text[]) WITH ORDINALITY AS part(content, ordinal)
            WHERE to_tsvector('english', part.content)
                  @@ websearch_to_tsquery('english', {1})
            """;
        var database = DbContext.Database;
        var previous = database.GetCommandTimeout();
        database.SetCommandTimeout(1);
        try
        {
            var matches = database.SqlQueryRaw<int>(sql, parts, query);
            return await matches.ToListAsync(cancellationToken);
        }
        finally
        {
            database.SetCommandTimeout(previous);
        }
    }

    /// <summary>The chunks that hold a part of the fund, those of the newest filings first.</summary>
    public async Task<List<Guid>> GetChunkIds(
        string seriesId,
        int maxChunks,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        CancellationToken cancellationToken = default
    )
    {
        var chunks =
            from section in GetAll()
            where section.SeriesId == seriesId
            join chunk in DbContext.Set<Chunk>() on section.DocumentId equals chunk.DocumentId
            where
                section.StartPosition < chunk.EndPosition
                && section.EndPosition > chunk.StartPosition
            select chunk;
        if (documentId is { } id)
            chunks = chunks.Where(chunk => chunk.DocumentId == id);
        if (documentTypes is { Count: > 0 })
        {
            var types = documentTypes.ToList();
            chunks = chunks.Where(chunk => types.Contains(chunk.DocumentType));
        }
        if (startDate is { } start)
            chunks = chunks.Where(chunk => chunk.Document.ReportingDate >= start);
        if (endDate is { } end)
            chunks = chunks.Where(chunk => chunk.Document.ReportingDate <= end);

        return await chunks
            .Select(chunk => new { chunk.Id, chunk.Document.ReportingDate })
            // One chunk can hold two parts of the same fund.
            .Distinct()
            .OrderByDescending(chunk => chunk.ReportingDate)
            .ThenBy(chunk => chunk.Id)
            .Take(maxChunks)
            .Select(chunk => chunk.Id)
            .ToListAsync(cancellationToken);
    }
}
