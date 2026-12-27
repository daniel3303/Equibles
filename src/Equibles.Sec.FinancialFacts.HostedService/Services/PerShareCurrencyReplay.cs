using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// The European reports to read once more because their stored rows leave the currency of a per-share figure in doubt.
/// A finite correction: remove it, with its arm in <c>XbrlFactsExtractionWorker.SelectDueDocuments</c>, once
/// <see cref="Due"/> finds nothing in production and no older worker runs. The worker that knows the rule picks the
/// reports itself: a migration that sent them back would run while the previous release still reads.
/// </summary>
internal static class PerShareCurrencyReplay
{
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Every representation read below <see cref="XbrlFactExtractionService.PerShareCurrencyVersion"/> that stores
    /// a per-share figure in a currency none of its money facts uses, or stores the same amount for the same line and
    /// period in another currency than another report of the company does. The second is the only trace a restatement
    /// leaves where no row in the filed currency was ever stored beside it.
    /// </summary>
    public static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        CancellationToken cancellationToken
    )
    {
        var concepts = await PerShareScaleReplay.PerShareConcepts(dbContext, cancellationToken);
        var figures = Figures(dbContext, concepts);
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var unread = await Unread(documents)
                .Select(document => document.Id)
                .ToHashSetAsync(cancellationToken);
            if (unread.Count == 0)
                return [];
            var unused = await figures
                .Select(figure => new { figure.DocumentId, figure.Unit })
                .Distinct()
                .Where(figure =>
                    !dbContext
                        .Set<FinancialFact>()
                        .Any(money =>
                            money.DocumentId == figure.DocumentId
                            && money.DimensionsKey == ""
                            && money.Unit + "/shares" == figure.Unit
                        )
                )
                .Select(figure => figure.DocumentId.Value)
                .ToListAsync(cancellationToken);
            // Compared here: the store joins the figures to themselves through nested loops and does not come back.
            var stored = await figures
                .Where(figure => figure.Value != 0)
                .Select(figure => new
                {
                    figure.EquityIssuerId,
                    figure.FinancialConceptId,
                    figure.PeriodStart,
                    figure.PeriodEnd,
                    figure.DimensionsKey,
                    figure.Value,
                    figure.Unit,
                    DocumentId = figure.DocumentId.Value,
                })
                .ToListAsync(cancellationToken);
            var disputed = stored
                .GroupBy(figure =>
                    (
                        figure.EquityIssuerId,
                        figure.FinancialConceptId,
                        figure.PeriodStart,
                        figure.PeriodEnd,
                        figure.DimensionsKey,
                        figure.Value
                    )
                )
                .SelectMany(amount =>
                    amount.Where(figure =>
                        amount.Any(other =>
                            other.Unit != figure.Unit && other.DocumentId != figure.DocumentId
                        )
                    )
                )
                .Select(figure => figure.DocumentId);
            return unused.Union(disputed).Where(unread.Contains).ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    private static IQueryable<FinancialFact> Figures(
        EquiblesFinancialDbContext dbContext,
        List<Guid> concepts
    ) =>
        dbContext
            .Set<FinancialFact>()
            .AsNoTracking()
            .Where(fact =>
                concepts.Contains(fact.FinancialConceptId)
                && fact.DocumentId != null
                && EF.Functions.Like(fact.Unit, "___/shares")
                && (
                    fact.Form == DocumentType.EsefAnnualReport
                    || fact.Form == DocumentType.EsefReport
                )
            );

    // The selection the worker applies to this list: a report it would pass over must not keep the list from emptying.
    private static IQueryable<Document> Unread(IQueryable<Document> documents) =>
        documents.Where(document =>
            document.XbrlFactsVersion < XbrlFactExtractionService.PerShareCurrencyVersion
            && (
                document.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                || document.XbrlFactsAttemptVersion
                    < XbrlFactExtractionService.PerShareCurrencyVersion
            )
            && document.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                document.DocumentType == DocumentType.EsefAnnualReport
                || document.DocumentType == DocumentType.EsefReport
            )
        );
}
