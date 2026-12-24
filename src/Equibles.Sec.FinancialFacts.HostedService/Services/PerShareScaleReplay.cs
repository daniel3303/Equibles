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
    /// The IFRS concepts a European report files in money per share: each says so in its name. Read before the facts,
    /// because the index of the facts takes a list of concepts and not a condition on their names. The rule itself goes
    /// by the unit.
    /// </summary>
    public static Task<List<Guid>> PerShareConcepts(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && concept.Tag.Contains("PerShare")
            )
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);

    /// <summary>The stored consolidated figures of European reports in money per share.</summary>
    public static IQueryable<FinancialFact> PerShareFigures(
        EquiblesFinancialDbContext dbContext,
        List<Guid> conceptIds
    ) =>
        dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.DimensionsKey == ""
                && EF.Functions.Like(fact.Unit, "___/shares")
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            );

    /// <summary>
    /// Inline reports whose own figures show a fault, and xBRL-JSON ones holding a thousand or a million times what
    /// another report states. A JSON copy of an inline report follows that one without being read again.
    /// </summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = await PerShareConcepts(dbContext, cancellationToken);
        var earningsLines = PerShareScale.EarningsLines.ToList();
        var earningsIds = await dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && earningsLines.Contains(concept.Tag)
            )
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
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
        // The selection the worker applies to this list (XbrlFactsExtractionWorker.SelectDueDocuments): a report it
        // would pass over must not keep the list from ever emptying.
        var unread = documents.Where(document =>
            document.XbrlFactsVersion < XbrlFactExtractionService.PerShareScaleReplayVersion
            && (
                document.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || document.XbrlFactsAttemptVersion
                    < XbrlFactExtractionService.PerShareScaleReplayVersion
            )
            && document.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                document.DocumentType == DocumentType.EsefAnnualReport
                || document.DocumentType == DocumentType.EsefReport
            )
        );
        var inline =
            from fact in suspect
            join document in unread
                on new { fact.EquityIssuerId, fact.AccessionNumber } equals new
                {
                    document.EquityIssuerId,
                    document.AccessionNumber,
                }
            where
                (
                    conceptIds.Contains(fact.FinancialConceptId)
                        && EF.Functions.Like(fact.Unit, "___/shares")
                    // PerShareScale.Judges: earnings are per share in plain money too.
                    || earningsIds.Contains(fact.FinancialConceptId)
                        && EF.Functions.Like(fact.Unit, "___")
                )
                // A report whose type was never recorded is read as an inline one.
                && (document.XbrlType == null || document.XbrlType == XbrlType.InlineIxbrl)
            select document.Id;
        var figures = PerShareFigures(dbContext, conceptIds);
        var copies =
            from document in unread
            join larger in figures
                on new { document.EquityIssuerId, document.AccessionNumber } equals new
                {
                    larger.EquityIssuerId,
                    larger.AccessionNumber,
                }
            join smaller in figures
                on new
                {
                    larger.EquityIssuerId,
                    larger.FinancialConceptId,
                    larger.Unit,
                    larger.PeriodStart,
                    larger.PeriodEnd,
                } equals new
                {
                    smaller.EquityIssuerId,
                    smaller.FinancialConceptId,
                    smaller.Unit,
                    smaller.PeriodStart,
                    smaller.PeriodEnd,
                }
            // The rule compares to the digit; a tenth either way only spares it the reports it cannot act on.
            where
                document.XbrlType == XbrlType.JsonXbrl
                && smaller.Value != 0
                && (
                    Math.Abs(larger.Value) >= Math.Abs(smaller.Value) * 900
                        && Math.Abs(larger.Value) <= Math.Abs(smaller.Value) * 1100
                    || Math.Abs(larger.Value) >= Math.Abs(smaller.Value) * 900_000
                        && Math.Abs(larger.Value) <= Math.Abs(smaller.Value) * 1_100_000
                )
            select document.Id;
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var reports = await inline.Distinct().ToListAsync(cancellationToken);
            return reports.Union(await copies.Distinct().ToListAsync(cancellationToken)).ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }
}
