using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The stored per-share figures of European reports that <see cref="PerShareScaleGate"/> compares, and the reports read
/// before it existed whose fault only that comparison shows. The worker that knows the gate picks them itself: a
/// migration that sent them back would run while the previous release still reads, and that one would store them the old
/// way.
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
    /// The xBRL-JSON reports holding a thousand or a million times what another report states, which have no scale to show
    /// it by, and every report holding a hundred times, whose page or profit can say that it counts in pence or cents.
    /// </summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        CancellationToken cancellationToken
    )
    {
        var pairs = Pairs(
            PerShareFigures(dbContext, await PerShareConcepts(dbContext, cancellationToken))
        );
        // The rule compares to the digit; a tenth either way only spares it the reports it cannot act on.
        var copies =
            from document in Unread(documents, XbrlFactExtractionService.PerShareScaleReplayVersion)
            join pair in pairs
                on new { document.EquityIssuerId, document.AccessionNumber } equals new
                {
                    pair.Larger.EquityIssuerId,
                    pair.Larger.AccessionNumber,
                }
            where
                document.XbrlType == XbrlType.JsonXbrl
                && (
                    Math.Abs(pair.Larger.Value) >= Math.Abs(pair.Smaller.Value) * 900
                        && Math.Abs(pair.Larger.Value) <= Math.Abs(pair.Smaller.Value) * 1100
                    || Math.Abs(pair.Larger.Value) >= Math.Abs(pair.Smaller.Value) * 900_000
                        && Math.Abs(pair.Larger.Value) <= Math.Abs(pair.Smaller.Value) * 1_100_000
                )
            select document.Id;
        // An older read can still need the original comparison for any per-share concept.
        // Once it has run, only an inline EPS row can supply the new evidence.
        var earnings = await dbContext
            .Set<FinancialConcept>()
            .Where(concept =>
                concept.Taxonomy == FactTaxonomy.IfrsFull
                && (
                    concept.Tag == "BasicEarningsLossPerShare"
                    || concept.Tag == "DilutedEarningsLossPerShare"
                )
            )
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
        var minorUnits =
            from document in Unread(documents, XbrlFactExtractionService.MinorUnitReplayVersion)
            join pair in pairs
                on new { document.EquityIssuerId, document.AccessionNumber } equals new
                {
                    pair.Larger.EquityIssuerId,
                    pair.Larger.AccessionNumber,
                }
            where
                pair.Larger.Value == pair.Smaller.Value * 100
                && (
                    document.XbrlFactsVersion
                        < XbrlFactExtractionService.FirstMinorUnitReplayVersion
                    || document.XbrlType == XbrlType.InlineIxbrl
                        && pair.Larger.AccessionNumber != pair.Smaller.AccessionNumber
                        && earnings.Contains(pair.Larger.FinancialConceptId)
                        && (
                            pair.Larger.Unit == "AUD/shares"
                            || pair.Larger.Unit == "EUR/shares"
                            || pair.Larger.Unit == "USD/shares"
                        )
                )
            select document.Id;
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var reports = await copies.Distinct().ToListAsync(cancellationToken);
            return reports
                .Union(await minorUnits.Distinct().ToListAsync(cancellationToken))
                .ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    // A refused value may have disappeared from the fact store or already been corrected.
    // Probe the issuer's ledger by document and accession. A new evaluator stamp can come
    // from settling a different report and says nothing about which document was read.
    internal static IQueryable<Document> JsonLineEvidence(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents
    ) =>
        documents.Where(d =>
            d.XbrlType == XbrlType.JsonXbrl
            && d.XbrlFactsVersion < XbrlFactExtractionService.JsonPerShareReplayVersion
            && d.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                d.DocumentType == DocumentType.EsefAnnualReport
                || d.DocumentType == DocumentType.EsefReport
            )
            && dbContext
                .Set<FinancialFactRefusal>()
                .Any(row =>
                    row.EquityIssuerId == d.EquityIssuerId
                    && row.DocumentId == d.Id
                    && row.AccessionNumber == d.AccessionNumber
                    && row.Form == d.DocumentType
                    && row.DimensionsKey == ""
                    && (
                        row.Rule == nameof(PerShareScaleRule.UnprovenPerShareScale)
                        || row.Rule == nameof(PerShareScaleRule.CorrectedPerShareScale)
                    )
                    && EF.Functions.JsonContains(row.Evidence, """{"fault":"UnscaledCopy"}""")
                    && !EF.Functions.JsonContains(row.Evidence, """{"proof":"InlineCopy"}""")
                )
        );

    internal static IQueryable<Document> JsonLines(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents
    ) =>
        JsonLineEvidence(dbContext, documents)
            .Where(d =>
                d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.JsonPerShareReplayVersion
            );

    // The selection the worker applies to this list (XbrlFactsExtractionWorker.SelectDueDocuments): a report it would
    // pass over must not keep the list from ever emptying.
    private static IQueryable<Document> Unread(IQueryable<Document> documents, int version) =>
        documents.Where(document =>
            document.XbrlFactsVersion < version
            && (
                document.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || document.XbrlFactsAttemptVersion < version
            )
            && document.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                document.DocumentType == DocumentType.EsefAnnualReport
                || document.DocumentType == DocumentType.EsefReport
            )
        );

    // Two reports of one company stating the same line, unit and period.
    private static IQueryable<Pair> Pairs(IQueryable<FinancialFact> figures) =>
        from larger in figures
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
        where smaller.Value != 0
        select new Pair { Larger = larger, Smaller = smaller };

    private sealed class Pair
    {
        public FinancialFact Larger { get; init; }
        public FinancialFact Smaller { get; init; }
    }
}
