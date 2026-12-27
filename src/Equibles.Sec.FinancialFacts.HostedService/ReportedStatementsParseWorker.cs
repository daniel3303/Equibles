using System.Linq.Expressions;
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

    protected override bool UsesCycleGate => true;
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

    // A changed classifier leaves statements to read again; a restart must not wait a full interval for them.
    protected override async Task<DateTimeOffset?> ReadLastCycleCompletion(
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<ReportedStatementKindSweep>();
        if (await sweep.AnyDue(stoppingToken))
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
            var documentRepository = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
            var parseService =
                scope.ServiceProvider.GetRequiredService<ReportedStatementsParseService>();

            // Captured bundles whose parse is below the current parser version.
            var captured = documentRepository.GetByReportedStatementsStatus(
                XbrlCaptureStatus.Captured
            );
            var batch = await NextReplayBatch(
                captured.Where(NeedsCurrentParser),
                batchSize,
                stoppingToken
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
                try
                {
                    BeginCurrentParserAttempt(document);
                    statements += await parseService.Parse(document, stoppingToken);
                    CompleteCurrentParserAttempt(document);
                }
                // Shutdown mid-batch is not a document failure: let it surface so the
                // base loop winds down quietly instead of burning one of the document's
                // attempts and landing a phantom row in Errors.
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                // The database row can outlive a lost filesystem blob after a storage restore or
                // manual volume repair. Retire that stale row and let the capture sweep fetch a
                // fresh bundle instead of spending the parse retry budget on the same missing path.
                catch (Exception ex)
                    when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    parseService.RequeueMissingBundle(document);
                    Logger.LogWarning(
                        ex,
                        "As-reported statements bundle is missing for document {DocumentId} ({Accession}); requeued for capture.",
                        document.Id,
                        document.AccessionNumber
                    );
                }
                // Per-document fault isolation: count the attempt and keep the cycle going.
                catch (Exception ex)
                {
                    document.ReportedStatementsParseAttempts++;
                    Logger.LogWarning(
                        ex,
                        "As-reported statements parse failed for document {DocumentId} ({Accession}); will retry.",
                        document.Id,
                        document.AccessionNumber
                    );
                    await ErrorReporter.Report(
                        ErrorSource,
                        "ReportedStatementsParse.Parse",
                        ex,
                        $"documentId: {document.Id}, accession: {document.AccessionNumber}"
                    );
                }
                await documentRepository.SaveChanges();
            }

            Logger.LogInformation(
                "As-reported statements parse cycle: {Documents} document(s) processed, {Statements} statement(s) reconstructed.",
                batch.Count,
                statements
            );

            // A partial batch means the queue is drained; a full one means more backlog — keep
            // draining within this cycle (local work, no shared budget to yield).
            if (batch.Count < batchSize)
            {
                return;
            }
        }
    }
}
