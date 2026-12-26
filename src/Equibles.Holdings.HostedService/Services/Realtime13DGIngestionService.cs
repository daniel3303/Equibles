using System.Diagnostics.Metrics;
using System.Text;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Near-real-time Schedule 13D/13G ingestion. Discovers freshly accepted
/// beneficial-ownership filings from EDGAR's daily index, parses their XML
/// <c>primary_doc.xml</c>, and feeds them through the existing bulk-dataset
/// import pipeline. Unlike 13F there is no quarterly authoritative data set, so
/// this is the sole source; coverage begins 2023-12-18, when filers could first
/// submit the forms as machine-readable XML.
/// </summary>
[Service]
public class Realtime13DGIngestionService
{
    private static readonly Meter Meter = new("Equibles.Holdings");
    private static readonly Counter<long> TitleDeferrals = Meter.CreateCounter<long>(
        "equibles.schedule13dg.bare_common.deferrals"
    );

    // Daily-index form types: "SCHEDULE 13D", "SCHEDULE 13D/A", "SCHEDULE 13G",
    // "SCHEDULE 13G/A" — all matched by these StartsWith prefixes.
    internal static readonly string[] ScheduleFormPrefixes = ["SCHEDULE 13D", "SCHEDULE 13G"];

    private readonly ISecEdgarClient _edgarClient;
    private readonly Filing13DGXmlParser _parser;
    private readonly Realtime13DGArchiveBuilder _archiveBuilder;
    private readonly HoldingsImportService _importService;
    private readonly BeneficialOwnershipDetailWriter _detailWriter;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<Realtime13DGIngestionService> _logger;

    public Realtime13DGIngestionService(
        ISecEdgarClient edgarClient,
        Filing13DGXmlParser parser,
        Realtime13DGArchiveBuilder archiveBuilder,
        HoldingsImportService importService,
        BeneficialOwnershipDetailWriter detailWriter,
        IServiceScopeFactory scopeFactory,
        ILogger<Realtime13DGIngestionService> logger
    )
    {
        _detailWriter = detailWriter;
        _edgarClient = edgarClient;
        _parser = parser;
        _archiveBuilder = archiveBuilder;
        _importService = importService;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Sweeps the last <paramref name="lookbackDays"/> days of the daily index
    /// (inclusive of <paramref name="today"/>), ingesting every new 13D/13G
    /// whose event date is on/after <paramref name="minReportDate"/>.
    /// </summary>
    public async Task<RealtimeIngestionResult> IngestRecentFilings(
        DateOnly today,
        int lookbackDays,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var (entries, earliestFailedDate) = await DiscoverEntries(
            today,
            lookbackDays,
            cancellationToken
        );
        if (entries.Count == 0)
        {
            _logger.LogInformation("No 13D/13G submissions found in daily index window");
            return new RealtimeIngestionResult(0, earliestFailedDate);
        }

        var alreadyProcessed = await LoadProcessedAccessions(
            entries.Select(e => e.AccessionNumber),
            cancellationToken
        );

        // Sort chronologically so originals import before their amendments.
        var sorted = entries
            .OrderBy(e => e.DateFiled)
            .ThenBy(e => e.AccessionNumber, StringComparer.Ordinal)
            .ToList();

        // Seeded with the discovery-phase failure; per-filing import failures
        // below pull it further back so the watermark re-covers them too.
        var earliestRetryDate = earliestFailedDate;

        var totalImported = 0;
        foreach (var entry in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (alreadyProcessed.Contains(entry.AccessionNumber))
                continue;

            var filing = await TryParseAndValidateEntry(entry, minReportDate, cancellationToken);
            if (filing == null)
                continue;

            var outcome = await ImportParsedFiling(filing, minReportDate, cancellationToken);
            if (outcome == Schedule13DGImportOutcome.Imported)
                totalImported++;

            // A thrown import or a complete import that stored nothing holds the watermark back so
            // the filing stays re-discoverable after it ages out of the trailing window
            // (EquiblesCommercial#2850). An incomplete import does not: an issuer that never seeds a
            // CUSIP would wedge the sweep, and its details stay on file for the coverage worker.
            if (
                outcome
                    is Schedule13DGImportOutcome.Failed
                        or Schedule13DGImportOutcome.NothingInserted
                && (earliestRetryDate == null || entry.DateFiled < earliestRetryDate)
            )
                earliestRetryDate = entry.DateFiled;
        }

        _logger.LogInformation(
            "13D/13G real-time ingestion cycle complete: {Count} filings imported",
            totalImported
        );

        return new RealtimeIngestionResult(totalImported, earliestRetryDate);
    }

    /// <summary>
    /// Stores one parsed filing's details and imports its position, unless a later stored filing
    /// already reports the same filer's stake in the same security on the same event date.
    /// Only an <see cref="Schedule13DGImportOutcome.Imported"/> or
    /// <see cref="Schedule13DGImportOutcome.Superseded"/> filing is recorded as processed.
    /// </summary>
    public async Task<Schedule13DGImportOutcome> ImportParsedFiling(
        Parsed13DGFiling filing,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        await _detailWriter.TryWrite(filing, cancellationToken);
        var resolution = await ResolvePositionCusip(filing, cancellationToken);
        filing.PositionCusip = resolution.Cusip;
        // Supersession and the archive otherwise reuse the filed value, even a malformed
        // CUSIP that happens to be in the directory.
        if (resolution.Deferral is { } reason)
        {
            // Count the import decision once. Retry selection only checks eligibility.
            TitleDeferrals.Add(1, new KeyValuePair<string, object>("reason", reason.ToString()));
            return Schedule13DGImportOutcome.Incomplete;
        }

        if (await IsSupersededByStoredFiling(filing, cancellationToken))
        {
            // The import would overwrite the later filing's row (an original upserts it, an
            // amendment deletes it first), so a late-discovered earlier filing keeps only details.
            _logger.LogInformation(
                "Skipping {Form} {Accession}: a later stored filing reports the same stake",
                filing.SubmissionType,
                filing.AccessionNumber
            );
            await RecordProcessed([filing.AccessionNumber], cancellationToken);
            return Schedule13DGImportOutcome.Superseded;
        }

        _logger.LogInformation(
            "Importing {Form} {Accession} (CIK {Cik}, event {Event})",
            filing.SubmissionType,
            filing.AccessionNumber,
            filing.FilerCik,
            filing.DateOfEvent
        );

        ImportResult importResult;
        try
        {
            using var archive = _archiveBuilder.Build([filing]);
            importResult = await _importService.ImportDataSet(
                archive,
                minReportDate,
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A poisoned filing must cost only its own rows, never the sweep: leave it unrecorded
            // so a later cycle retries it (e.g. once a fix for its defect deploys).
            _logger.LogError(
                ex,
                "Failed to import {Form} {Accession} (CIK {Cik}); skipping filing",
                filing.SubmissionType,
                filing.AccessionNumber,
                filing.FilerCik
            );
            return Schedule13DGImportOutcome.Failed;
        }

        // IsComplete=false is the import service's "retry later" contract (e.g. NoTrackedStocks
        // until CUSIPs seed); recording it would consume the filing forever
        // (EquiblesCommercial#2850).
        if (!importResult.IsComplete)
            return Schedule13DGImportOutcome.Incomplete;

        // Every 13D/G archive row carries the issuer position (an amendment re-reports it, a final
        // exit reports zero shares), so a complete import that inserted nothing is suspect, e.g. a
        // blank filer CIK made the holder upsert skip it. There is no bulk data set to reconcile
        // the loss, so retry instead of recording.
        if (importResult.InsertedHoldings == 0)
        {
            _logger.LogWarning(
                "{Form} {Accession} (CIK {Cik}) imported as complete but inserted no holdings; not recording so a later cycle retries",
                filing.SubmissionType,
                filing.AccessionNumber,
                filing.FilerCik
            );
            return Schedule13DGImportOutcome.NothingInserted;
        }

        await RecordProcessed([filing.AccessionNumber], cancellationToken);
        return Schedule13DGImportOutcome.Imported;
    }

    private async Task<Schedule13DGPositionResolver.PositionResolution> ResolvePositionCusip(
        Parsed13DGFiling filing,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var lead = Realtime13DGArchiveBuilder.SelectLeadPerson(filing);
        var resolution = await Schedule13DGPositionResolver.ResolvePositionCusip(
            issuers,
            scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
            filing.IssuerCusip,
            filing.IssuerCik,
            lead?.AggregateAmountOwned,
            lead?.PercentOfClass,
            cancellationToken
        );
        if (
            resolution.Cusip is { } cusip
            && !string.Equals(cusip, filing.IssuerCusip?.Trim(), StringComparison.OrdinalIgnoreCase)
        )
            _logger.LogInformation(
                "{Form} {Accession}: no usable CUSIP ({Filed}); subject company CIK {Cik} maps it to {Cusip}",
                filing.SubmissionType,
                filing.AccessionNumber,
                filing.IssuerCusip ?? "(none)",
                filing.IssuerCik,
                cusip
            );
        return resolution;
    }

    /// <summary>Why a parsed filing holds no importable position, or null when it does.</summary>
    internal static string RejectionReason(Parsed13DGFiling filing) =>
        filing.DateOfEvent == DateOnly.MinValue ? "unparseable event date"
        : filing.ReportingPersons.Count == 0 ? "no reporting persons"
        : null;

    // A later filing by the same filer for the same CUSIP, form and event date whose position is
    // stored. Same-day ties go to the amendment, then to the higher accession number.
    private async Task<bool> IsSupersededByStoredFiling(
        Parsed13DGFiling filing,
        CancellationToken cancellationToken
    )
    {
        var cusip = filing.PositionCusip ?? filing.IssuerCusip;
        if (
            string.IsNullOrWhiteSpace(filing.FilerCik)
            || string.IsNullOrWhiteSpace(cusip)
            || filing.DateOfEvent == DateOnly.MinValue
        )
            return false;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        return await Schedule13DGSupersession
            .LaterStoredFilings(
                dbContext,
                filing.FilerCik,
                cusip,
                filing.FilingType,
                filing.DateOfEvent,
                filing.FilingDate,
                filing.IsAmendment,
                filing.AccessionNumber
            )
            .AnyAsync(cancellationToken);
    }

    private async Task<Parsed13DGFiling> TryParseAndValidateEntry(
        EdgarDailyIndexEntry entry,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var filing = await ParseFiling(entry, cancellationToken);
            if (filing == null)
                return null;

            var rejection = RejectionReason(filing);
            if (rejection != null)
            {
                _logger.LogWarning(
                    "Skipping filing {Accession}: {Reason}",
                    entry.AccessionNumber,
                    rejection
                );
                return null;
            }

            return filing.DateOfEvent < minReportDate ? null : filing;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One malformed filing must not abort the whole sweep.
            _logger.LogError(
                ex,
                "Failed to ingest 13D/13G filing {Accession} (CIK {Cik}), continuing",
                entry.AccessionNumber,
                entry.Cik
            );
            return null;
        }
    }

    private async Task<(
        List<EdgarDailyIndexEntry> Entries,
        DateOnly? EarliestFailedDate
    )> DiscoverEntries(DateOnly today, int lookbackDays, CancellationToken cancellationToken)
    {
        var byAccession = new Dictionary<string, EdgarDailyIndexEntry>(
            StringComparer.OrdinalIgnoreCase
        );

        DateOnly? earliestFailed = null;

        for (var offset = 0; offset < lookbackDays; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var date = today.AddDays(-offset);

            List<EdgarDailyIndexEntry> indexEntries;
            try
            {
                indexEntries = await _edgarClient.GetDailyIndexForForms(
                    date,
                    ScheduleFormPrefixes,
                    cancellationToken
                );
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch the {Date:yyyy-MM-dd} daily index; skipping this day",
                    date
                );
                earliestFailed = date;
                continue;
            }

            foreach (var entry in indexEntries)
            {
                if (!string.IsNullOrEmpty(entry.AccessionNumber))
                    byAccession[entry.AccessionNumber] = entry;
            }
        }

        return (byAccession.Values.ToList(), earliestFailed);
    }

    private async Task<Parsed13DGFiling> ParseFiling(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        var artifacts = await _edgarClient.GetFilingArtifactNames(
            entry.Cik,
            entry.AccessionNumber,
            cancellationToken
        );

        var primaryDocName = artifacts.FirstOrDefault(a =>
            a.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
        );
        if (primaryDocName == null)
        {
            _logger.LogWarning(
                "Filing {Accession} has no primary_doc.xml, skipping",
                entry.AccessionNumber
            );
            return null;
        }

        var bytes = await _edgarClient.GetDocumentFileBytes(
            entry.Cik,
            entry.AccessionNumber,
            primaryDocName,
            cancellationToken
        );
        if (bytes.Length == 0)
            return null;

        return _parser.ParseFiling(
            Encoding.UTF8.GetString(bytes),
            entry.AccessionNumber,
            entry.Cik,
            entry.DateFiled
        );
    }

    private async Task<HashSet<string>> LoadProcessedAccessions(
        IEnumerable<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();
        return await LoadProcessedSet(repo, accessionNumbers, cancellationToken);
    }

    private async Task RecordProcessed(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        if (accessionNumbers.Count == 0)
            return;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();

        var existingSet = await LoadProcessedSet(repo, accessionNumbers, cancellationToken);

        foreach (var accession in accessionNumbers)
        {
            if (existingSet.Add(accession))
                repo.Add(new ProcessedFiling { AccessionNumber = accession });
        }

        await repo.SaveChanges();
    }

    private static async Task<HashSet<string>> LoadProcessedSet(
        ProcessedFilingRepository repo,
        IEnumerable<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var processed = await repo.GetByAccessionNumbers(accessionNumbers.ToList())
            .Select(p => p.AccessionNumber)
            .ToListAsync(cancellationToken);

        return new HashSet<string>(processed, StringComparer.OrdinalIgnoreCase);
    }
}
