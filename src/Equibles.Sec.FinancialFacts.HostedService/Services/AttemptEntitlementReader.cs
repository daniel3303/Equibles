using System.Linq.Expressions;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Looks up by document id which documents a replay owes new attempts (<see cref="AttemptEntitlement"/>). It asks the
/// conditions the sweep selects by, so whoever reads a document, on its turn or on a notification, gets one answer.
/// </summary>
[Service]
public class AttemptEntitlementReader(
    IServiceScopeFactory scopeFactory,
    ILogger<AttemptEntitlementReader> logger
)
{
    /// <summary>Marks the lookup's commands, which otherwise read like those of the sweep's scan.</summary>
    internal const string QueryTag = "Attempt entitlement";

    /// <summary>
    /// The answer for one document as it is stored now, for <see cref="XbrlFactExtractionService.BeginAttempt"/>. A
    /// lookup that fails, or a document that is not live and captured, answers <see cref="AttemptEntitlement.Unknown"/>.
    /// A document without spent attempts costs one command.
    /// </summary>
    public async Task<AttemptEntitlement> Read(Guid documentId, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var found = await Find(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                [documentId],
                currencyScanned: true,
                cancellationToken
            );
            return found.Of(documentId);
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            logger.LogWarning(
                ex,
                "Could not look up what the replays owe document {DocumentId}; its spent attempts stay as they are.",
                documentId
            );
            return AttemptEntitlement.Unknown;
        }
    }

    /// <summary>
    /// The answers for a batch, in a number of commands that does not grow with it.
    /// </summary>
    /// <param name="currencyScanned">
    /// False while the sweep has no complete list of <see cref="PerShareCurrencyReplay"/>: the reports that replay may
    /// reach are then unknown, unless another one owes them attempts.
    /// </param>
    internal static async Task<AttemptEntitlements> Find(
        EquiblesFinancialDbContext db,
        IReadOnlyCollection<Guid> documentIds,
        bool currencyScanned,
        CancellationToken cancellationToken
    )
    {
        var documents = new DocumentRepository(db)
            .GetLiveDocuments()
            .Where(document => document.XbrlStatus == XbrlCaptureStatus.Captured)
            .TagWith(QueryTag);
        var rows = await documents
            .Where(document => documentIds.Contains(document.Id))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var answers = rows.ToDictionary(row => row.Id, _ => AttemptEntitlement.NotDue);
        var spent = rows.Where(XbrlFactExtractionService.MayBeOwedAttempts).ToList();
        if (spent.Count == 0)
            return new AttemptEntitlements(answers, [], [], []);

        var european = spent
            .Where(row =>
                row.DocumentType?.IsEsef() == true
                && row.XbrlFactsVersion < XbrlFactExtractionService.PerShareCurrencyVersion
                && row.XbrlFactsAttemptVersion < XbrlFactExtractionService.PerShareCurrencyVersion
            )
            .Select(row => row.Id)
            .ToList();
        var scale = PerShareScaleReplay.Leads.None;
        List<Guid> currency = [];
        IQueryable<Guid> jsonLines = null;
        if (european.Count > 0)
        {
            var reports = documents.Where(document => european.Contains(document.Id));
            scale = await PerShareScaleReplay.Find(db, reports, cancellationToken);
            if (currencyScanned)
                currency = await PerShareCurrencyReplay.DueAmong(
                    db,
                    documents,
                    european,
                    cancellationToken
                );
            if (spent.Any(row => row.XbrlType == XbrlType.JsonXbrl))
                jsonLines = PerShareScaleReplay
                    .JsonLineEvidence(db, reports)
                    .Where(document =>
                        document.XbrlFactsAttemptVersion
                        < XbrlFactExtractionService.JsonPerShareReplayVersion
                    )
                    .Select(document => document.Id);
        }
        // A thousandfold copy is version 22's lead alone. The sweep's list does not tell the two kinds apart, and its
        // condition is version 24's, so a copy tried since 22 must not reach it from here.
        var stamps = spent.ToDictionary(row => row.Id, row => row.XbrlFactsAttemptVersion);
        List<Guid> scaleOwed =
        [
            .. scale.MinorUnits,
            .. scale.Copies.Where(id =>
                stamps[id] < XbrlFactExtractionService.PerShareScaleReplayVersion
            ),
        ];

        var spentIds = spent.Select(row => row.Id).ToList();
        var owed = await OwedAttempts(
                // The sweep's own entry, which also settles which copies count as another company's.
                XbrlFactsExtractionWorker.SelectDueDocuments(
                    new DocumentRepository(db),
                    // A changed calendar renews the attempts by itself, in BeginAttempt.
                    db.Set<FinancialFactsSyncStatus>().Where(_ => false),
                    db.Set<IssuerSecurityRegistration>(),
                    db.Set<FinancialFact>(),
                    scaleOwed,
                    jsonLines,
                    currency
                )
            )
            .TagWith(QueryTag)
            .Where(document => spentIds.Contains(document.Id))
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);

        if (!currencyScanned)
            foreach (var id in european)
                answers[id] = AttemptEntitlement.Unknown;
        foreach (var id in owed)
            answers[id] = AttemptEntitlement.Due;
        return new AttemptEntitlements(
            answers,
            european,
            [.. scale.Copies, .. scale.MinorUnits],
            currency
        );
    }

    /// <summary>
    /// Of the documents a sweep would select, those it would select with no attempts left: the conditions that give new
    /// attempts compare the version of the last one, and the others only ask that some are left.
    /// </summary>
    internal static IQueryable<Document> OwedAttempts(IQueryable<Document> due) =>
        due.Provider.CreateQuery<Document>(new NoAttemptsLeft().Visit(due.Expression));

    private sealed class NoAttemptsLeft : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node) =>
            node
                is {
                    NodeType: ExpressionType.LessThan,
                    Left: MemberExpression { Member.Name: nameof(Document.XbrlFactsAttempts) }
                }
                ? Expression.Constant(false)
                : base.VisitBinary(node);
    }
}
