using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Core.Exceptions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

namespace Equibles.Sec.HostedService;

public class DocumentScraper : IDocumentScraper
{
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly ICompanySyncService _companySyncService;
    private readonly IFilingDiscoveryService _filingDiscoveryService;
    private readonly IEnumerable<IFilingProcessor> _filingProcessors;
    private readonly DocumentScraperOptions _options;
    private readonly WorkerOptions _workerOptions;
    private readonly ILogger<DocumentScraper> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly ResiliencePipeline _retryPipeline;
    private readonly TimeProvider _clock;

    // A host stop cancels the SEC calls in flight; a scrape it cuts is neither a sync nor an
    // error, so each catch-all lets that cancellation through instead of stamping the company.
    private readonly CancellationToken _hostStopping;

    // Null in a host that runs no archive work.
    private readonly ISecArchiveWorkSignal _archiveSignal;

    // Annual foreign-filer forms tried (in order) when SEC metadata and 10-Ks are both
    // absent. 20-F first, then 40-F — Canadian cross-listed companies file 40-F instead.
    private static readonly DocumentType[] ForeignFilerAnnualForms =
    [
        DocumentType.TwentyF,
        DocumentType.FortyF,
    ];

    // When the company directory was last synced from SEC. Static because the
    // scraper is resolved per cycle and event-driven cycles run every few
    // seconds — an unthrottled sync would re-fetch company_tickers each time.
    private static DateTime _lastCompanySyncAtUtc;

    // Set only during a cycle; ScrapeDocuments runs one cycle at a time on a scoped instance.
    private CancellationToken _cycleCancellationToken;

    // Event-driven cycles only; legacy full sweeps have no feed to poll.
    private FreshFilingPreemption _preemption;

    // Deeper than the latest-filings feed walk reaches across a weekend, so a fresh pass reads every
    // filing the feed could have flagged.
    internal const int FreshFilingWindowDays = 7;

    // Set only during a fresh pass; fresh passes never nest, so one pair of fields serves them.
    private DateOnly? _freshFilingsFrom;
    private bool _olderFilingsLeft;

    // Set only during a departed filer's history pass; a fresh pass it yields to clears it.
    private DepartedFilerPass _departedPass;

    // When departed filer passes last ran. Static for the same reason as the directory sync stamp.
    private static DateTime _lastDepartedFilerPassesAtUtc;

    // Which of 100 turns the next departed filer pass takes; see TakesFirstPassTurn. A process starts on
    // a random one, so a worker that restarts every few passes still gives each kind its share.
    private static int _departedPassTurn = Random.Shared.Next(100);

    // When a departed filer's pass last failed in this process. A failed filer stays due, so it waits
    // behind the others of its kind instead of taking their turns on every cycle.
    private static readonly ConcurrentDictionary<Guid, DateTime> FailedDepartedPasses = new();

    public DocumentScraper(
        IServiceScopeFactory serviceScopeFactory,
        ICompanySyncService companySyncService,
        IFilingDiscoveryService filingDiscoveryService,
        IEnumerable<IFilingProcessor> filingProcessors,
        IOptions<DocumentScraperOptions> options,
        IOptions<WorkerOptions> workerOptions,
        ILogger<DocumentScraper> logger,
        ErrorReporter errorReporter,
        IHostApplicationLifetime hostLifetime = null,
        ISecArchiveWorkSignal archiveSignal = null,
        TimeProvider clock = null
    )
    {
        _serviceScopeFactory = serviceScopeFactory;
        _companySyncService = companySyncService;
        _filingDiscoveryService = filingDiscoveryService;
        _filingProcessors = filingProcessors;
        _options = options.Value;
        _workerOptions = workerOptions.Value;
        _logger = logger;
        _errorReporter = errorReporter;
        _hostStopping = hostLifetime?.ApplicationStopping ?? CancellationToken.None;
        _archiveSignal = archiveSignal;
        _clock = clock ?? TimeProvider.System;
        _retryPipeline = BuildRetryPipeline();
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    private bool IsStopping(CancellationToken cancellationToken = default) =>
        cancellationToken.IsCancellationRequested
        || _cycleCancellationToken.IsCancellationRequested
        || WorkerLane.StoppingToken.IsCancellationRequested
        || _hostStopping.IsCancellationRequested;

    public async Task<ScrapingResult> ScrapeDocuments(CancellationToken cancellationToken = default)
    {
        var result = new ScrapingResult();
        var startTime = UtcNow;
        _cycleCancellationToken = cancellationToken;

        try
        {
            _logger.LogInformation("Starting document scraping process...");

            if (ShouldSyncCompanies())
                await SyncCompanies(result, cancellationToken);

            var companiesUntracked = await GetAllCompaniesWithNoTracking();

            if (_options.UseEventDrivenDiscovery)
            {
                _archiveSignal?.BeginDiscovery();
                var (discovered, reconciliation) = await SelectEventDrivenTargets(
                    companiesUntracked,
                    cancellationToken
                );
                _preemption = new FreshFilingPreemption(
                    () =>
                        _filingDiscoveryService.DiscoverCompaniesFromRecentFeed(
                            companiesUntracked,
                            cancellationToken
                        ),
                    company => ProcessTarget(company, stampSyncState: true, result),
                    company => ProcessFreshTarget(company, result),
                    cancellationToken,
                    _archiveSignal
                );
                await ProcessPreemptingReconciliation(
                    discovered,
                    reconciliation,
                    _preemption,
                    cancellationToken
                );
                if (DepartedFilerPassesDue())
                    await RunDepartedFilerPasses(result, cancellationToken);
            }
            else
            {
                _logger.LogInformation(
                    "Found {CompanyCount} companies to process for documents",
                    companiesUntracked.Count
                );
                foreach (var company in companiesUntracked)
                {
                    if (IsStopping(cancellationToken))
                        break;
                    await ProcessTarget(company, stampSyncState: false, result);
                }
            }

            if (result.DeferredFilings.Count > 0)
                await RetryDeferredFilings(result, cancellationToken);

            result.Duration = UtcNow - startTime;

            _logger.LogInformation(
                "Document scraping completed. Processed: {CompaniesProcessed}, Found: {DocumentsFound}, Added: {DocumentsAdded}, Skipped: {DocumentsSkipped}, Errors: {Errors}",
                result.CompaniesProcessed,
                result.DocumentsFound,
                result.DocumentsAdded,
                result.DocumentsSkipped,
                result.Errors
            );
        }
        catch (OperationCanceledException) when (IsStopping(cancellationToken))
        {
            _archiveSignal?.BeginDiscovery();
            throw;
        }
        catch (Exception ex) when (ExceptionChain.ContainsOutOfMemory(ex))
        {
            // Archive work stays closed through the worker backoff; the next complete cycle opens it.
            _archiveSignal?.BeginDiscovery();
            throw;
        }
        catch (Exception ex)
        {
            // Nothing archived may run on a cycle that failed; the next complete one opens it again.
            _archiveSignal?.BeginDiscovery();
            _logger.LogError(ex, "Error during document scraping process");
            RecordError(result, "General error", ex);
            await ReportError("ScrapeDocuments", ex);
        }
        finally
        {
            _cycleCancellationToken = CancellationToken.None;
        }

        return result;
    }

    // Event-driven cycles run every few seconds and ingest filings against the directory already
    // stored, so a failed sync is reported and retried after a short wait: rethrowing it dropped
    // every cycle's filings, and left the throttle unset so each cycle fetched the directory again.
    // A cancelled scrape is not a failed sync: it propagates to the scrape's own stop handling.
    private async Task SyncCompanies(ScrapingResult result, CancellationToken cancellationToken)
    {
        try
        {
            await _companySyncService.SyncCompaniesFromSecApi(cancellationToken);
            _lastCompanySyncAtUtc = UtcNow;
        }
        catch (Exception ex)
            when (_options.UseEventDrivenDiscovery && !IsStopping(cancellationToken))
        {
            _logger.LogError(ex, "Company directory sync failed; filings use the stored directory");
            RecordError(result, "Company directory sync", ex);
            await ReportError("SyncCompanies", ex);
            var interval = TimeSpan.FromMinutes(_options.CompanySyncIntervalMinutes);
            var retryIn = interval < CompanySyncRetryDelay ? interval : CompanySyncRetryDelay;
            _lastCompanySyncAtUtc = UtcNow - interval + retryIn;
        }
    }

    private static readonly TimeSpan CompanySyncRetryDelay = TimeSpan.FromMinutes(5);

    // Test seam: the throttle stamp is static (it must outlive the per-cycle
    // scraper), so suites reset it to stay order-independent.
    internal static void ResetCompanySyncThrottleForTests() => _lastCompanySyncAtUtc = default;

    internal static void ResetDepartedFilerThrottleForTests() =>
        _lastDepartedFilerPassesAtUtc = default;

    internal static void ResetDepartedFilerTurnsForTests()
    {
        _departedPassTurn = 0;
        FailedDepartedPasses.Clear();
    }

    private static void MarkDepartedFilerPassesRun(DateTime at) =>
        _lastDepartedFilerPassesAtUtc = at;

    private static void AdvanceDepartedPassTurn() =>
        _departedPassTurn = (_departedPassTurn + 1) % 100;

    // Legacy mode syncs every cycle (one multi-hour full sweep per cycle keeps
    // that cheap); event-driven mode throttles to the configured interval.
    private bool ShouldSyncCompanies() =>
        !_options.UseEventDrivenDiscovery
        || UtcNow - _lastCompanySyncAtUtc
            >= TimeSpan.FromMinutes(_options.CompanySyncIntervalMinutes);

    /// <summary>
    /// The cycle's work list under event-driven discovery: companies flagged by
    /// the real-time feeds, plus the reconciliation batch — never-synced
    /// companies (fresh onboarding, full historical backfill) and companies
    /// whose last enumeration went stale. Discovery targets come first, and the
    /// cycle re-polls discovery before each reconciliation company.
    /// </summary>
    private async Task<(
        List<EquityIssuer> Discovered,
        List<EquityIssuer> Reconciliation
    )> SelectEventDrivenTargets(List<EquityIssuer> companies, CancellationToken cancellationToken)
    {
        var discovered = await _filingDiscoveryService.DiscoverCompaniesWithNewFilings(
            companies,
            cancellationToken
        );

        var reconciliation = await SelectReconciliationBatch(
            companies,
            discovered,
            cancellationToken
        );

        if (discovered.Count > 0 || reconciliation.Count > 0)
        {
            _logger.LogInformation(
                "Event-driven discovery: {Discovered} companies with new filings, {Reconciliation} due for reconciliation",
                discovered.Count,
                reconciliation.Count
            );
        }

        return (discovered, reconciliation);
    }

    /// <summary>
    /// Reads the discovered companies' recent filings first, then their older ones, then the reconciliation
    /// batch, with fresh filings preempting every full pass: a re-sweep can ingest years of filings, and a
    /// company already processed this cycle is not re-swept.
    /// </summary>
    internal static async Task ProcessPreemptingReconciliation(
        IEnumerable<EquityIssuer> discovered,
        IEnumerable<EquityIssuer> reconciliation,
        FreshFilingPreemption preemption,
        CancellationToken cancellationToken
    )
    {
        foreach (var company in discovered)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            await preemption.ProcessFresh(company);
        }
        if (cancellationToken.IsCancellationRequested)
            return;
        preemption.CompleteInitialFreshPass();
        foreach (var company in reconciliation)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            await preemption.RunFresh();
            await preemption.DrainFullPasses();
            if (!preemption.WasProcessed(company))
                await preemption.Process(company);
        }
        await preemption.DrainFullPasses();
    }

    private async Task ProcessTarget(
        EquityIssuer company,
        bool stampSyncState,
        ScrapingResult result
    )
    {
        using var claim = ClaimFromArchive(company);
        var startedAt = UtcNow;
        if (!await WithoutDepartedPass(() => ProcessCompanyDocumentsWithScope(company, result)))
            return;

        if (stampSyncState)
            await StampFilingSyncState(company, startedAt);

        result.CompaniesProcessed++;
    }

    private IDisposable ClaimFromArchive(EquityIssuer company) =>
        _archiveSignal?.ClaimIssuer([company.Cik, .. company.SecondaryCiks ?? []]);

    // A pass that left older filings unread is no sync: stamping it would park that backlog behind the
    // whole reconciliation queue.
    private async Task<bool> ProcessFreshTarget(EquityIssuer company, ScrapingResult result)
    {
        var startedAt = UtcNow;
        _freshFilingsFrom = DateOnly.FromDateTime(startedAt).AddDays(-FreshFilingWindowDays);
        _olderFilingsLeft = false;
        bool found;
        try
        {
            // A followed company flagged during a departed filer's pass is read as itself.
            found = await WithoutDepartedPass(() =>
                ProcessCompanyDocumentsWithScope(company, result)
            );
        }
        finally
        {
            _freshFilingsFrom = null;
        }
        if (!found)
            return false;

        if (!_olderFilingsLeft)
            await StampFilingSyncState(company, startedAt);
        result.CompaniesProcessed++;
        return _olderFilingsLeft;
    }

    private async Task<List<EquityIssuer>> SelectReconciliationBatch(
        List<EquityIssuer> companies,
        List<EquityIssuer> alreadySelected,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var syncStateRepository =
            scope.ServiceProvider.GetRequiredService<CompanyFilingSyncStateRepository>();

        var lastSyncedByCompany = await syncStateRepository
            .GetAll()
            .AsNoTracking()
            .ToDictionaryAsync(s => s.EquityIssuerId, s => s.LastSyncedAt, cancellationToken);

        return SelectDueCompanies(
            companies,
            lastSyncedByCompany,
            alreadySelected.Select(c => c.Id).ToHashSet(),
            UtcNow.AddHours(-_options.ReconciliationHours),
            _options.MaxReconciliationsPerCycle
        );
    }

    /// <summary>
    /// Companies due for a reconciliation sweep: never synced (no stamp) or
    /// stamped before the cutoff. Never-synced first, then stalest first, so a
    /// cold start drains as an ordered rolling backfill under the cap.
    /// </summary>
    internal static List<EquityIssuer> SelectDueCompanies(
        List<EquityIssuer> companies,
        Dictionary<Guid, DateTime> lastSyncedByCompany,
        HashSet<Guid> excludedIds,
        DateTime cutoff,
        int maxCompanies
    ) =>
        companies
            .Where(c => !excludedIds.Contains(c.Id))
            .Where(c =>
                !lastSyncedByCompany.TryGetValue(c.Id, out var lastSynced) || lastSynced < cutoff
            )
            .OrderBy(c =>
                lastSyncedByCompany.TryGetValue(c.Id, out var lastSynced)
                    ? lastSynced
                    : DateTime.MinValue
            )
            .Take(maxCompanies)
            .ToList();

    private bool DepartedFilerPassesDue() =>
        _options.MaxDepartedFilerPassesPerCycle > 0
        && _workerOptions.TickersToSync is not { Count: > 0 }
        && UtcNow - _lastDepartedFilerPassesAtUtc
            >= TimeSpan.FromMinutes(_options.DepartedFilerPassIntervalMinutes);

    /// <summary>
    /// Gives due departed filers their history pass, after the cycle's live work: each filing
    /// read polls the feed first, and companies a fresh pass left older filings for are read
    /// before the next departed filer. A filer is stamped once its pass read EDGAR, so a restart
    /// resumes with the next one.
    /// </summary>
    private async Task RunDepartedFilerPasses(
        ScrapingResult result,
        CancellationToken cancellationToken
    )
    {
        MarkDepartedFilerPassesRun(UtcNow);
        List<(EquityIssuer Company, DateOnly FiledThrough)> targets;
        try
        {
            targets = await LoadDepartedFilerTargets(cancellationToken);
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !IsStopping(cancellationToken))
        {
            _logger.LogWarning(ex, "Could not select departed filers for their history pass");
            return;
        }

        foreach (var (company, filedThrough) in targets)
        {
            if (IsStopping(cancellationToken))
                return;
            if (_preemption != null)
            {
                await _preemption.RunFresh();
                await _preemption.DrainFullPasses();
            }
            AdvanceDepartedPassTurn();
            await ProcessDepartedFilerTarget(company, filedThrough, result);
        }
    }

    private async Task<
        List<(EquityIssuer Company, DateOnly FiledThrough)>
    > LoadDepartedFilerTargets(CancellationToken cancellationToken)
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var issuerRepository = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var syncStateRepository =
            scope.ServiceProvider.GetRequiredService<CompanyFilingSyncStateRepository>();

        var candidates = await DepartedFilerCandidates(issuerRepository, syncStateRepository)
            .ToListAsync(cancellationToken);

        var selection = SelectDepartedFilers(
            candidates,
            FilingDiscoveryService.LatestFinalIndexDay(UtcNow),
            SyncFloor(),
            _options,
            _departedPassTurn,
            FailedDepartedPasses
        );
        if (candidates.Count > 0)
        {
            _logger.LogInformation(
                "Departed filer history: {Selected} filers selected of {NeverEnumerated} never enumerated and {Refreshes} due a refresh; skipped {Undated} without a delisting date and {BeforeFloor} delisted before the sync floor",
                selection.Selected.Count,
                selection.NeverEnumerated,
                selection.Refreshes,
                selection.Undated,
                selection.BeforeFloor
            );
        }
        if (selection.Selected.Count == 0)
            return [];

        var ids = selection.Selected.Select(target => target.IssuerId).ToList();
        var issuers = await issuerRepository
            .GetByIds(ids)
            .AsNoTracking()
            .ToDictionaryAsync(issuer => issuer.Id, cancellationToken);
        return selection
            .Selected.Where(target => issuers.ContainsKey(target.IssuerId))
            .Select(target => (issuers[target.IssuerId], target.FiledThrough))
            .ToList();
    }

    // Every departed filer with its filing sync stamp, null when it was never enumerated.
    internal static IQueryable<DepartedFilerCandidate> DepartedFilerCandidates(
        EquityIssuerRepository issuerRepository,
        CompanyFilingSyncStateRepository syncStateRepository
    )
    {
        var stamps = syncStateRepository.GetAll();
        return issuerRepository
            .GetDepartedSecFilers()
            .Select(issuer => new DepartedFilerCandidate(
                issuer.Id,
                UsEquityDirectory.MainLine(issuer).DelistedOn,
                stamps
                    .Where(stamp => stamp.EquityIssuerId == issuer.Id)
                    .Select(stamp => (DateTime?)stamp.LastSyncedAt)
                    .FirstOrDefault()
            ));
    }

    /// <summary>
    /// The departed filers due a history pass, in reading order. A filer's filings are read through
    /// its delisting date plus the grace days, and it stays due until an enumeration that began once
    /// that last day was final has read them: while the window is open that is one pass per newly
    /// final day, and a window that closed on an earlier enumeration gets one more. A filer with no
    /// recorded delisting date has no bound and is skipped, as is one whose bound falls before the
    /// sync floor, since it has nothing to read. Never-enumerated filers go most recently delisted
    /// first, refreshes longest unread first.
    /// </summary>
    internal static DepartedFilerSelection SelectDepartedFilers(
        IReadOnlyCollection<DepartedFilerCandidate> candidates,
        DateOnly latestFinalDay,
        DateOnly? syncFloor,
        DocumentScraperOptions options,
        int turn,
        IReadOnlyDictionary<Guid, DateTime> failedAt
    )
    {
        var graceDays = options.DepartedFilerFilingGraceDays;
        var undated = candidates.Count(candidate => candidate.DelistedOn == null);
        var bounded = candidates
            .Where(candidate => candidate.DelistedOn.HasValue)
            .Select(candidate =>
                (
                    candidate.IssuerId,
                    candidate.LastSyncedAt,
                    FiledThrough: candidate.DelistedOn.GetValueOrDefault().AddDays(graceDays)
                )
            )
            .ToList();
        var readable = bounded
            .Where(target => syncFloor == null || target.FiledThrough >= syncFloor.Value)
            .ToList();

        var firstPasses = readable
            .Where(target => target.LastSyncedAt == null)
            .OrderBy(target => failedAt.GetValueOrDefault(target.IssuerId))
            .ThenByDescending(target => target.FiledThrough)
            .ThenBy(target => target.IssuerId)
            .Select(target => new DepartedFilerTarget(target.IssuerId, target.FiledThrough))
            .ToList();
        var refreshes = readable
            .Where(target =>
                target.LastSyncedAt is { } startedAt
                && FilingDiscoveryService.LatestFinalIndexDay(startedAt)
                    < (target.FiledThrough < latestFinalDay ? target.FiledThrough : latestFinalDay)
            )
            .OrderBy(target => failedAt.GetValueOrDefault(target.IssuerId))
            .ThenBy(target => target.LastSyncedAt)
            .ThenBy(target => target.IssuerId)
            .Select(target => new DepartedFilerTarget(target.IssuerId, target.FiledThrough))
            .ToList();

        return new DepartedFilerSelection(
            ShareTurns(
                firstPasses,
                refreshes,
                turn,
                options.DepartedFilerFirstPassSharePercent,
                options.MaxDepartedFilerPassesPerCycle
            ),
            firstPasses.Count,
            refreshes.Count,
            undated,
            bounded.Count - readable.Count
        );
    }

    // Refreshes come back every day, so by age or date alone one kind would hold every pass. A kind with
    // nothing waiting gives its turns to the other.
    private static List<DepartedFilerTarget> ShareTurns(
        List<DepartedFilerTarget> firstPasses,
        List<DepartedFilerTarget> refreshes,
        int turn,
        int firstPassSharePercent,
        int maxFilers
    )
    {
        var first = new Queue<DepartedFilerTarget>(firstPasses);
        var refresh = new Queue<DepartedFilerTarget>(refreshes);
        var selected = new List<DepartedFilerTarget>();
        while (selected.Count < maxFilers && first.Count + refresh.Count > 0)
        {
            var takesFirst = TakesFirstPassTurn(turn + selected.Count, firstPassSharePercent);
            var queue = refresh.Count == 0 || (takesFirst && first.Count > 0) ? first : refresh;
            selected.Add(queue.Dequeue());
        }
        return selected;
    }

    // Spreads the share evenly over every 100 turns: 50 takes every other turn, 75 three of four.
    private static bool TakesFirstPassTurn(int turn, int sharePercent) =>
        turn % 100 * sharePercent % 100 < sharePercent;

    private async Task ProcessDepartedFilerTarget(
        EquityIssuer company,
        DateOnly filedThrough,
        ScrapingResult result
    )
    {
        using var claim = ClaimFromArchive(company);
        var startedAt = UtcNow;
        var pass = new DepartedFilerPass(filedThrough);
        _departedPass = pass;
        bool found;
        try
        {
            using var freshFilings = ReadFreshFilingsDuringBackoffs();
            found = await ProcessCompanyDocumentsWithScope(company, result);
        }
        finally
        {
            _departedPass = null;
        }

        // A pass that failed part way covered no day: the filer stays due instead of being stamped as read.
        if (!found || pass.Unread)
        {
            FailedDepartedPasses[company.Id] = UtcNow;
            return;
        }

        FailedDepartedPasses.TryRemove(company.Id, out _);
        await StampFilingSyncState(company, startedAt);
        result.CompaniesProcessed++;
    }

    // One request EDGAR keeps answering with a 5xx waits over eight minutes, and this thread is the only
    // one reading new filings. RunFresh alone, never DrainFullPasses, since a followed company's backlog can take
    // hours, and a departed filer's request must not wait for it.
    private IDisposable ReadFreshFilingsDuringBackoffs()
    {
        if (_preemption == null)
            return null;
        // Discovery takes any other setting as "always due", which would poll without a pause here.
        var seconds =
            _options.RecentFeedPollSeconds > 0
                ? _options.RecentFeedPollSeconds
                : new DocumentScraperOptions().RecentFeedPollSeconds;
        return SecEdgarClient.RunDuringTransientBackoffs(
            _preemption.RunFresh,
            TimeSpan.FromSeconds(seconds),
            _cycleCancellationToken
        );
    }

    // Nothing outside its own passes reads a departed filer again, so a pass that missed something
    // EDGAR would have served must leave it due. No effect on a followed company.
    private void MarkDepartedPassUnread()
    {
        if (_departedPass != null)
            _departedPass.Unread = true;
    }

    private async Task<T> WithoutDepartedPass<T>(Func<Task<T>> work)
    {
        var departed = _departedPass;
        _departedPass = null;
        try
        {
            return await work();
        }
        finally
        {
            _departedPass = departed;
        }
    }

    /// <summary>
    /// A departed filer's company record is never written: after a merger EDGAR's record for the
    /// CIK can describe the acquirer. The read only confirms that EDGAR answers for the issuer's
    /// own CIK, and primes the submissions cache the filing lists read next. False skips the
    /// filer; an unreachable EDGAR or an empty answer also marks the pass unread.
    /// </summary>
    private async Task<bool> ConfirmDepartedFiler(
        EquityIssuer company,
        ISecEdgarClient secEdgarClient,
        DepartedFilerPass pass
    )
    {
        CompanyMetadata metadata;
        try
        {
            metadata = await secEdgarClient.GetCompanyMetadata(company.Cik);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation(
                "Departed filer {Cik} has no EDGAR record; its history pass stores nothing",
                company.Cik
            );
            return false;
        }
        catch (Exception ex)
            when (ex is HttpRequestException or TaskCanceledException && !IsStopping())
        {
            pass.Unread = true;
            _logger.LogInformation(
                ex,
                "SEC unavailable for departed filer {Cik}; its history pass waits for the next cycle",
                company.Cik
            );
            return false;
        }

        if (metadata == null)
        {
            pass.Unread = true;
            return false;
        }

        if (
            CikNormalizer.Canonicalize(metadata.FilerCik) != CikNormalizer.Canonicalize(company.Cik)
        )
        {
            _logger.LogWarning(
                "EDGAR answered departed filer {Cik} with filer {FilerCik}; its history pass stores nothing",
                company.Cik,
                metadata.FilerCik
            );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Records a full enumeration of this company's filings by the time it began: a filing EDGAR
    /// accepts while it runs may be missing from the lists it read. A followed company is stamped
    /// even after a partial failure — it is retried by the next reconciliation window (or the
    /// next discovery event) rather than every cycle, which bounds how much budget a persistently
    /// failing company burns. A departed filer has no such retry, so only a complete pass stamps it.
    /// </summary>
    private async Task StampFilingSyncState(EquityIssuer company, DateTime startedAt)
    {
        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var syncStateRepository =
                scope.ServiceProvider.GetRequiredService<CompanyFilingSyncStateRepository>();

            var state = await syncStateRepository.GetByIssuerId(company.Id).FirstOrDefaultAsync();

            if (state == null)
            {
                syncStateRepository.Add(
                    new CompanyFilingSyncState
                    {
                        EquityIssuerId = company.Id,
                        LastSyncedAt = startedAt,
                    }
                );
            }
            else if (state.LastSyncedAt < startedAt)
            {
                // A fresh pass inside a full one began later and stamps first.
                state.LastSyncedAt = startedAt;
            }

            await syncStateRepository.SaveChanges();
        }
        catch (Exception ex)
        {
            // A missed stamp only means the company re-enters the next
            // reconciliation batch (or vanished mid-cycle via company sync).
            _logger.LogWarning(
                ex,
                "Could not stamp filing sync state for {Ticker}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik)
            );
        }
    }

    private async Task<List<EquityIssuer>> GetAllCompaniesWithNoTracking()
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        EquityIssuerRepository commonStockRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        if (_workerOptions.TickersToSync?.Count > 0)
        {
            return await commonStockRepository
                .GetUsByTickers(_workerOptions.TickersToSync)
                .AsNoTracking()
                .ToListAsync();
        }

        return await commonStockRepository.GetFollowedSecFilers().AsNoTracking().ToListAsync();
    }

    private async Task<bool> ProcessCompanyDocumentsWithScope(
        EquityIssuer companyUntracked,
        ScrapingResult result
    )
    {
        var startTime = UtcNow;
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        EquityIssuerRepository companyRepository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var secEdgarClient = scope.ServiceProvider.GetRequiredService<ISecEdgarClient>();
        var persistenceService =
            scope.ServiceProvider.GetRequiredService<IDocumentPersistenceService>();

        EquityIdentityManager commonStockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
        var documentRepository = scope.ServiceProvider.GetRequiredService<DocumentRepository>();

        EquityIssuer company = null;

        try
        {
            company = await companyRepository.Get(companyUntracked.Id);
            if (company == null)
            {
                _logger.LogInformation(
                    "Skipping documents for {Ticker} ({CompanyId}) because the company was removed after the scrape target list was loaded",
                    (companyUntracked.Presentation?.Listing?.Ticker ?? companyUntracked.Cik),
                    companyUntracked.Id
                );
                return false;
            }

            _logger.LogInformation(
                "Processing documents for company: {Ticker} - {Name}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                company.Name
            );

            // Capture SEC submissions metadata (fiscal year-end, SIC, entity type)
            // before fetching filings: the metadata call primes the SEC client's
            // submissions cache so the first GetCompanyFilings hits the same URL and
            // adds no extra request.
            if (_departedPass is { } departedPass)
            {
                if (!await ConfirmDepartedFiler(company, secEdgarClient, departedPass))
                    return true;
            }
            else
            {
                await UpdateCompanyMetadata(
                    company,
                    secEdgarClient,
                    commonStockManager,
                    documentRepository,
                    scope.ServiceProvider.GetRequiredService<SecRegistrantProfileReader>()
                );
            }

            // Only collected while a feed-flagged filing awaits confirmation —
            // a full-history company enumerates tens of thousands of
            // accessions, and building that set every pass would be waste.
            var enumeratedFilings = _filingDiscoveryService.HasPendingFeedAccessions
                ? new HashSet<(string AccessionNumber, string Cik)>()
                : null;

            foreach (var documentType in _options.DocumentTypesToSync)
            {
                var secForm = SecForms.Find(documentType);
                if (secForm == null)
                {
                    _logger.LogWarning(
                        "Document type {DocumentType} is not an SEC form; skipping it",
                        documentType
                    );
                    continue;
                }
                if (!secForm.SyncsFor(company))
                    continue;

                await ProcessDocumentTypeForCompany(
                    company,
                    documentType,
                    secForm.EdgarForm,
                    result,
                    secEdgarClient,
                    persistenceService,
                    enumeratedFilings
                );
            }

            // Confirm feed-flagged filings this enumeration saw — anything the
            // feed promised that is NOT in this set stays pending in discovery
            // and re-dirties the company (the submissions JSON lags acceptance,
            // so an enumeration right after the flag can legitimately miss it).
            if (enumeratedFilings != null)
                _filingDiscoveryService.MarkAccessionsEnumerated(enumeratedFilings);

            var duration = UtcNow - startTime;
            _logger.LogInformation(
                "Completed processing documents for {Ticker} in {Duration}. Found: {DocumentsFound}, Added: {DocumentsAdded}, Skipped: {DocumentsSkipped}, Errors: {Errors}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                duration,
                result.DocumentsFound,
                result.DocumentsAdded,
                result.DocumentsSkipped,
                result.Errors
            );
        }
        catch (OperationCanceledException) when (IsStopping())
        {
            throw;
        }
        catch (Exception ex) when (!ExceptionChain.ContainsOutOfMemory(ex))
        {
            MarkDepartedPassUnread();
            var ticker =
                company?.Presentation?.Listing?.Ticker
                ?? (companyUntracked.Presentation?.Listing?.Ticker ?? companyUntracked.Cik);
            _logger.LogError(ex, "Error processing documents for company {Ticker}", ticker);
            RecordError(result, $"Company {ticker}", ex);
            await ReportError(
                "ProcessCompany",
                ex,
                $"ticker: {ticker}, company id: {companyUntracked.Id}"
            );
        }

        return company != null;
    }

    /// <summary>
    /// Reads SEC EDGAR's submissions metadata for the company and persists the
    /// fields it derives: the SIC code and entity type (which tell operating
    /// companies apart from pooled investment vehicles), and the fiscal year-end.
    /// Fallback chain when the metadata API has no fiscal year-end: most recent
    /// 10-K period-end → 20-F report date → 40-F report date. Best-effort: a
    /// failure is logged and reported but never blocks document scraping, since
    /// this metadata is a nice-to-have enrichment.
    /// </summary>
    private async Task UpdateCompanyMetadata(
        EquityIssuer company,
        ISecEdgarClient secEdgarClient,
        EquityIdentityManager commonStockManager,
        DocumentRepository documentRepository,
        SecRegistrantProfileReader profileReader
    )
    {
        try
        {
            var metadata = await secEdgarClient.GetCompanyMetadata(company.Cik);

            // Persist the SEC classification first — unlike the fiscal year-end it
            // has no fallback chain, so it must not be skipped by the early returns
            // below. Blank values normalise to null and stay eligible for a refill.
            await commonStockManager.SetSecClassification(
                company,
                metadata?.Sic,
                metadata?.EntityType
            );

            if (metadata != null)
                await profileReader.Store(company, metadata, _cycleCancellationToken);

            if (metadata != null)
            {
                // The company's own agreeing annual reports outrank the company record, which
                // states a year end no report confirms for some registrants.
                var chosen = ReportedFiscalYearEnd.Choose(
                    metadata.FiscalYearEndMonth,
                    metadata.FiscalYearEndDay,
                    metadata.AnnualReportPeriodEnds,
                    metadata.QuarterlyReportPeriodEnds,
                    metadata.TransitionQuarterlyReportPeriodEnds,
                    company.FiscalYearEndMonth,
                    company.FiscalYearEndDay,
                    SecAnnualFiler.IsCurrent(
                        metadata.LatestAnnualReportFiledOn,
                        DateOnly.FromDateTime(UtcNow)
                    ),
                    DateOnly.FromDateTime(UtcNow)
                );
                if (chosen is { } yearEnd)
                {
                    await commonStockManager.SetFiscalYearEnd(company, yearEnd.Month, yearEnd.Day);
                    return;
                }
                if (metadata.FiscalYearEndMonth is not null)
                    return;
            }

            // A 10-K's stated period end is its fiscal year-end.
            var latestTenK = await documentRepository
                .GetLiveDocuments()
                .Where(d =>
                    d.EquityIssuerId == company.Id
                    && d.DocumentType == DocumentType.TenK
                    && d.ReportingForDate > DateOnly.MinValue
                )
                .OrderByDescending(d => d.ReportingForDate)
                .Select(d => d.StatedReportingForDate)
                .FirstOrDefaultAsync();

            if (latestTenK is { } periodEnd)
            {
                _logger.LogInformation(
                    "SEC metadata has no fiscal year-end for {Ticker}; inferred from 10-K period ending {Date}",
                    (company.Presentation?.Listing?.Ticker ?? company.Cik),
                    periodEnd
                );
                await commonStockManager.SetFiscalYearEnd(company, periodEnd.Month, periodEnd.Day);
                return;
            }

            // No stated 10-K period — try annual foreign-filer forms from the cached
            // submissions JSON (zero extra SEC requests), 20-F first then 40-F.
            foreach (var form in ForeignFilerAnnualForms)
            {
                var reportDate = await secEdgarClient.GetMostRecentReportDate(
                    company.Cik,
                    form.DisplayName
                );
                if (reportDate is { } date)
                {
                    _logger.LogInformation(
                        "SEC metadata has no fiscal year-end for {Ticker}; inferred from {Form} report date {Date}",
                        (company.Presentation?.Listing?.Ticker ?? company.Cik),
                        form.DisplayName,
                        date
                    );
                    await commonStockManager.SetFiscalYearEnd(company, date.Month, date.Day);
                    return;
                }
            }

            if (company.FiscalYearEndMonth is null)
            {
                _logger.LogWarning(
                    "No fiscal year-end source for {Ticker} (CIK: {Cik}): SEC metadata and the 10-K, 20-F and 40-F filings supply no period",
                    (company.Presentation?.Listing?.Ticker ?? company.Cik),
                    company.Cik
                );
            }
        }
        catch (OperationCanceledException) when (IsStopping())
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not update SEC metadata for {Ticker} (CIK: {Cik}): {Message}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                company.Cik,
                ex.Message
            );
            await ReportError(
                "UpdateCompanyMetadata",
                ex,
                $"ticker: {(company.Presentation?.Listing?.Ticker ?? company.Cik)}, cik: {company.Cik}"
            );
        }
    }

    private async Task ProcessDocumentTypeForCompany(
        EquityIssuer company,
        DocumentType documentType,
        string edgarForm,
        ScrapingResult result,
        ISecEdgarClient secEdgarClient,
        IDocumentPersistenceService persistenceService,
        HashSet<(string AccessionNumber, string Cik)> enumeratedFilings
    )
    {
        _logger.LogDebug(
            "Fetching {DocumentType} filings for {Ticker}",
            documentType,
            (company.Presentation?.Listing?.Ticker ?? company.Cik)
        );

        try
        {
            var filings = await CollectFilingsAcrossCiks(
                company,
                documentType,
                edgarForm,
                result,
                secEdgarClient
            );

            if (enumeratedFilings != null)
            {
                foreach (var filing in filings)
                {
                    if (!string.IsNullOrEmpty(filing.AccessionNumber))
                        enumeratedFilings.Add((filing.AccessionNumber, filing.Cik));
                }
            }

            result.DocumentsFound += filings.Count;

            // The filing list re-enumerates history from MinSyncDate every cycle,
            // so dedup it in one batched lookup instead of one DB round-trip (and,
            // for processor forms, one DI scope) per already-ingested filing. The
            // per-filing checks inside ProcessFiling stay as the race guard for
            // the few filings that survive the prefilter.
            var newFilings = await FilterAlreadyIngested(
                company,
                documentType,
                filings,
                persistenceService
            );

            // A departed filer stores no filing another issuer already holds (a co-registrant's
            // report, the acquirer's merger filing): that issuer keeps it, and it is stored once.
            if (_departedPass != null)
                newFilings = await FilterStoredUnderAnyIssuer(documentType, newFilings);

            // Drop filings tombstoned by a previous deterministic ingest failure
            // whose retry backoff hasn't elapsed — otherwise each enumeration
            // re-downloads the multi-MB submission just to fail identically.
            newFilings = await FilterTombstonedFilings(newFilings);

            result.DocumentsSkipped += filings.Count - newFilings.Count;

            if (_freshFilingsFrom is { } freshFrom)
            {
                var recent = newFilings.Where(f => f.FilingDate >= freshFrom).ToList();
                if (recent.Count < newFilings.Count)
                    _olderFilingsLeft = true;
                newFilings = recent;
            }

            foreach (var filing in newFilings)
            {
                if (_preemption != null)
                    await _preemption.RunFresh();
                await ProcessFiling(company, filing, documentType, result, persistenceService);
            }
        }
        catch (OperationCanceledException) when (IsStopping())
        {
            throw;
        }
        catch (Exception ex) when (!ExceptionChain.ContainsOutOfMemory(ex))
        {
            MarkDepartedPassUnread();
            _logger.LogError(
                ex,
                "Error processing {DocumentType} documents for company {Ticker}",
                documentType,
                (company.Presentation?.Listing?.Ticker ?? company.Cik)
            );
            RecordError(
                result,
                $"Company {(company.Presentation?.Listing?.Ticker ?? company.Cik)} - {documentType}",
                ex
            );
            await ReportError(
                "ProcessDocType",
                ex,
                $"ticker: {(company.Presentation?.Listing?.Ticker ?? company.Cik)}, type: {documentType}"
            );
        }
    }

    // Drops the filings this pass has already ingested, using one batched lookup per
    // (company, type): the processor's known-accession set for processor forms, or the
    // document store's known accessions + legacy pre-accession keys for plain forms.
    private async Task<List<FilingData>> FilterAlreadyIngested(
        EquityIssuer company,
        DocumentType documentType,
        List<FilingData> filings,
        IDocumentPersistenceService persistenceService
    )
    {
        if (filings.Count == 0)
            return filings;

        var accessions = filings
            .Select(f => f.AccessionNumber)
            .Where(a => !string.IsNullOrEmpty(a))
            .Distinct()
            .ToList();

        var processor = _filingProcessors.FirstOrDefault(p => p.CanProcess(documentType));
        if (processor != null)
        {
            var known = await processor.FilterKnownAccessions(accessions) ?? [];
            return filings
                .Where(f =>
                    string.IsNullOrEmpty(f.AccessionNumber) || !known.Contains(f.AccessionNumber)
                )
                .ToList();
        }

        var (knownAccessions, legacyKeys) = await persistenceService.GetKnownFilingKeys(
            company,
            documentType,
            accessions
        );
        knownAccessions ??= [];
        legacyKeys ??= [];

        return filings
            .Where(f =>
                !(
                    (
                        !string.IsNullOrEmpty(f.AccessionNumber)
                        && knownAccessions.Contains(f.AccessionNumber)
                    ) || legacyKeys.Contains((f.FilingDate, f.ReportDate))
                )
            )
            .ToList();
    }

    // Plain documents only: a processor form's known-accession prefilter already spans issuers.
    private async Task<List<FilingData>> FilterStoredUnderAnyIssuer(
        DocumentType documentType,
        List<FilingData> filings
    )
    {
        if (filings.Count == 0 || _filingProcessors.Any(p => p.CanProcess(documentType)))
            return filings;

        var accessions = filings
            .Select(f => f.AccessionNumber)
            .Where(a => !string.IsNullOrEmpty(a))
            .Distinct()
            .ToList();
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var documentRepository = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var stored = (
            await documentRepository
                .GetAll()
                .Where(d => accessions.Contains(d.AccessionNumber))
                .Select(d => d.AccessionNumber)
                .Distinct()
                .ToListAsync()
        ).ToHashSet();
        return filings
            .Where(f =>
                string.IsNullOrEmpty(f.AccessionNumber) || !stored.Contains(f.AccessionNumber)
            )
            .ToList();
    }

    private DateOnly? SyncFloor() =>
        _workerOptions.MinSyncDate != null
            ? DateOnly.FromDateTime(_workerOptions.MinSyncDate.Value)
            : null;

    // Subsidiary CIKs share the parent's public ticker (e.g. parent + co-registrant
    // operating sub). Their filings belong on the parent's stock page, so we fetch
    // each CIK separately and dedupe by AccessionNumber (globally unique in SEC).
    // A departed filer reads only its own CIK, through its pass's bound.
    private async Task<List<FilingData>> CollectFilingsAcrossCiks(
        EquityIssuer company,
        DocumentType documentType,
        string edgarForm,
        ScrapingResult result,
        ISecEdgarClient secEdgarClient
    )
    {
        var ciks = new List<string> { company.Cik };
        if (_departedPass == null)
            ciks.AddRange(company.SecondaryCiks);

        var fromDate = SyncFloor();
        var toDate = _departedPass?.FiledThrough;

        var filings = new List<FilingData>();
        var seenAccessions = new HashSet<string>();

        foreach (var cik in ciks)
        {
            List<FilingData> cikFilings;
            try
            {
                cikFilings = await secEdgarClient.GetCompanyFilings(
                    cik,
                    edgarForm,
                    fromDate,
                    toDate,
                    _cycleCancellationToken
                );
            }
            catch (HttpRequestException ex)
            {
                MarkDepartedPassUnread();
                // One CIK failing shouldn't drop the others — log and continue.
                _logger.LogWarning(
                    ex,
                    "HTTP error fetching {DocumentType} filings for CIK {Cik} ({Ticker})",
                    documentType,
                    cik,
                    (company.Presentation?.Listing?.Ticker ?? company.Cik)
                );
                RecordError(
                    result,
                    $"Company {(company.Presentation?.Listing?.Ticker ?? company.Cik)} CIK {cik} - {documentType}",
                    ex
                );
                continue;
            }

            foreach (var filing in cikFilings)
            {
                if (seenAccessions.Add(filing.AccessionNumber))
                    filings.Add(filing);
            }
        }

        _logger.LogDebug(
            "Found {FilingCount} {DocumentType} filings for {Ticker} across {CikCount} CIK(s)",
            filings.Count,
            documentType,
            (company.Presentation?.Listing?.Ticker ?? company.Cik),
            ciks.Count
        );

        // Oldest first (accession breaks same-day ties — SEC assigns them
        // monotonically per filer agent): EDGAR lists newest-first, and pipelines
        // with supersession semantics (a Form 4/A replacing its original's
        // transactions) want the original ingested before its amendment whenever
        // both are in one pass — the out-of-order guards then only cover
        // cross-cycle arrivals.
        return filings
            .OrderBy(f => f.FilingDate)
            .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
            .ToList();
    }

    private async Task ProcessFiling(
        EquityIssuer company,
        FilingData filing,
        DocumentType documentType,
        ScrapingResult result,
        IDocumentPersistenceService persistenceService
    )
    {
        try
        {
            var detectedType = SecForms.ForEdgarForm(filing.Form)?.Type;
            if (detectedType == null)
            {
                _logger.LogWarning(
                    "Unknown form type '{Form}' for {Ticker} - skipping",
                    filing.Form,
                    (company.Presentation?.Listing?.Ticker ?? company.Cik)
                );
                result.DocumentsSkipped++;
                return;
            }

            documentType = detectedType;

            var processor = _filingProcessors.FirstOrDefault(p => p.CanProcess(documentType));
            if (processor != null)
            {
                var processed = await processor.Process(filing, company);
                if (processed)
                    result.DocumentsAdded++;
                else
                    result.DocumentsSkipped++;
                return;
            }

            if (
                await persistenceService.Exists(
                    company,
                    documentType,
                    filing.FilingDate,
                    filing.ReportDate,
                    filing.AccessionNumber
                )
            )
            {
                result.DocumentsSkipped++;
                return;
            }

            if (!await CreateDocument(company, filing, documentType, RequiredFilerCik(company)))
            {
                result.DocumentsSkipped++;
                return;
            }

            result.DocumentsAdded++;
            await ClearFilingIngestTombstone(filing.AccessionNumber);

            _logger.LogInformation(
                "Added document for {Ticker} - {DocumentType} - {FilingDate}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                documentType,
                filing.FilingDate
            );
        }
        catch (Exception ex) when (ExceptionChain.ContainsOutOfMemory(ex))
        {
            _logger.LogError(
                ex,
                "Out of memory processing filing {AccessionNumber} CIK {Cik}",
                filing.AccessionNumber,
                filing.Cik ?? company.Cik
            );
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // Deterministic normalization failures — defer to retry after all tickers
            _logger.LogWarning(
                ex,
                "Deferring document for {Ticker} - {DocumentType} - {FilingDate}: {Message}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                documentType,
                filing.FilingDate,
                ex.Message
            );
            result.DeferredFilings.Add(
                new DeferredFiling(company, filing, documentType, RequiredFilerCik(company))
            );
        }
        catch (SecResponseTooLargeException ex)
        {
            _logger.LogWarning(
                ex,
                "SEC response exceeded the {LimitBytes} byte buffer for filing {AccessionNumber} CIK {Cik}",
                ex.LimitBytes,
                filing.AccessionNumber,
                filing.Cik ?? company.Cik
            );
            RecordError(
                result,
                $"Filing {(company.Presentation?.Listing?.Ticker ?? company.Cik)}/{filing.AccessionNumber}",
                ex
            );
            await RecordFilingIngestFailure(company, filing, ex);
        }
        catch (HttpRequestException ex)
        {
            // The lists are cached, so an outage that starts mid-pass shows only here. A filing EDGAR
            // no longer has never arrives, and waiting for it would keep the filer due for good.
            if (ex.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
                MarkDepartedPassUnread();
            _logger.LogWarning(
                ex,
                "HTTP error processing filing for {Ticker} - {AccessionNumber}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                filing.AccessionNumber
            );
            RecordError(
                result,
                $"Filing {(company.Presentation?.Listing?.Ticker ?? company.Cik)}/{filing.AccessionNumber}",
                ex
            );
        }
        catch (OperationCanceledException) when (IsStopping())
        {
            throw;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                MarkDepartedPassUnread();
            _logger.LogError(
                ex,
                "Error processing filing for {Ticker} - {AccessionNumber}",
                (company.Presentation?.Listing?.Ticker ?? company.Cik),
                filing.AccessionNumber
            );
            RecordError(
                result,
                $"Filing {(company.Presentation?.Listing?.Ticker ?? company.Cik)}/{filing.AccessionNumber}",
                ex
            );
            await ReportError(
                "ProcessFiling",
                ex,
                $"ticker: {(company.Presentation?.Listing?.Ticker ?? company.Cik)}, accession: {filing.AccessionNumber}"
            );
        }
    }

    private async Task RetryDeferredFilings(
        ScrapingResult result,
        CancellationToken cancellationToken
    )
    {
        _logger.LogInformation(
            "Retrying {Count} deferred filings after all tickers processed",
            result.DeferredFilings.Count
        );

        var deferred = result.DeferredFilings.ToList();
        result.DeferredFilings.Clear();

        foreach (var filing in deferred)
        {
            if (IsStopping(cancellationToken))
                break;

            try
            {
                if (
                    !await CreateDocument(
                        filing.Company,
                        filing.Filing,
                        filing.DocumentType,
                        filing.RequiredFilerCik
                    )
                )
                {
                    result.DocumentsSkipped++;
                    continue;
                }

                result.DocumentsAdded++;
                await ClearFilingIngestTombstone(filing.Filing.AccessionNumber);

                _logger.LogInformation(
                    "Deferred document succeeded for {Ticker} - {DocumentType} - {FilingDate}",
                    (filing.Company.Presentation?.Listing?.Ticker ?? filing.Company.Cik),
                    filing.DocumentType,
                    filing.Filing.FilingDate
                );
            }
            catch (OperationCanceledException) when (IsStopping(cancellationToken))
            {
                throw;
            }
            catch (Exception ex) when (!ExceptionChain.ContainsOutOfMemory(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Skipping document for {Ticker} - {DocumentType} - {FilingDate} after retry: {Message}",
                    (filing.Company.Presentation?.Listing?.Ticker ?? filing.Company.Cik),
                    filing.DocumentType,
                    filing.Filing.FilingDate,
                    ex.Message
                );
                result.DocumentsSkipped++;

                // Tombstone ONLY the deterministic poison shape — the same
                // InvalidOperationException that deferred the filing. Anything
                // else (HTTP faults, timeouts as TaskCanceledException, deploy
                // -window DB errors) is transient: an infra blip must not put a
                // whole batch of ingestable filings on a multi-day backoff.
                if (ex is InvalidOperationException)
                    await RecordFilingIngestFailure(filing.Company, filing.Filing, ex);
            }
        }
    }

    // Drops filings whose failure tombstone says the retry backoff hasn't
    // elapsed. One batched lookup per (company, type); best-effort — a DB
    // hiccup falls back to processing everything, which is the old behavior.
    private async Task<List<FilingData>> FilterTombstonedFilings(List<FilingData> filings)
    {
        if (filings.Count == 0)
            return filings;

        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var tombstoneRepository =
                scope.ServiceProvider.GetRequiredService<FailedFilingIngestRepository>();

            var accessions = filings
                .Select(f => f.AccessionNumber)
                .Where(a => !string.IsNullOrEmpty(a))
                .ToList();

            var now = UtcNow;
            var notDue = await tombstoneRepository
                .GetByAccessionNumbers(accessions)
                .Where(t => t.NextRetryAt > now)
                .Select(t => t.AccessionNumber)
                .ToListAsync();

            if (notDue.Count == 0)
                return filings;

            var notDueSet = notDue.ToHashSet();
            return filings.Where(f => !notDueSet.Contains(f.AccessionNumber)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tombstone prefilter failed; processing all filings");
            return filings;
        }
    }

    /// <summary>
    /// Records a deterministic ingest failure so future enumerations skip the
    /// filing until its backoff elapses. Best-effort: a failed write only means
    /// the filing is re-attempted next cycle, exactly as before tombstones.
    /// </summary>
    private async Task RecordFilingIngestFailure(
        EquityIssuer company,
        FilingData filing,
        Exception failure
    )
    {
        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            await FilingIngestTombstones.Record(
                scope.ServiceProvider.GetRequiredService<FailedFilingIngestRepository>(),
                company.Cik,
                filing,
                failure.Message,
                _logger
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not tombstone failed filing {AccessionNumber}",
                filing.AccessionNumber
            );
        }
    }

    // Removes a filing's failure tombstone once it finally ingests, keeping the
    // table meaningful as "currently failing". Best-effort; usually a PK miss.
    private async Task ClearFilingIngestTombstone(string accessionNumber)
    {
        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            await FilingIngestTombstones.Clear(
                scope.ServiceProvider.GetRequiredService<FailedFilingIngestRepository>(),
                accessionNumber,
                _logger
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not clear filing tombstone {AccessionNumber}",
                accessionNumber
            );
        }
    }

    // A departed filer's pass stores a document only when its submission names the filer's CIK
    // as a filer: EDGAR lists a target's CIK on the acquirer's tender offer as its subject.
    private string RequiredFilerCik(EquityIssuer company) =>
        _departedPass != null ? company.Cik : null;

    // A prior live commit also counts as success when the post-commit publish failed.
    private async Task<bool> CreateDocument(
        EquityIssuer companyOutContext,
        FilingData filing,
        DocumentType documentType,
        string requiredFilerCik = null
    )
    {
        return await _retryPipeline.ExecuteAsync(
            async (cancellationToken) =>
            {
                await using var scope = _serviceScopeFactory.CreateAsyncScope();
                var secEdgarClient = scope.ServiceProvider.GetRequiredService<ISecEdgarClient>();
                var normalizer =
                    scope.ServiceProvider.GetRequiredService<ISecDocumentHtmlNormalizer>();
                var converter =
                    scope.ServiceProvider.GetRequiredService<ISecDocumentHtmlToMarkdownConverter>();
                var pdfTextExtractor =
                    scope.ServiceProvider.GetRequiredService<IPdfTextExtractor>();
                var persistenceService =
                    scope.ServiceProvider.GetRequiredService<IDocumentPersistenceService>();
                var livePersistence = persistenceService as DocumentPersistenceService;
                EquityIssuerRepository companyRepository =
                    scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

                // Ingestion is keyed by CIK: an issuer with no active U.S. presentation listing is a
                // scrape target too, so reload it by id, never through the current-directory view.
                EquityIssuer company = await companyRepository.Get(companyOutContext.Id);
                if (company == null)
                {
                    _logger.LogInformation(
                        "Skipping filing {AccessionNumber} because issuer {CompanyId} (CIK {Cik}) was removed during the scrape",
                        filing.AccessionNumber,
                        companyOutContext.Id,
                        companyOutContext.Cik
                    );
                    return false;
                }

                // The caller's dedup check runs OUTSIDE this retry pipeline, and
                // Save commits its transaction before the post-commit publish.
                // A transient failure after the commit (bus hiccup, commit-ack
                // timeout where the commit actually landed) re-runs this whole
                // callback, and with no unique index on AccessionNumber each
                // retry inserted a duplicate Document row. Re-check inside the
                // retried callback so a retry after a committed save is a no-op.
                if (
                    await persistenceService.Exists(
                        company,
                        documentType,
                        filing.FilingDate,
                        filing.ReportDate,
                        filing.AccessionNumber
                    )
                )
                    return livePersistence == null
                        || await livePersistence.ExistsLive(company, documentType, filing);

                if (
                    requiredFilerCik != null
                    && livePersistence != null
                    && await livePersistence.HasAccessionUnderAnyIssuer(
                        filing.AccessionNumber,
                        cancellationToken
                    )
                )
                    return false;

                var content = await secEdgarClient.GetDocumentContent(filing);
                if (
                    requiredFilerCik != null
                    && !SecSubmissionFilers.Parse(content).ListsFiler(requiredFilerCik)
                )
                {
                    _logger.LogInformation(
                        "Skipping filing {AccessionNumber} for departed filer {Cik}: its header names the CIK as no filer",
                        filing.AccessionNumber,
                        requiredFilerCik
                    );
                    return false;
                }

                // Resolve the raw XBRL envelope from the submission we already fetched
                // (opt-in, best-effort, no extra EDGAR round-trip). The result is stored on
                // the document by the persistence service below.
                var xbrlCapture =
                    scope.ServiceProvider.GetRequiredService<XbrlEnvelopeCaptureService>();
                var xbrl = xbrlCapture.Capture(content, filing);

                // Stitch the as-filed HTML (cover page + exhibits) for the forms that carry
                // linked exhibits — built from the same submission, so no extra EDGAR fetch.
                // Best-effort: a malformed envelope must not break ingest, so a failure leaves
                // AsFiledHtmlVersion at 0 for the backfill to retry.
                AsFiledHtmlCaptureResult asFiledHtml = null;
                if (AsFiledHtmlCaptureService.AppliesTo(documentType))
                {
                    var asFiledCapture =
                        scope.ServiceProvider.GetRequiredService<AsFiledHtmlCaptureService>();
                    try
                    {
                        asFiledHtml = await asFiledCapture.Capture(
                            content,
                            filing,
                            cancellationToken
                        );
                    }
                    catch (OperationCanceledException) when (IsStopping(cancellationToken))
                    {
                        throw;
                    }
                    catch (Exception ex) when (!ExceptionChain.ContainsOutOfMemory(ex))
                    {
                        _logger.LogWarning(
                            ex,
                            "As-filed HTML build failed for {Ticker} - {DocumentType} - {FilingDate}; backfill will retry.",
                            (
                                companyOutContext.Presentation?.Listing?.Ticker
                                ?? companyOutContext.Cik
                            ),
                            documentType,
                            filing.FilingDate
                        );
                    }
                }

                var normalizedHtml = normalizer.Normalize(content);
                var markdownDocument = converter.Convert(normalizedHtml);
                byte[] asFiledPdf = null;

                if (string.IsNullOrWhiteSpace(markdownDocument))
                {
                    (markdownDocument, asFiledPdf) = await TryExtractPdfFallback(
                        secEdgarClient,
                        pdfTextExtractor,
                        content,
                        companyOutContext,
                        filing,
                        documentType,
                        cancellationToken
                    );
                    if (markdownDocument == null)
                        return false;
                }

                // EDGAR's index leaves some fund reports' period blank; their cover states it.
                var reportingForDate = filing.ReportDate;
                if (
                    reportingForDate == DateOnly.MinValue
                    && FundReportCoverPeriod.AppliesTo(documentType)
                )
                    reportingForDate =
                        FundReportCoverPeriod.Read(markdownDocument, filing.FilingDate)
                        ?? DateOnly.MinValue;

                var markdownBytes = Encoding.UTF8.GetBytes(markdownDocument);
                var ticker = company.Presentation?.Listing?.Ticker ?? company.Cik;
                var fileName =
                    $"{ticker}_{documentType.DisplayName}_{filing.FilingDate:yyyy-MM-dd}.txt";
                var acceptedAt = SecSubmissionHeader.AcceptedAt(content);
                if (livePersistence == null)
                {
                    await persistenceService.Save(
                        company,
                        markdownBytes,
                        fileName,
                        documentType,
                        filing.FilingDate,
                        reportingForDate,
                        filing.DocumentUrl,
                        filing.AccessionNumber,
                        filing.Items,
                        xbrl,
                        asFiledHtml,
                        acceptedAt: acceptedAt,
                        asFiledPdf: asFiledPdf,
                        cancellationToken: cancellationToken
                    );
                }
                else if (
                    !await livePersistence.SaveDocument(
                        company,
                        markdownBytes,
                        fileName,
                        documentType,
                        filing.FilingDate,
                        reportingForDate,
                        filing.DocumentUrl,
                        filing.AccessionNumber,
                        filing.Items,
                        xbrl,
                        asFiledHtml,
                        XbrlCaptureStatus.NotChecked,
                        acceptedAt,
                        asFiledPdf,
                        content,
                        skipAccessionUnderAnyIssuer: requiredFilerCik != null,
                        cancellationToken
                    )
                )
                    return false;

                _logger.LogInformation(
                    "Created document entity for {Ticker} - {DocumentType} - {FilingDate}",
                    (companyOutContext.Presentation?.Listing?.Ticker ?? companyOutContext.Cik),
                    documentType,
                    filing.FilingDate
                );
                return true;
            },
            _cycleCancellationToken
        );
    }

    // A PDF primary (an annual report to holders, an older paper 6-K/20-F) has no HTML for the
    // normalizer: fetch the standalone PDF, extract its text, and return the PDF as the original.
    // A null markdown means "skip this filing" and the caller persists nothing.
    private async Task<(string Markdown, byte[] Pdf)> TryExtractPdfFallback(
        ISecEdgarClient secEdgarClient,
        IPdfTextExtractor pdfTextExtractor,
        string content,
        EquityIssuer companyOutContext,
        FilingData filing,
        DocumentType documentType,
        CancellationToken cancellationToken
    )
    {
        if (!SecDocumentEnvelopeParser.TryExtractPaperPdfFilename(content, out var pdfFilename))
        {
            _logger.LogWarning(
                "Skipping document for {Ticker} - {DocumentType} - {FilingDate}: no content after conversion. URL: {Url}",
                (companyOutContext.Presentation?.Listing?.Ticker ?? companyOutContext.Cik),
                documentType,
                filing.FilingDate,
                filing.DocumentUrl
            );
            return (null, null);
        }

        var pdfBytes = await secEdgarClient.GetDocumentFileBytes(
            filing.Cik,
            filing.AccessionNumber,
            pdfFilename,
            cancellationToken
        );
        // Only the submission's own primary document is its original; a PDF exhibit is text evidence only.
        var original =
            pdfBytes is { Length: > 0 }
            && SecDocumentEnvelopeParser.IsPrimaryDocument(content, pdfFilename)
                ? pdfBytes
                : null;
        var markdown = pdfTextExtractor.Extract(pdfBytes);

        if (string.IsNullOrWhiteSpace(markdown))
        {
            if (original != null)
            {
                // An image-only PDF primary is still a reader's original; storing it without text also
                // keeps the reconciliation sweep from downloading it again every day.
                _logger.LogInformation(
                    "Storing the PDF original of {Ticker} - {DocumentType} - {FilingDate} without text: {Filename} has none to extract.",
                    (companyOutContext.Presentation?.Listing?.Ticker ?? companyOutContext.Cik),
                    documentType,
                    filing.FilingDate,
                    pdfFilename
                );
                return (string.Empty, original);
            }

            // PDF was located but yielded no extractable text — either the artifact was
            // missing (404, logged by the client), or it's an image-only scan needing OCR.
            _logger.LogWarning(
                "Skipping document for {Ticker} - {DocumentType} - {FilingDate}: PDF {Filename} produced no text. URL: {Url}",
                (companyOutContext.Presentation?.Listing?.Ticker ?? companyOutContext.Cik),
                documentType,
                filing.FilingDate,
                pdfFilename,
                filing.DocumentUrl
            );
            return (null, null);
        }

        _logger.LogInformation(
            "Extracted PDF text for {Ticker} - {DocumentType} - {FilingDate} from paper filing artifact {Filename}",
            (companyOutContext.Presentation?.Listing?.Ticker ?? companyOutContext.Cik),
            documentType,
            filing.FilingDate,
            pdfFilename
        );

        return (markdown, original);
    }

    private static void RecordError(ScrapingResult result, string label, Exception ex)
    {
        result.Errors++;
        result.ErrorMessages.Add($"{label}: {ex.Message}");
    }

    private Task ReportError(string operation, Exception ex, string requestSummary = null) =>
        _errorReporter.Report(
            ErrorSource.DocumentScraper,
            $"DocumentScraper.{operation}",
            ex,
            requestSummary
        );

    private ResiliencePipeline BuildRetryPipeline()
    {
        const int maxRetryAttempts = 3;

        return new ResiliencePipelineBuilder()
            .AddRetry(
                new RetryStrategyOptions
                {
                    // Retrying a shutdown cancellation would only hold teardown for the backoff.
                    ShouldHandle = new PredicateBuilder().Handle<Exception>(exception =>
                        !(exception is OperationCanceledException && IsStopping())
                        && exception is not SecResponseTooLargeException
                        && !ExceptionChain.ContainsOutOfMemory(exception)
                    ),
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    MaxRetryAttempts = maxRetryAttempts,
                    Delay = TimeSpan.FromSeconds(2),
                    OnRetry = context =>
                    {
                        if (context.AttemptNumber < maxRetryAttempts - 1)
                        {
                            _logger.LogWarning(
                                context.Outcome.Exception,
                                "Retrying document creation. Attempt {AttemptNumber}/{MaxRetries}",
                                context.AttemptNumber,
                                maxRetryAttempts
                            );
                        }
                        else
                        {
                            _logger.LogError(
                                context.Outcome.Exception,
                                "Document creation failed after {AttemptNumber} attempts",
                                context.AttemptNumber
                            );
                        }

                        return ValueTask.CompletedTask;
                    },
                }
            )
            .Build();
    }
}
