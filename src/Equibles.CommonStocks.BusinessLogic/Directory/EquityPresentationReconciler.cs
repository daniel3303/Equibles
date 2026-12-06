using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Recurring reconciliation of <see cref="EquityPresentationRule"/>: the importer and the snapshot reconcile apply the
/// rule as they write, but a settled row is never re-imported and other writers withdraw lines too, so a company can
/// still be left presented by a line that cannot present it. Each call moves one bounded batch.
/// </summary>
[Service]
public class EquityPresentationReconciler(IServiceScopeFactory scopeFactory)
{
    // Bounds one transaction under the global directory lock; a larger backlog drains over later calls.
    internal const int BatchSize = 200;

    public virtual async Task<int> Reconcile(
        IReadOnlyCollection<string> extendedSessionCodes,
        CancellationToken token = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var nominated = await issuers
            .GetReplaceablePresentationIssuerIds(extendedSessionCodes)
            .Take(BatchSize)
            .ToListAsync(token);
        if (nominated.Count == 0)
            return 0;
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(token);
        if (transaction == null)
            throw new InvalidOperationException(
                "Presentation reconciliation requires an independent relational transaction."
            );
        await issuers.LockIssuersForNoKeyUpdate(nominated, token);
        var moves = (await issuers.GetByIds(nominated).ToListAsync(token))
            .Select(issuer =>
                (
                    Issuer: issuer,
                    Line: EquityPresentationRule.Replacement(issuer, extendedSessionCodes)
                )
            )
            .Where(move => move.Line != null)
            .ToList();
        foreach (var (issuer, line) in moves)
            issuer.Presentation.Listing = line;
        await issuers.SaveChanges();
        await transaction.CommitAsync(token);
        return moves.Count;
    }
}
