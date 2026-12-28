using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Helpers;

internal sealed class FactWriteObserver(
    Func<EquiblesFinancialDbContext, CancellationToken, Task> reconcile,
    string concept = null
) : IFinancialFactWritePolicy
{
    internal List<Guid> Locks { get; } = [];
    internal int Publications { get; private set; }
    internal TaskCompletionSource Waiting { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Guid _transaction;
    private EquiblesFinancialDbContext _writer;

    public bool Includes(string taxonomy, string tag) =>
        concept != null ? tag == concept : tag is "ProfitLoss" or "NetIncomeLoss";

    public async Task LockIssuer(
        EquiblesFinancialDbContext db,
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        _transaction = db.Database.CurrentTransaction.TransactionId;
        _writer = db;
        Locks.Add(issuerId);
        Waiting.TrySetResult();
        await Lock(db, issuerId, cancellationToken);
    }

    internal static Task Lock(EquiblesFinancialDbContext db, Guid id, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(761, hashtext({id.ToString()}))",
            token
        );

    public async Task Reconcile(
        EquiblesFinancialDbContext db,
        IReadOnlyList<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        db.Should().BeSameAs(_writer);
        db.Database.CurrentTransaction.TransactionId.Should().Be(_transaction);
        issuerIds.Should().Equal(Locks.TakeLast(issuerIds.Count));
        Publications++;
        await reconcile(db, cancellationToken);
    }
}
