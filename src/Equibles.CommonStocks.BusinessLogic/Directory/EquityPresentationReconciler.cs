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

    /// <summary>
    /// Moves one batch; <paramref name="marketCurrencies"/> maps each catalog venue code to its market's currency.
    /// </summary>
    public virtual async Task<int> Reconcile(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        CancellationToken token = default
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var nominated = await issuers
            .GetReplaceablePresentationIssuerIds(extendedSessionCodes, marketCurrencies)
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
        var moved = EquityPresentationRule.Apply(
            await issuers.GetByIds(nominated).ToListAsync(token),
            extendedSessionCodes,
            marketCurrencies
        );
        await issuers.SaveChanges();
        await transaction.CommitAsync(token);
        return moved;
    }
}
