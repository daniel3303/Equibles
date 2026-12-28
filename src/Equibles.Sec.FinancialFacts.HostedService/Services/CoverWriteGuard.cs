using System.Runtime.ExceptionServices;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Runs what one reading of a cover changes in the latest-symbol rows as a whole: the rows and their proof, the ticker
/// evidence, the classification, and the filings sent back to the worker.
/// </summary>
/// <remarks>
/// <para>
/// The filing's own row is locked first, which a recapture must update. A reading whose capture, issuer or filing
/// identity the stored document no longer has then changes nothing.
/// </para>
/// <para>
/// The filings sent back are not locked beforehand, so two readings that send each other back can deadlock. PostgreSQL
/// ends one of them, and that one starts again from nothing: a new scope, a new lock, and everything read and decided
/// anew. A change must therefore keep no result of its own outside the scope it is given.
/// </para>
/// </remarks>
internal sealed class CoverWriteGuard(IServiceScopeFactory scopeFactory, ILogger logger)
{
    private const int MaxTries = 3;

    /// <summary>Applies the change only while the store still has the capture <paramref name="read"/> was read from.</summary>
    public Task WriteIfCurrent(
        Document read,
        Func<IServiceScope, Task> change,
        CancellationToken cancellationToken
    ) => Write(read, change, needsCurrentCapture: true, cancellationToken);

    /// <summary>
    /// Applies the change whatever the store has by now, for one that tests the stored document itself.
    /// </summary>
    public Task Write(
        Document read,
        Func<IServiceScope, Task> change,
        CancellationToken cancellationToken
    ) => Write(read, change, needsCurrentCapture: false, cancellationToken);

    private async Task Write(
        Document read,
        Func<IServiceScope, Task> change,
        bool needsCurrentCapture,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var conflict = await Try(read, change, needsCurrentCapture, cancellationToken);
            if (conflict == null)
                return;
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt == MaxTries)
                conflict.Throw();
            logger.LogInformation(
                "Cover write of document {DocumentId} met another one on try {Attempt}; starting again.",
                read.Id,
                attempt
            );
        }
    }

    // A conflict is returned, not thrown: a host's execution strategy may retry on its own, and would then repeat it on
    // top of the tries counted here. Its retries of a lost connection stay as configured, each in a scope of its own.
    private async Task<ExceptionDispatchInfo> Try(
        Document read,
        Func<IServiceScope, Task> change,
        bool needsCurrentCapture,
        CancellationToken cancellationToken
    )
    {
        await using var strategyScope = scopeFactory.CreateAsyncScope();
        return await Database(strategyScope)
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async token =>
                {
                    try
                    {
                        await Run(read, change, needsCurrentCapture, token);
                        return null;
                    }
                    catch (Exception ex) when (IsWriteConflict(ex))
                    {
                        return ExceptionDispatchInfo.Capture(ex);
                    }
                },
                cancellationToken
            );
    }

    private async Task Run(
        Document read,
        Func<IServiceScope, Task> change,
        bool needsCurrentCapture,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = Database(scope);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        // FOR NO KEY UPDATE lets rows that refer to the document be stored meanwhile.
        await dbContext.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM "Document" WHERE "Id" = {read.Id} FOR NO KEY UPDATE""",
            cancellationToken
        );
        // Read once the lock is held: a recapture it waited for has committed by now.
        if (needsCurrentCapture && !await IsCurrent(dbContext, read, cancellationToken))
        {
            logger.LogInformation(
                "Cover of document {DocumentId} changes nothing: the stored filing is no longer the one that was read.",
                read.Id
            );
            return;
        }
        await change(scope);
        await transaction.CommitAsync(cancellationToken);
    }

    private static Task<bool> IsCurrent(
        EquiblesFinancialDbContext dbContext,
        Document read,
        CancellationToken cancellationToken
    ) =>
        BareCommonTitle
            .ReadableCovers(dbContext.Set<Document>())
            .AnyAsync(
                stored =>
                    stored.Id == read.Id
                    && stored.XbrlContentId == read.XbrlContentId
                    && stored.EquityIssuerId == read.EquityIssuerId
                    && stored.AccessionNumber == read.AccessionNumber
                    && stored.DocumentType == read.DocumentType
                    && stored.ReportingDate == read.ReportingDate,
                cancellationToken
            );

    // EF wraps what a save or the provider's strategy throws.
    private static bool IsWriteConflict(Exception exception)
    {
        for (var cause = exception; cause != null; cause = cause.InnerException)
            if (
                cause is PostgresException
                {
                    SqlState: PostgresErrorCodes.DeadlockDetected
                        or PostgresErrorCodes.SerializationFailure
                }
            )
                return true;
        return false;
    }

    private static EquiblesFinancialDbContext Database(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
}
