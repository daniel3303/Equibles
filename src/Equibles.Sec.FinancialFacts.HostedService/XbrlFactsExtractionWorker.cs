using Equibles.Core.Exceptions;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService;

/// <summary>
/// Sweeps documents with a captured raw XBRL envelope and extracts their
/// dimensional financial facts (see <see cref="XbrlFactExtractionService"/>).
/// Selection is version-stamped: a document qualifies while its
/// <c>XbrlFactsVersion</c> is below <see cref="XbrlFactExtractionService.TargetedReplayFloor"/>,
/// or below <see cref="XbrlFactExtractionService.CurrentVersion"/> for the targeted
/// replay in <see cref="SelectDueDocuments"/>. Per-document
/// failures bump <c>XbrlFactsAttempts</c> and are retried until the ceiling
/// (a persistently-failing backlog can burn several attempts within one
/// drain), so one unparseable envelope can't starve the queue. Purely local
/// work (stored envelopes, no EDGAR requests).
/// </summary>
public class XbrlFactsExtractionWorker : BaseScraperWorker
{
    // After this many failed cycles a document is no longer selected, mirroring
    // the capture backfill's ceiling.
    private readonly XbrlFactsExtractionOptions _options;

    // Scanned once per process: every report in it leaves the due query for good once this version has read it. Null
    // until a scan succeeds.
    private List<Guid> _perShareScaleReplay;
    private List<Guid> _jsonPerShareReplay;
    private List<Guid> _perShareCurrencyReplay;

    protected override string WorkerName => "XBRL facts extraction";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FinancialFactsScraper;

    // Let the live ingest/backfill land fresh captures first after a deploy;
    // this sweep has no external budget to compete for.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(5);

    protected override bool SkipStartupCycleWhenFresh => true;

    public XbrlFactsExtractionWorker(
        ILogger<XbrlFactsExtractionWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<XbrlFactsExtractionOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await ScanPerShareScaleReplay(stoppingToken);
        await DrainDocuments(stoppingToken);
        await JudgeDueBalanceSheets(stoppingToken);
        await ReplayCoverEvidence(stoppingToken);
        await ExtractArchivedReports(stoppingToken);
    }

    // A release of a new balance-sheet evaluator leaves issuers judged by the older one; a restart must not wait
    // a full interval to judge them again.
    protected override async Task<DateTimeOffset?> ReadLastCycleCompletion(
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var gate = scope.ServiceProvider.GetRequiredService<BalanceSheetRefusalGate>();
        if ((await gate.IssuersDue(1, [], stoppingToken)).Count > 0)
            return null;
        await ScanPerShareScaleReplay(stoppingToken);
        if (
            _perShareScaleReplay is { Count: > 0 }
            || _jsonPerShareReplay is { Count: > 0 }
            || _perShareCurrencyReplay is { Count: > 0 }
        )
            return null;
        return await base.ReadLastCycleCompletion(stoppingToken);
    }

    // A scan of every European report's stored figures: one that fails is tried again next cycle and never keeps this
    // one from reading the other due documents.
    private async Task ScanPerShareScaleReplay(CancellationToken stoppingToken)
    {
        if (_perShareScaleReplay != null)
            return;
        // What an earlier scan listed before it failed may be out of date by now. A stage this one does not complete must
        // read as unknown (HeldForTheCurrencyScan), not as that older answer.
        _jsonPerShareReplay = null;
        _perShareCurrencyReplay = null;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            using var permit = await WorkerCycleGate.AcquireIfConfigured(
                scope.ServiceProvider,
                stoppingToken
            );
            var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var live = scope
                .ServiceProvider.GetRequiredService<DocumentRepository>()
                .GetLiveDocuments();
            _jsonPerShareReplay = await PerShareScaleReplay
                .JsonLines(db, live)
                .Select(d => d.Id)
                .ToListAsync(stoppingToken);
            _perShareCurrencyReplay = await PerShareCurrencyReplay.Due(db, live, stoppingToken);
            _perShareScaleReplay = await PerShareScaleReplay.Due(db, live, stoppingToken);
            Logger.LogInformation(
                "Selected {Count} European reports for per-share replay at version {Version}.",
                _perShareScaleReplay
                    .Union(_jsonPerShareReplay)
                    .Union(_perShareCurrencyReplay)
                    .Count(),
                XbrlFactExtractionService.CurrentVersion
            );
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(
                ex,
                "Scan for European reports whose per-share figures contradict each other failed; will retry next cycle."
            );
            await ErrorReporter.Report(
                ErrorSource,
                "XbrlFactsExtraction.PerShareScaleReplay",
                ex,
                string.Empty
            );
        }
    }

    // Issuers with stored filing-XBRL balance sheets an older evaluator judged, or none did, are judged again
    // from what is stored: only those issuers, never a re-parse of their documents. An issuer Company Facts
    // returns nothing for reaches the evaluator only here and through its own new fills.
    private async Task JudgeDueBalanceSheets(CancellationToken stoppingToken)
    {
        var batchSize = Math.Max(1, _options.BatchSize);
        var failed = new List<Guid>();
        var judged = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            using var permit = await WorkerCycleGate.AcquireIfConfigured(
                scope.ServiceProvider,
                stoppingToken
            );
            var gate = scope.ServiceProvider.GetRequiredService<BalanceSheetRefusalGate>();
            var due = await gate.IssuersDue(batchSize, failed, stoppingToken);
            foreach (var issuerId in due)
            {
                try
                {
                    await using (await gate.Hold(issuerId, stoppingToken))
                        await gate.JudgeFills(issuerId, [], stoppingToken);
                    judged++;
                }
                catch (Exception ex)
                    when (ex is not OperationCanceledException
                        || !stoppingToken.IsCancellationRequested
                    )
                {
                    failed.Add(issuerId);
                    Logger.LogWarning(
                        ex,
                        "Balance-sheet judgement failed for issuer {IssuerId}; will retry next cycle.",
                        issuerId
                    );
                    await ErrorReporter.Report(
                        ErrorSource,
                        "XbrlFactsExtraction.JudgeBalanceSheets",
                        ex,
                        $"issuerId: {issuerId}"
                    );
                }
            }
            if (due.Count < batchSize)
                break;
        }
        if (judged > 0)
            Logger.LogInformation(
                "XBRL facts extraction cycle: balance sheets of {Issuers} issuer(s) judged again.",
                judged
            );
    }

    // Last, so new filings and fact replays never wait for it. It goes by the evidence itself, never by
    // XbrlFactsVersion, so it neither triggers nor hides another replay.
    private async Task ReplayCoverEvidence(CancellationToken stoppingToken)
    {
        if (_options.CoverEvidenceReplayPerCycle <= 0)
            return;
        try
        {
            using var permit = await AcquireCycleGate(stoppingToken);
            await new CoverEvidenceReplay(ScopeFactory, Logger, ErrorReporter, ErrorSource).Run(
                _options.CoverEvidenceReplayPerCycle,
                stoppingToken
            );
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Cover evidence replay stopped; will go on next cycle.");
            await ErrorReporter.Report(
                ErrorSource,
                "XbrlFactsExtraction.CoverEvidenceReplay",
                ex,
                string.Empty
            );
        }
    }

    private async Task ExtractArchivedReports(CancellationToken stoppingToken)
    {
        if (_options.ArchivedReportsPerCycle <= 0)
            return;
        try
        {
            using var permit = await AcquireCycleGate(stoppingToken);
            var liveDocumentWaits = await new ArchivedReportExtraction(
                ScopeFactory,
                Logger,
                ErrorReporter,
                ErrorSource
            ).Run(_options.ArchivedReportsPerCycle, stoppingToken);
            if (liveDocumentWaits)
                RequestImmediateContinuation();
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Archived report extraction stopped; will go on next cycle.");
            await ErrorReporter.Report(
                ErrorSource,
                "XbrlFactsExtraction.ArchivedReports",
                ex,
                string.Empty
            );
        }
    }

    private async Task DrainDocuments(CancellationToken stoppingToken)
    {
        var batchSize = Math.Max(1, _options.BatchSize);
        // Set once the queue is drained: only the European reports another file sent back while it was. A report that
        // failed keeps its other attempts for later cycles, and one comes round here a single time, so two files that
        // keep sending each other back never hold the cycle.
        var onlySentBack = false;
        var sentBackRead = new List<Guid>();
        // Left as they are until the next cycle, so one that cannot be read now never takes the place of one that can.
        var held = await HeldForTheCurrencyScan(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            using var permit = await WorkerCycleGate.AcquireIfConfigured(
                scope.ServiceProvider,
                stoppingToken
            );
            var documentRepository = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
            var extractionService =
                scope.ServiceProvider.GetRequiredService<XbrlFactExtractionService>();

            // Newest filings first so fresh quarters get their dimensional
            // rows soonest while the historical drain catches up behind them.
            var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var checkpoints = db.Set<FinancialFactsSyncStatus>();
            var registrations = db.Set<IssuerSecurityRegistration>();
            // A cached id is only a hint. Recheck the live document, refusal and attempt
            // budget in the batch query, including after a replacement or a zero-fill success.
            var json = _jsonPerShareReplay is { Count: > 0 }
                ? PerShareScaleReplay
                    .JsonLines(
                        db,
                        documentRepository
                            .GetLiveDocuments()
                            .Where(d => _jsonPerShareReplay.Contains(d.Id))
                    )
                    .Select(d => d.Id)
                : null;
            var due = onlySentBack
                ? documentRepository
                    .GetLiveDocuments()
                    .Where(d =>
                        d.XbrlStatus == XbrlCaptureStatus.Captured
                        && (
                            d.DocumentType == DocumentType.EsefAnnualReport
                            || d.DocumentType == DocumentType.EsefReport
                        )
                        && d.XbrlFactsVersion == 0
                        && d.XbrlFactsAttempts == 0
                        && !sentBackRead.Contains(d.Id)
                    )
                : SelectDueDocuments(
                    documentRepository,
                    checkpoints,
                    registrations,
                    db.Set<FinancialFact>(),
                    _perShareScaleReplay,
                    json,
                    _perShareCurrencyReplay
                );
            if (held.Count > 0)
                due = due.Where(d => !held.Contains(d.Id));
            var batch = await due.OrderByDescending(d => d.ReportingDate)
                .Take(batchSize)
                .ToListAsync(stoppingToken);

            if (batch.Count == 0)
            {
                if (onlySentBack)
                    return;
                onlySentBack = true;
                continue;
            }
            var entitlements = await ReadEntitlements(db, batch, stoppingToken);
            // A scan's list is only a lead. Without the stored rows behind it, a report has to be due on other grounds.
            if (DropOutdatedLeads(entitlements))
                continue;
            if (onlySentBack)
                sentBackRead.AddRange(batch.Select(d => d.Id));

            var stockIds = batch.Select(d => d.EquityIssuerId).Distinct().ToArray();
            var fingerprints = await checkpoints
                .Where(s => stockIds.Contains(s.EquityIssuerId))
                .ToDictionaryAsync(
                    s => s.EquityIssuerId,
                    s => s.CalendarEvidenceFingerprint,
                    stoppingToken
                );

            var extracted = 0;
            foreach (var document in batch)
            {
                stoppingToken.ThrowIfCancellationRequested();
                fingerprints.TryGetValue(document.EquityIssuerId, out var fingerprint);
                if (
                    !XbrlFactExtractionService.BeginAttempt(
                        document,
                        fingerprint,
                        entitlements.Of(document.Id)
                    ) || !await ExtractionAttempt.TryClaim(db, document, stoppingToken)
                )
                {
                    held.Add(document.Id);
                    continue;
                }
                try
                {
                    extracted += await extractionService.Extract(document, stoppingToken);
                    // A clean parse with zero dimensional facts is terminal too —
                    // the envelope simply carries none worth re-reading.
                    document.XbrlFactsVersion = XbrlFactExtractionService.CurrentVersion;
                }
                catch (DbUpdateConcurrencyException) when (document.DocumentType?.IsEsef() == true)
                {
                    await ExtractionAttempt.Release(db, document);
                    continue;
                }
                catch (FiscalCalendarEvidencePendingException ex)
                {
                    // Retrying unchanged evidence cannot resolve a calendar. The checkpoint
                    // fingerprint re-arms this document when the importer finds new evidence.
                    document.XbrlFactsAttempts = Document.MaxXbrlFactsAttempts;
                    extracted += ex.PersistedCount;
                    Logger.LogWarning(
                        "Historical calendar evidence is pending for {Count} facts in {DocumentId}; resolved facts were saved",
                        ex.DeferredCount,
                        document.Id
                    );
                }
                // Shutdown mid-batch is not a document failure: let it surface
                // so the base loop winds down quietly instead of burning one of
                // the document's attempts and landing a phantom row in Errors.
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    await ExtractionAttempt.Release(db, document);
                    throw;
                }
                // Per-document fault isolation: count the attempt and keep the
                // cycle going for the rest of the batch.
                catch (Exception ex) when (ExceptionChain.ContainsOutOfMemory(ex))
                {
                    // The pre-claim already recorded +1. FailAttempt would count it again, and
                    // continuing the batch would spend attempts on documents that never ran.
                    Logger.LogError(
                        ex,
                        "Out of memory extracting dimensional facts for document {DocumentId} ({Accession}).",
                        document.Id,
                        document.AccessionNumber
                    );
                    throw;
                }
                catch (Exception ex)
                {
                    // A refusal is reported once: the report is not read again until the parser changes.
                    var refused = XbrlFactExtractionService.FailAttempt(document, ex);
                    Logger.LogWarning(
                        ex,
                        "Dimensional-fact extraction failed for document {DocumentId} ({Accession}); {Outcome}.",
                        document.Id,
                        document.AccessionNumber,
                        refused ? "refused until the parser changes" : "will retry"
                    );
                    await ErrorReporter.Report(
                        ErrorSource,
                        "XbrlFactsExtraction.Extract",
                        ex,
                        $"documentId: {document.Id}, accession: {document.AccessionNumber}"
                    );
                }
                // The extraction service confines all fact/dimension writes to its
                // own scoped contexts, so the version/attempt stamps are all there
                // is to save here. Keep it that way.
                if (!await ExtractionAttempt.TrySave(db, document, stoppingToken))
                    Logger.LogInformation(
                        "Document {DocumentId} changed while it was read; what is stored now stays.",
                        document.Id
                    );
            }

            Logger.LogInformation(
                "XBRL facts extraction cycle: {Documents} document(s) processed, {Facts} dimensional fact(s) persisted.",
                batch.Count,
                extracted
            );

            // A partial batch means the queue is drained; a full one means
            // there is more backlog — keep draining within this cycle.
            if (batch.Count < batchSize)
                onlySentBack = true;
        }
    }

    // What the replays owe the documents of a batch with attempts spent. Asks nothing when none of them could be owed any.
    private async Task<AttemptEntitlements> ReadEntitlements(
        EquiblesFinancialDbContext db,
        List<Document> batch,
        CancellationToken stoppingToken
    )
    {
        var answers = batch.ToDictionary(d => d.Id, _ => AttemptEntitlement.NotDue);
        var known = new AttemptEntitlements(answers, [], [], []);
        var spent = batch
            .Where(XbrlFactExtractionService.MayBeOwedAttempts)
            .Select(d => d.Id)
            .ToList();
        if (spent.Count == 0)
            return known;
        var found = await FindEntitlements(
            db,
            spent,
            currencyScanned: _perShareCurrencyReplay != null,
            stoppingToken
        );
        foreach (var id in spent)
            answers[id] = found?.Of(id) ?? AttemptEntitlement.Unknown;
        return (found ?? known) with { Answers = answers };
    }

    // Null when the lookup failed, which leaves every document it asked for unknown.
    private async Task<AttemptEntitlements> FindEntitlements(
        EquiblesFinancialDbContext db,
        List<Guid> documentIds,
        bool currencyScanned,
        CancellationToken stoppingToken
    )
    {
        try
        {
            return await AttemptEntitlementReader.Find(
                db,
                documentIds,
                currencyScanned,
                stoppingToken
            );
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(
                ex,
                "Could not look up what the replays owe {Count} document(s); they wait for the next cycle.",
                documentIds.Count
            );
            await ErrorReporter.Report(
                ErrorSource,
                "XbrlFactsExtraction.AttemptEntitlement",
                ex,
                string.Empty
            );
            return null;
        }
    }

    private bool DropOutdatedLeads(AttemptEntitlements entitlements)
    {
        var dropped = 0;
        foreach (var id in entitlements.ComparedReports)
        {
            if (!entitlements.ScaleLeads.Contains(id) && _perShareScaleReplay?.Remove(id) == true)
                dropped++;
            if (
                !entitlements.CurrencyLeads.Contains(id)
                && _perShareCurrencyReplay?.Remove(id) == true
            )
                dropped++;
        }
        return dropped > 0;
    }

    // A report with some tries spent may be owed new ones by the currency replay. Read without knowing, it could spend
    // its last one, and the stamp of that read would then hide what the replay owed it for good. So it waits, unchanged,
    // for a scan that succeeds, unless another replay owes it new ones anyway.
    private async Task<List<Guid>> HeldForTheCurrencyScan(CancellationToken stoppingToken)
    {
        // Null means the scan failed, not that it found nothing.
        if (_perShareCurrencyReplay != null)
            return [];
        await using var scope = ScopeFactory.CreateAsyncScope();
        using var permit = await WorkerCycleGate.AcquireIfConfigured(
            scope.ServiceProvider,
            stoppingToken
        );
        var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var waiting = await WithUnknownAllowance(
                scope.ServiceProvider.GetRequiredService<DocumentRepository>().GetLiveDocuments(),
                db.Set<FinancialFactsSyncStatus>()
            )
            .Select(d => d.Id)
            .ToListAsync(stoppingToken);
        if (waiting.Count == 0)
            return [];
        var found = await FindEntitlements(db, waiting, currencyScanned: false, stoppingToken);
        return waiting.Where(id => found?.Of(id) != AttemptEntitlement.Due).ToList();
    }

    // The partly spent European reports the currency replay may reach. One with a changed calendar (compared as
    // BeginAttempt does) gets new tries whatever that replay owes it.
    internal static IQueryable<Document> WithUnknownAllowance(
        IQueryable<Document> documents,
        IQueryable<FinancialFactsSyncStatus> checkpoints
    ) =>
        documents.Where(d =>
            d.XbrlStatus == XbrlCaptureStatus.Captured
            && (
                d.DocumentType == DocumentType.EsefAnnualReport
                || d.DocumentType == DocumentType.EsefReport
            )
            && d.XbrlFactsAttempts > 0
            && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
            && d.XbrlFactsVersion < XbrlFactExtractionService.PerShareCurrencyVersion
            && d.XbrlFactsAttemptVersion < XbrlFactExtractionService.PerShareCurrencyVersion
            && !checkpoints.Any(s =>
                s.EquityIssuerId == d.EquityIssuerId
                && s.CalendarEvidenceFingerprint != null
                && s.CalendarEvidenceFingerprint != d.XbrlCalendarEvidenceFingerprint
            )
        );

    // Below TargetedReplayFloor everything reruns. Between the floor and CurrentVersion two kinds
    // rerun: 10-Q/10-K filings filed since TargetedReplayFiledSince or newer than their issuer's
    // Company Facts watermark (the documents a Company Facts gap can still affect), and standalone
    // instances. A whole-corpus re-drain would re-parse every captured filing for nothing. Every
    // captured periodic financial report below PrecisionReplayVersion reruns too, once.
    // An arm that only asks for attempts left gives none. One that gives new ones also compares the version of the last
    // attempt, which is how AttemptEntitlementReader tells them apart: write both tests as the other arms do.
    internal static IQueryable<Document> SelectDueDocuments(
        DocumentRepository documents,
        IQueryable<FinancialFactsSyncStatus> checkpoints,
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<FinancialFact> facts,
        IReadOnlyCollection<Guid> perShareScaleReplay = null,
        IQueryable<Guid> jsonPerShareReplay = null,
        IReadOnlyCollection<Guid> perShareCurrencyReplay = null
    )
    {
        var live = documents.GetLiveDocuments();
        return SelectDueDocuments(
            live.Where(d => d.XbrlStatus == XbrlCaptureStatus.Captured),
            checkpoints,
            registrations,
            facts,
            perShareScaleReplay,
            jsonPerShareReplay,
            perShareCurrencyReplay,
            live
        );
    }

    // liveCopies is every live document, captured or not: the Company Facts import (CompanyFactsOwnership) waits for the
    // cover of a filing another issuer stores in any state. Left out, documents has to hold them all.
    internal static IQueryable<Document> SelectDueDocuments(
        IQueryable<Document> documents,
        IQueryable<FinancialFactsSyncStatus> checkpoints,
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<FinancialFact> facts,
        IReadOnlyCollection<Guid> perShareScaleReplay = null,
        IQueryable<Guid> jsonPerShareReplay = null,
        IReadOnlyCollection<Guid> perShareCurrencyReplay = null,
        IQueryable<Document> liveCopies = null
    )
    {
        var copies = liveCopies ?? documents;
        var perShareScale = perShareScaleReplay?.ToList() ?? [];
        var perShareCurrency = perShareCurrencyReplay?.ToList() ?? [];
        var checkJson = jsonPerShareReplay != null;
        var filedSince = XbrlFactExtractionService.TargetedReplayFiledSince;
        var coverNameFiledSince = XbrlFactExtractionService.CoverNameReplayFiledSince;
        var coverCounts = XbrlFactExtractionService.ConsolidatedCoverCounts(facts);
        return documents.Where(d =>
            (
                d.XbrlFactsVersion < XbrlFactExtractionService.TargetedReplayFloor
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
            )
            || (
                d.XbrlType == XbrlType.StandaloneXbrl
                && d.XbrlFactsVersion < XbrlFactExtractionService.PeriodicReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
            )
            || (
                d.XbrlType == XbrlType.JsonXbrl
                && d.XbrlFactsVersion < XbrlFactExtractionService.JsonReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
            )
            || (
                (d.XbrlType == null || d.XbrlType == XbrlType.InlineIxbrl)
                && d.XbrlFactsVersion < XbrlFactExtractionService.CoverNameReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                && (d.DocumentType == DocumentType.EightK || d.DocumentType == DocumentType.EightKa)
                && d.ReportingDate >= coverNameFiledSince
            )
            // A co-registrant copy of a combined filing re-reads its cover rows' attribution. Both accessions are
            // stated present so the provider compares them directly: its null-safe comparison cannot reach the
            // other copy through the accession index, and this test runs once per filing the scan passes.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.CoRegistrantReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                && d.AccessionNumber != null
                && documents.Any(other =>
                    other.AccessionNumber != null
                    && other.AccessionNumber == d.AccessionNumber
                    && other.EquityIssuerId != d.EquityIssuerId
                )
            )
            // A periodic report several issuers store re-reads once so each keeps only its own figures, also where an
            // earlier version gave up on it.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.RegistrantReplayVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.RegistrantReplayVersion
                )
                && d.AccessionNumber != null
                // XbrlFactExtractionService.DomesticPeriodicForms, spelled out for EF.
                && (
                    d.DocumentType == DocumentType.TenQ
                    || d.DocumentType == DocumentType.TenQa
                    || d.DocumentType == DocumentType.TenK
                    || d.DocumentType == DocumentType.TenKa
                )
                && copies.Any(other =>
                    other.AccessionNumber != null
                    && other.AccessionNumber == d.AccessionNumber
                    && other.EquityIssuerId != d.EquityIssuerId
                )
            )
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.PeriodicReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                // XbrlFactExtractionService.DomesticPeriodicForms, spelled out for EF.
                && (
                    d.DocumentType == DocumentType.TenQ
                    || d.DocumentType == DocumentType.TenQa
                    || d.DocumentType == DocumentType.TenK
                    || d.DocumentType == DocumentType.TenKa
                )
                && (
                    d.ReportingDate >= filedSince
                    || !checkpoints.Any(s =>
                        s.EquityIssuerId == d.EquityIssuerId
                        && s.LastFiledDateSeen >= d.ReportingDate
                    )
                )
            )
            // Every captured periodic financial report re-reads once so its stored facts take the
            // reported precision and the facts it states at several precisions are filled; Form
            // 8-K / 8-K/A stays out. One an earlier version gave up on is read too, once: this version
            // stamps its own attempt, which an older container beside it leaves alone.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.PrecisionReplayVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.PrecisionReplayVersion
                )
                && (
                    d.DocumentType == DocumentType.TenK
                    || d.DocumentType == DocumentType.TenKa
                    || d.DocumentType == DocumentType.TenQ
                    || d.DocumentType == DocumentType.TenQa
                    || d.DocumentType == DocumentType.TwentyF
                    || d.DocumentType == DocumentType.TwentyFa
                    || d.DocumentType == DocumentType.FortyF
                    || d.DocumentType == DocumentType.FortyFa
                    || d.DocumentType == DocumentType.SixK
                    || d.DocumentType == DocumentType.SixKa
                    || d.DocumentType == DocumentType.EsefAnnualReport
                    || d.DocumentType == DocumentType.EsefReport
                )
            )
            // The filing behind a stored 12(b) row naming a right re-reads once, whatever its form or age: the row
            // may be the right's own line or the line of the share it is attached to, and only the cover tells.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.RightTitleReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                && d.AccessionNumber != null
                && registrations.Any(r =>
                    r.AccessionNumber != null
                    && r.AccessionNumber == d.AccessionNumber
                    && r.EquityIssuerId == d.EquityIssuerId
                    && r.Title.ToLower().Contains("right")
                )
            )
            // The filing behind a stored 12(b) row whose title stops at a split boundary, stands as bare
            // "Depositary Shares", or leaves an unclosed parenthesis re-reads once to recover the full title.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.SplitTitleReplayVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                && d.AccessionNumber != null
                && registrations.Any(r =>
                    r.AccessionNumber != null
                    && r.AccessionNumber == d.AccessionNumber
                    && r.EquityIssuerId == d.EquityIssuerId
                    && (
                        r.Title.EndsWith(" of")
                        || r.Title.EndsWith(" Of")
                        || r.Title.EndsWith(" due")
                        || r.Title.EndsWith(" Due")
                        || r.Title.EndsWith(",")
                        || r.Title.EndsWith(" per")
                        || r.Title.EndsWith(" per sha")
                        || r.Title.EndsWith(" Rate")
                        || r.Title.EndsWith(" rate")
                        || r.Title.ToLower() == "depositary shares"
                        || r.Title.ToLower() == "depositary share"
                        || (r.Title.Contains("(") && !r.Title.Contains(")"))
                    )
                )
            )
            // The filing behind a stored 12(b) row titled just "Common" re-reads once: the word is a share only
            // when nothing follows it, and an earlier version may have stored the start of a longer title.
            || (
                d.XbrlFactsVersion < BareCommonTitle.ReadInFullVersion
                && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                && d.AccessionNumber != null
                && registrations.Any(r =>
                    r.AccessionNumber != null
                    && r.AccessionNumber == d.AccessionNumber
                    && r.EquityIssuerId == d.EquityIssuerId
                    && r.Title.Trim().ToLower() == "common"
                )
            )
            // A recent 10-Q/10-K with no consolidated cover count re-reads once, one an earlier version gave up on
            // included. A usable count is dated inside its filing window, and stating that window lets the provider
            // reach it through the issuer, concept and period index instead of reading every count of the issuer.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.CoverCountReplayVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.CoverCountReplayVersion
                )
                && d.ReportingDate >= filedSince
                // XbrlFactExtractionService.DomesticPeriodicForms, spelled out for EF.
                && (
                    d.DocumentType == DocumentType.TenQ
                    || d.DocumentType == DocumentType.TenQa
                    || d.DocumentType == DocumentType.TenK
                    || d.DocumentType == DocumentType.TenKa
                )
                && !coverCounts.Any(f =>
                    d.ReportingForDate > DateOnly.MinValue
                    && f.EquityIssuerId == d.EquityIssuerId
                    && f.PeriodEnd >= d.ReportingForDate
                    && f.PeriodEnd <= d.ReportingDate
                    && f.AccessionNumber == d.AccessionNumber
                )
            )
            // Every European inline report, once. They take their turn by date like everything else, so a new filing waits
            // for one batch at most.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.PerShareScaleReplayVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion
                        < XbrlFactExtractionService.PerShareScaleReplayVersion
                )
                && (d.XbrlType == null || d.XbrlType == XbrlType.InlineIxbrl)
                && (
                    d.DocumentType == DocumentType.EsefAnnualReport
                    || d.DocumentType == DocumentType.EsefReport
                )
            )
            // A European inline report an earlier version of the refusal rules left without tries, once: a refusal
            // spends them all at the first reading. One whose reading only failed since stays due for its other tries.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.EsefRefusalReplayVersion
                && (
                    d.XbrlFactsAttempts >= Document.MaxXbrlFactsAttempts
                        && d.XbrlFactsAttemptVersion
                            < XbrlFactExtractionService.EsefRefusalReplayVersion
                    || d.XbrlFactsAttempts > 0
                        && d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                        && d.XbrlFactsAttemptVersion
                            >= XbrlFactExtractionService.EsefRefusalReplayVersion
                )
                && (d.XbrlType == null || d.XbrlType == XbrlType.InlineIxbrl)
                && (
                    d.DocumentType == DocumentType.EsefAnnualReport
                    || d.DocumentType == DocumentType.EsefReport
                )
            )
            // The European reports whose per-share figures another report of the company contradicts, once each: the list
            // already leaves out what its own version read.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.MinorUnitReplayVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.MinorUnitReplayVersion
                )
                && (
                    d.XbrlFactsVersion < XbrlFactExtractionService.FirstMinorUnitReplayVersion
                    || d.XbrlType == XbrlType.InlineIxbrl
                )
                && perShareScale.Contains(d.Id)
            )
            || (checkJson && jsonPerShareReplay.Contains(d.Id))
            // The European reports whose stored rows leave the currency of a per-share figure in doubt, once each.
            || (
                d.XbrlFactsVersion < XbrlFactExtractionService.PerShareCurrencyVersion
                && (
                    d.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || d.XbrlFactsAttemptVersion < XbrlFactExtractionService.PerShareCurrencyVersion
                )
                && perShareCurrency.Contains(d.Id)
            )
            || checkpoints.Any(s =>
                s.EquityIssuerId == d.EquityIssuerId
                && s.CalendarEvidenceFingerprint != null
                && s.CalendarEvidenceFingerprint != d.XbrlCalendarEvidenceFingerprint
            )
        );
    }
}
