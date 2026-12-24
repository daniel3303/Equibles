using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The European reports read before <see cref="PerShareScaleGate"/> existed whose stored per-share figures can carry a
/// fault it judges. The worker that knows the gate picks them itself: a migration that sent them back would run while
/// the previous release still reads, and that one would store them the old way.
/// </summary>
internal static class PerShareScaleReplay
{
    // Seconds on a warm cache; a cold one took 28, close to the default limit.
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Inline reports only: an xBRL-JSON copy is corrected from its inline one without being read again.
    /// </summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var tags = PerShareScale.Tags;
        var concepts = dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && tags.Contains(concept.Tag)
            );
        // A stored value keeps the places its text printed, so one multiplied by a thousand ends in three zeros and
        // one that lost its decimal separator has no places at all.
        var suspect = dbContext
            .Set<FinancialFact>()
            .FromSql(
                $"""
                SELECT * FROM "FinancialFact"
                WHERE "DimensionsKey" = '' AND "Value" <> 0
                  AND (scale("Value") = 0 OR "Value" % power(10::numeric, 3 - scale("Value")) = 0)
                """
            );
        var due =
            from concept in concepts
            join fact in suspect on concept.Id equals fact.FinancialConceptId
            join document in dbContext.Set<Document>()
                on new { fact.EquityIssuerId, fact.AccessionNumber } equals new
                {
                    document.EquityIssuerId,
                    document.AccessionNumber,
                }
            where
                document.XbrlFactsVersion < XbrlFactExtractionService.PerShareScaleReplayVersion
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlType != XbrlType.JsonXbrl
                && (
                    document.DocumentType == DocumentType.EsefAnnualReport
                    || document.DocumentType == DocumentType.EsefReport
                )
            select document.Id;
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            return await due.Distinct().ToListAsync(cancellationToken);
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }
}
