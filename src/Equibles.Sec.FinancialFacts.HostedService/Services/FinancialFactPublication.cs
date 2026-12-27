using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

internal sealed class FinancialFactPublication(IServiceScopeFactory scopes) : IAsyncDisposable
{
    private AsyncServiceScope? _scope;
    private IServiceProvider Services => (_scope ??= scopes.CreateAsyncScope()).ServiceProvider;

    internal IFinancialFactWritePolicy Policy => Services.GetService<IFinancialFactWritePolicy>();

    public ValueTask DisposeAsync() => _scope?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static IServiceScope Open(
        IServiceScopeFactory scopes,
        EquiblesFinancialDbContext publication,
        out EquiblesFinancialDbContext db
    )
    {
        if (publication != null)
        {
            db = publication;
            return null;
        }
        var scope = scopes.CreateScope();
        try
        {
            db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    // Null keeps the ordinary per-batch scopes and transactions. A participating writer
    // instead passes its one context through every batch and withdrawal.
    internal async Task<T> Run<T>(
        BalanceSheetRefusalGate gate,
        Guid issuerId,
        Func<IFinancialFactWritePolicy, bool> affects,
        Func<EquiblesFinancialDbContext, Task<T>> write,
        CancellationToken cancellationToken
    )
    {
        var policy = Policy;
        if (policy == null || !affects(policy))
            return await write(null);

        // Both importers take the existing issuer lease first. No document row may be
        // locked until after the policy lock, as a merge takes that lock before rekeying it.
        await using var lease = await gate.Hold(issuerId, cancellationToken);
        var db = Services.GetRequiredService<EquiblesFinancialDbContext>();
        if (db.Database.CurrentTransaction != null)
            return await Publish(db, policy);

        var first = true;
        return await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async _ =>
                {
                    if (first)
                    {
                        first = false;
                        return await Attempt(db, policy);
                    }
                    // A failed attempt can leave tracked rows and scoped host state behind.
                    await using var retry = scopes.CreateAsyncScope();
                    return await Attempt(
                        retry.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                        retry.ServiceProvider.GetRequiredService<IFinancialFactWritePolicy>()
                    );
                },
                cancellationToken
            );

        async Task<T> Attempt(
            EquiblesFinancialDbContext context,
            IFinancialFactWritePolicy participant
        )
        {
            await using var transaction = await context.Database.BeginTransactionAsync(
                cancellationToken
            );
            var result = await Publish(context, participant);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }

        async Task<T> Publish(
            EquiblesFinancialDbContext context,
            IFinancialFactWritePolicy participant
        )
        {
            await participant.LockIssuer(context, issuerId, cancellationToken);
            var result = await write(context);
            // Set-based updates bypass tracked entities. Reconciliation reads the final rows.
            context.ChangeTracker.Clear();
            await participant.Reconcile(context, [issuerId], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    internal static Task InTransaction(
        EquiblesFinancialDbContext db,
        Func<Task> write,
        CancellationToken cancellationToken
    )
    {
        if (db.Database.CurrentTransaction != null)
            return write();

        return db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async _ =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(
                        cancellationToken
                    );
                    await write();
                    await transaction.CommitAsync(cancellationToken);
                },
                cancellationToken
            );
    }
}
