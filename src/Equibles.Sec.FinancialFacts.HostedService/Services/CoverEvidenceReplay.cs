using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The stored reports whose cover was read before <see cref="IssuerCoverEvidence"/> existed and whose company states
/// earnings per share by class, the only ones whose class evidence a per-share line needs. Every other filing gets its
/// evidence when the facts sweep reads it for a reason of its own.
/// </summary>
internal static class CoverEvidenceReplay
{
    // One index range per company, over a table larger than memory.
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The reports that carry a cover and the per-share figures its classes explain.</summary>
    internal static DocumentType[] Forms => XbrlFactExtractionService.FinancialStatementForms;

    /// <summary>Up to <paramref name="limit"/> reports still to read, newest filed first.</summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var concepts = await PerShareConcepts(dbContext, cancellationToken);
            var issuers = await IssuersStatingClasses(dbContext, concepts)
                .ToListAsync(cancellationToken);
            return await Unread(documents, dbContext.Set<IssuerCoverEvidence>(), issuers)
                .OrderByDescending(document => document.ReportingDate)
                .ThenBy(document => document.Id)
                .Select(document => document.Id)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    internal static IQueryable<Document> Unread(
        IQueryable<Document> documents,
        IQueryable<IssuerCoverEvidence> evidence,
        List<Guid> issuerIds
    ) =>
        documents.Where(document =>
            issuerIds.Contains(document.EquityIssuerId)
            && document.XbrlStatus == XbrlCaptureStatus.Captured
            && (document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl)
            && document.XbrlContentId != null
            && document.AccessionNumber != null
            && (
                document.XbrlUncompressedSize == null
                || document.XbrlUncompressedSize <= XbrlFilingRead.MaxParseableEnvelopeBytes
            )
            // Forms, spelled out for EF.
            && (
                document.DocumentType == DocumentType.TenK
                || document.DocumentType == DocumentType.TenKa
                || document.DocumentType == DocumentType.TenQ
                || document.DocumentType == DocumentType.TenQa
                || document.DocumentType == DocumentType.TwentyF
                || document.DocumentType == DocumentType.TwentyFa
                || document.DocumentType == DocumentType.FortyF
                || document.DocumentType == DocumentType.FortyFa
            )
            && !evidence.Any(row =>
                row.DocumentId == document.Id
                && (
                    row.ReaderVersion >= CoverEvidenceWriter.ReaderVersion
                    || row.AttemptVersion >= CoverEvidenceWriter.ReaderVersion
                        && row.Attempts >= Document.MaxXbrlFactsAttempts
                )
            )
        );

    internal static IQueryable<Guid> IssuersStatingClasses(
        EquiblesFinancialDbContext dbContext,
        List<Guid> conceptIds
    ) =>
        dbContext
            .Set<EquityIssuer>()
            .Where(issuer =>
                dbContext
                    .Set<FinancialFact>()
                    .Any(fact =>
                        fact.EquityIssuerId == issuer.Id
                        && conceptIds.Contains(fact.FinancialConceptId)
                        && fact.DimensionsKey != ""
                        && dbContext
                            .Set<FinancialDimensionSetMember>()
                            .Any(member =>
                                member.DimensionSetKey == fact.DimensionsKey
                                && SharesOutstandingProvider.ClassOfStockAxes.Contains(member.Axis)
                            )
                    )
            )
            .Select(issuer => issuer.Id);

    private static async Task<List<Guid>> PerShareConcepts(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var names = new[] { "eps-basic", "eps-diluted" }
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var concepts) ? concepts : []
            )
            .Distinct()
            .ToList();
        var tags = names.Select(name => name.Tag).ToList();
        var stored = await dbContext
            .Set<FinancialConcept>()
            .Where(concept => tags.Contains(concept.Tag))
            .Select(concept => new
            {
                concept.Id,
                concept.Taxonomy,
                concept.Tag,
            })
            .ToListAsync(cancellationToken);
        return stored
            .Where(concept =>
                names.Any(name => name.Taxonomy == concept.Taxonomy && name.Tag == concept.Tag)
            )
            .Select(concept => concept.Id)
            .ToList();
    }
}
