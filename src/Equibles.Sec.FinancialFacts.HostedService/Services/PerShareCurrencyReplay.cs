using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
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
    // Reading by document keeps the store on the index of the facts' documents. Joined to all of them at once it walks
    // that whole index.
    private const int BlockSize = 500;

    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

    private const string ScanTag = "Per-share currency replay";

    /// <summary>
    /// The day facts version 14 began to restate per-share figures. A row it restated was stored since, and no other
    /// stored trace tells it from a figure filed in that currency.
    /// </summary>
    internal static readonly DateTime RestatedSince = new(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Every representation read below <see cref="XbrlFactExtractionService.PerShareCurrencyVersion"/>, whatever concept
    /// states the figure, that stores money per share in a currency none of its money facts uses, that stored any since
    /// <see cref="RestatedSince"/>, or that stores the same amount for the same line and period in another currency than
    /// another report of the company does.
    /// </summary>
    public static Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        CancellationToken cancellationToken
    ) => Due(dbContext, documents, Unread(documents), ScanTag, cancellationToken);

    /// <summary>
    /// Those of <paramref name="asked"/> that <see cref="Due(EquiblesFinancialDbContext, IQueryable{Document}, CancellationToken)"/>
    /// lists. A report is only ever compared with others of its company, so it reads no more than theirs.
    /// </summary>
    public static async Task<List<Guid>> DueAmong(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        IReadOnlyCollection<Guid> asked,
        CancellationToken cancellationToken
    )
    {
        var unread = Unread(documents).Where(document => asked.Contains(document.Id));
        var issuerIds = await unread
            .Select(document => document.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return issuerIds.Count == 0
            ? []
            : await Due(
                dbContext,
                documents.Where(document => issuerIds.Contains(document.EquityIssuerId)),
                unread,
                AttemptEntitlementReader.QueryTag,
                cancellationToken
            );
    }

    private static async Task<List<Guid>> Due(
        EquiblesFinancialDbContext dbContext,
        IQueryable<Document> documents,
        IQueryable<Document> candidates,
        string tag,
        CancellationToken cancellationToken
    )
    {
        var timeout = dbContext.Database.GetCommandTimeout();
        dbContext.Database.SetCommandTimeout(ScanTimeout);
        try
        {
            var unread = await candidates
                .Select(document => document.Id)
                .ToHashSetAsync(cancellationToken);
            if (unread.Count == 0)
                return [];
            // A report already read can still be the one that contradicts another.
            var reports = await documents
                .Where(document =>
                    document.DocumentType == DocumentType.EsefAnnualReport
                    || document.DocumentType == DocumentType.EsefReport
                )
                .Select(document => document.Id)
                .ToListAsync(cancellationToken);
            var figures = new List<Figure>();
            var money = new HashSet<(Guid DocumentId, string Unit)>();
            foreach (var block in reports.Chunk(BlockSize).Select(ids => ids.ToList()))
            {
                var facts = dbContext
                    .Set<FinancialFact>()
                    .TagWith(tag)
                    .AsNoTracking()
                    .Where(EsefXbrlOwnership.Fact)
                    .Where(fact =>
                        fact.DocumentId != null && block.Contains(fact.DocumentId.Value)
                    );
                figures.AddRange(
                    await facts
                        .Where(fact => EF.Functions.Like(fact.Unit, "___/shares"))
                        .Select(fact => new Figure(
                            fact.DocumentId.Value,
                            fact.EquityIssuerId,
                            fact.FinancialConceptId,
                            fact.PeriodStart,
                            fact.PeriodEnd,
                            fact.DimensionsKey,
                            fact.Value,
                            fact.Unit,
                            fact.CreationTime
                        ))
                        .ToListAsync(cancellationToken)
                );
                money.UnionWith(
                    (
                        await facts
                            .Where(fact => fact.DimensionsKey == "" && fact.Unit.Length == 3)
                            .Select(fact => new { DocumentId = fact.DocumentId.Value, fact.Unit })
                            .Distinct()
                            .ToListAsync(cancellationToken)
                    ).Select(fact => (fact.DocumentId, fact.Unit))
                );
            }
            var doubtful = figures.Where(figure =>
                figure.CreationTime >= RestatedSince
                || PerShareCurrency.Of(figure.Unit) is { } currency
                    && !money.Contains((figure.DocumentId, currency))
            );
            var disputed = figures
                .Where(figure => figure.Value != 0)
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
                );
            return doubtful
                .Concat(disputed)
                .Select(figure => figure.DocumentId)
                .Distinct()
                .Where(unread.Contains)
                .ToList();
        }
        finally
        {
            dbContext.Database.SetCommandTimeout(timeout);
        }
    }

    private sealed record Figure(
        Guid DocumentId,
        Guid EquityIssuerId,
        Guid FinancialConceptId,
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        string DimensionsKey,
        decimal Value,
        string Unit,
        DateTime CreationTime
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
