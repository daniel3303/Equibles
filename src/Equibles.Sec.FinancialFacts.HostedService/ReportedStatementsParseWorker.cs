using System.Data;
using System.Linq.Expressions;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService;

/// <summary>
/// Reconstructs as-reported statements from already-captured R-file bundles. Purely local work
/// (no EDGAR), version-stamped: a document qualifies while its
/// <see cref="Document.ReportedStatementsParseVersion"/> is below
/// <see cref="Document.ReportedStatementsParserVersion"/>, so bumping the parser re-derives the
/// corpus, and again once its issuer's fiscal year end is corrected. Per-document failures are
/// attempt-capped so one unparseable bundle can't starve the queue. Each cycle ends by classifying
/// again the statements a changed classifier left behind (<see cref="ReportedStatementKindSweep"/>).
/// </summary>
public class ReportedStatementsParseWorker : BaseScraperWorker
{
    private const int KindBatchSize = 500;

    private readonly ReportedStatementsParseOptions _options;

    protected override string WorkerName => "As-reported statements parse";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FinancialFactsScraper;

    // Let live capture land bundles first after a deploy; this sweep has no external budget.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(12);

    protected override bool SkipStartupCycleWhenFresh => true;

    internal static Expression<Func<Document, bool>> NeedsCurrentParser =>
        document =>
            document.ReportedStatementsParseVersion < Document.ReportedStatementsParserVersion
            && (
                document.ReportedStatementsParseAttemptVersion
                    < Document.ReportedStatementsParserVersion
                || document.ReportedStatementsParseAttempts
                    < Document.MaxReportedStatementsParseAttempts
            );

    /// <summary>
    /// Captured documents whose statements were labelled before their issuer's fiscal year end was
    /// corrected: a statement's fiscal year and period are read against that year end at parse, so
    /// the correction leaves them under the old calendar until the bundle is parsed again. A parse
    /// rewrites the statements, which takes the document out of this set.
    /// </summary>
    internal static IQueryable<Document> LabelledBeforeYearEndChange(
        IQueryable<Document> captured,
        IQueryable<ReportedFinancialStatement> statements
    ) =>
        captured.Where(document =>
            document.Issuer.FiscalYearEndMonthChangedAt != null
            && document.ReportedStatementsParseAttempts
                < Document.MaxReportedStatementsParseAttempts
            && statements.Any(statement =>
                statement.DocumentId == document.Id
                && statement.CreationTime < document.Issuer.FiscalYearEndMonthChangedAt
            )
        );

    // Foreign annual forms replay first, then 6-Ks, then everything else newest first: a foreign
    // issuer's statement readers wait until its whole annual corpus carries the current version.
    internal static readonly Expression<Func<Document, bool>>[] ReplayTiers =
    [
        document =>
            document.DocumentType == DocumentType.TwentyF
            || document.DocumentType == DocumentType.TwentyFa
            || document.DocumentType == DocumentType.FortyF
            || document.DocumentType == DocumentType.FortyFa,
        document =>
            document.DocumentType == DocumentType.SixK
            || document.DocumentType == DocumentType.SixKa,
        document =>
            document.DocumentType != DocumentType.TwentyF
            && document.DocumentType != DocumentType.TwentyFa
            && document.DocumentType != DocumentType.FortyF
            && document.DocumentType != DocumentType.FortyFa
            && document.DocumentType != DocumentType.SixK
            && document.DocumentType != DocumentType.SixKa,
    ];

    // One query per tier keeps each sort on a filtered set instead of ranking the whole backlog.
    internal static async Task<List<Document>> NextReplayBatch(
        IQueryable<Document> pending,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        var batch = new List<Document>();
        foreach (var tier in ReplayTiers)
        {
            if (batch.Count >= batchSize)
            {
                break;
            }
            batch.AddRange(
                await pending
                    .Where(tier)
                    .OrderByDescending(document => document.ReportingDate)
                    .Take(batchSize - batch.Count)
                    .ToListAsync(cancellationToken)
            );
        }
        return batch;
    }

    internal static void BeginCurrentParserAttempt(Document document)
    {
        if (
            document.ReportedStatementsParseAttemptVersion
            == Document.ReportedStatementsParserVersion
        )
        {
            return;
        }
        document.ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion;
        document.ReportedStatementsParseAttempts = 0;
    }

    internal static void CompleteCurrentParserAttempt(Document document)
    {
        document.ReportedStatementsParseVersion = Document.ReportedStatementsParserVersion;
        document.ReportedStatementsParseAttemptVersion = Document.ReportedStatementsParserVersion;
        document.ReportedStatementsParseAttempts = 0;
    }

    public ReportedStatementsParseWorker(
        ILogger<ReportedStatementsParseWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<ReportedStatementsParseOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
    }

    // A changed classifier or newly readable cover leaves work a fresh cycle stamp does not cover.
    protected override async Task<DateTimeOffset?> ReadLastCycleCompletion(
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<ReportedStatementKindSweep>();
        if (await sweep.AnyDue(stoppingToken))
            return null;
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var statements =
            scope.ServiceProvider.GetRequiredService<ReportedFinancialStatementRepository>();
        var captured = documents
            .GetByReportedStatementsStatus(XbrlCaptureStatus.Captured)
            .AsNoTracking();
        if (await DueOwnership(statements.GetOwnership(captured)).AnyAsync(stoppingToken))
            return null;
        return await base.ReadLastCycleCompletion(stoppingToken);
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await ParseDueBundles(stoppingToken);
        await ClassifyDueStatements(stoppingToken);
    }

    private async Task ClassifyDueStatements(CancellationToken stoppingToken)
    {
        await using (var scope = ScopeFactory.CreateAsyncScope())
        {
            var sweep = scope.ServiceProvider.GetRequiredService<ReportedStatementKindSweep>();
            if (!await sweep.AnyDue(stoppingToken))
                return;
        }

        var (classified, changed) = (0, 0);
        Guid? last = Guid.Empty;
        while (last is { } after)
        {
            stoppingToken.ThrowIfCancellationRequested();
            await using var scope = ScopeFactory.CreateAsyncScope();
            using var permit = await WorkerCycleGate.AcquireIfConfigured(
                scope.ServiceProvider,
                stoppingToken
            );
            var sweep = scope.ServiceProvider.GetRequiredService<ReportedStatementKindSweep>();
            (last, var read, var moved) = await sweep.ClassifyNext(
                after,
                KindBatchSize,
                stoppingToken
            );
            classified += read;
            changed += moved;
        }
        Logger.LogInformation(
            "As-reported statement kinds: {Statements} statement(s) classified again, {Changed} changed kind.",
            classified,
            changed
        );
    }

    private async Task ParseDueBundles(CancellationToken stoppingToken)
    {
        var batchSize = Math.Max(1, _options.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            using var permit = await WorkerCycleGate.AcquireIfConfigured(
                scope.ServiceProvider,
                stoppingToken
            );
            var documentRepository = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
            var statementsRepository =
                scope.ServiceProvider.GetRequiredService<ReportedFinancialStatementRepository>();
            var captured = documentRepository
                .GetByReportedStatementsStatus(XbrlCaptureStatus.Captured)
                .AsNoTracking();
            var ownership = statementsRepository.GetOwnership(captured);
            var batch = await DueOwnership(ownership)
                .OrderByDescending(document => document.ReportingDate)
                .ThenBy(document => document.Id)
                .Take(batchSize)
                .ToListAsync(stoppingToken);
            batch.AddRange(
                await NextReplayBatch(
                    ownership
                        .Where(row => !row.RequiresProof)
                        .Select(row => row.Document)
                        .Where(NeedsCurrentParser),
                    batchSize - batch.Count,
                    stoppingToken
                )
            );
            if (batch.Count < batchSize)
            {
                var queued = batch.Select(document => document.Id).ToList();
                batch.AddRange(
                    await LabelledBeforeYearEndChange(
                            captured,
                            scope
                                .ServiceProvider.GetRequiredService<ReportedFinancialStatementRepository>()
                                .GetAll()
                        )
                        .Where(document => !queued.Contains(document.Id))
                        .OrderByDescending(document => document.ReportingDate)
                        .Take(batchSize - batch.Count)
                        .ToListAsync(stoppingToken)
                );
            }

            if (batch.Count == 0)
            {
                return;
            }

            var statements = 0;
            foreach (var document in batch)
            {
                stoppingToken.ThrowIfCancellationRequested();
                statements += await ParseOne(document.Id, stoppingToken);
            }

            Logger.LogInformation(
                "As-reported statements parse cycle: {Documents} document(s) processed, {Statements} statement(s) reconstructed.",
                batch.Count,
                statements
            );

            // A full batch keeps the cycle running while giving other jobs a turn at the gate.
            if (batch.Count < batchSize)
            {
                return;
            }
        }
    }

    internal static IQueryable<Document> DueOwnership(
        IQueryable<ReportedStatementOwnership> states
    ) =>
        states
            .Where(row =>
                row.RequiresProof
                && (
                    row.Key == null
                        ? row.Document.ReportedStatementsOwnershipKey
                            != ReportedStatementOwnership.AwaitingCover
                        : row.Document.ReportedStatementsOwnershipKey != row.Key
                            || (
                                (
                                    row.Document.ReportedStatementsParseVersion
                                        < Document.ReportedStatementsParserVersion
                                    || row.Document.ReportedStatementsParseAttempts > 0
                                    || row.HasLegacyRows
                                )
                                && (
                                    row.Document.ReportedStatementsParseAttemptVersion
                                        < Document.ReportedStatementsParserVersion
                                    || row.Document.ReportedStatementsParseAttempts
                                        < Document.MaxReportedStatementsParseAttempts
                                )
                            )
                )
            )
            .Select(row => row.Document);

    private async Task<int> ParseOne(Guid documentId, CancellationToken token)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var parser = scope.ServiceProvider.GetRequiredService<ReportedStatementsParseService>();
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        string ownershipKey = null;

        try
        {
            return await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    documents.ClearChangeTracker();
                    var document = await documents
                        .GetAll()
                        .SingleOrDefaultAsync(row => row.Id == documentId, token);
                    if (
                        document == null
                        || document.ReportedStatementsStatus != XbrlCaptureStatus.Captured
                    )
                        return 0;

                    // The replacement and its ownership checkpoint must become visible in the same commit.
                    await using var transaction = await documents.CreateTransaction(
                        IsolationLevel.ReadCommitted,
                        token
                    );
                    if (
                        documents.SupportsSecAccessionLock
                        && !string.IsNullOrEmpty(document.AccessionNumber)
                    )
                        await documents.LockSecAccession(document.AccessionNumber, token);

                    BeginCurrentParserAttempt(document);
                    int count;
                    try
                    {
                        count = await parser.Parse(document, token);
                    }
                    finally
                    {
                        ownershipKey = document.ReportedStatementsOwnershipKey;
                    }
                    CompleteCurrentParserAttempt(document);
                    await db.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                    return count;
                });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            documents.ClearChangeTracker();
            var document = await documents
                .GetAll()
                .SingleOrDefaultAsync(row => row.Id == documentId, token);
            if (document == null || document.ReportedStatementsStatus != XbrlCaptureStatus.Captured)
                return 0;

            BeginCurrentParserAttempt(document);
            if (ownershipKey == null)
            {
                var statements =
                    scope.ServiceProvider.GetRequiredService<ReportedFinancialStatementRepository>();
                var state = await statements.GetOwnership(document).SingleAsync(token);
                if (state.RequiresProof)
                    ownershipKey = state.Key ?? ReportedStatementOwnership.AwaitingCover;
            }
            if (ownershipKey != document.ReportedStatementsOwnershipKey)
            {
                document.ReportedStatementsOwnershipKey = ownershipKey;
                document.ReportedStatementsParseAttempts = 0;
            }

            var missing = ex is FileNotFoundException or DirectoryNotFoundException;
            if (missing)
                parser.RecordMissingInput(document);
            else
                document.ReportedStatementsParseAttempts++;

            await db.SaveChangesAsync(token);
            Logger.LogWarning(
                ex,
                "As-reported statements parse failed for document {DocumentId} ({Accession}), attempt {Attempt}.",
                document.Id,
                document.AccessionNumber,
                document.ReportedStatementsParseAttempts
            );
            if (!missing)
                await ErrorReporter.Report(
                    ErrorSource,
                    "ReportedStatementsParse.Parse",
                    ex,
                    $"documentId: {document.Id}, accession: {document.AccessionNumber}"
                );
            return 0;
        }
    }
}
