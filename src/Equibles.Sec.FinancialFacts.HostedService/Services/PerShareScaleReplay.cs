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
    /// The stored European per-share figures of an issuer that are exactly a hundred times what another of its reports
    /// states for the same line, unit and period.
    /// </summary>
    public static IQueryable<MinorUnitPair> MinorUnitPairs(EquiblesFinancialDbContext dbContext)
    {
        var facts = dbContext
            .Set<FinancialFact>()
            .Where(fact =>
                fact.DimensionsKey == ""
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            );
        return from concept in PerShareConcepts(dbContext)
            join larger in facts on concept.Id equals larger.FinancialConceptId
            join smaller in facts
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
            where smaller.Value != 0 && larger.Value == smaller.Value * 100
            select new MinorUnitPair { Larger = larger, Smaller = smaller };
    }

    /// <summary>
    /// A thousand and up: inline reports only, since an xBRL-JSON copy is corrected from its inline one without being
    /// read again. A hundred: every report, since its own profit and share count can prove it too.
    /// </summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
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
            from concept in PerShareConcepts(dbContext)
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
        var minorUnits =
            from pair in MinorUnitPairs(dbContext)
            join document in dbContext.Set<Document>()
                on new { pair.Larger.EquityIssuerId, pair.Larger.AccessionNumber } equals new
                {
                    document.EquityIssuerId,
                    document.AccessionNumber,
                }
            where
                document.XbrlFactsVersion < XbrlFactExtractionService.MinorUnitReplayVersion
                && document.XbrlStatus == XbrlCaptureStatus.Captured
            select document.Id;
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var reports = await due.Distinct().ToListAsync(cancellationToken);
            return reports
                .Union(await minorUnits.Distinct().ToListAsync(cancellationToken))
                .ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    private static IQueryable<FinancialConcept> PerShareConcepts(
        EquiblesFinancialDbContext dbContext
    )
    {
        var tags = PerShareScale.Tags;
        return dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull && tags.Contains(concept.Tag)
            );
    }

    internal sealed class MinorUnitPair
    {
        public FinancialFact Larger { get; init; }
        public FinancialFact Smaller { get; init; }
    }
}
