using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Reads the facts of archived annual and quarterly reports whose filer left the market, a set number per run. It uses
/// the live sweep's extractor, version stamp and retry ceiling with a selection of its own.
/// </summary>
/// <remarks>
/// A report is read once for each state of its evidence (<see cref="Due.Evidence"/>). <c>Document.XbrlFactsAttempts</c>
/// counts only tries without success, which leave the facts of an earlier read. No new evidence resets it, so reports
/// that keep failing can neither revive each other nor hold back one that was not tried.
/// </remarks>
internal sealed class ArchivedReportExtraction(
    IServiceScopeFactory scopeFactory,
    ILogger logger,
    ErrorReporter errorReporter,
    ErrorSource errorSource
)
{
    /// <summary>
    /// The newest extraction version whose archive rule change grants failed archived reports a fresh attempt
    /// allowance. Live-only extractor bumps (such as cover title replays) leave this alone so exhausted or partially
    /// spent archive attempts are not renewed.
    /// </summary>
    internal const int NewAttemptsVersion = 27;

    /// <summary>A report to read and the state of the evidence its issuer holds for it.</summary>
    internal sealed class Due
    {
        public Document Document { get; init; }

        /// <summary>
        /// Stored in <c>Document.XbrlCalendarEvidenceFingerprint</c>, which the live sweep's checkpoint never reaches
        /// for an archived report. Raise the number in it when the evidence rules change.
        /// </summary>
        public string Evidence { get; init; }
    }

    /// <summary>
    /// Opens up to <paramref name="allowance"/> reports, each at most once. True when it stopped early because a live
    /// document came in.
    /// </summary>
    public async Task<bool> Run(int allowance, CancellationToken cancellationToken)
    {
        List<Guid> ids;
        await using (var scope = scopeFactory.CreateAsyncScope())
            ids = await InReadingOrder(SelectDue(Database(scope)))
                .Select(due => due.Document.Id)
                .Take(allowance)
                .ToListAsync(cancellationToken);

        int read = 0,
            facts = 0;
        var isStopped = false;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await LiveDocumentWaits(cancellationToken))
            {
                isStopped = true;
                break;
            }
            if (await Read(id, cancellationToken) is not { } stored)
                continue;
            read++;
            facts += stored;
        }
        if (ids.Count > 0)
            logger.LogInformation(
                "Archived report extraction: {Due} report(s) taken, {Read} read, {Facts} fact(s) persisted.",
                ids.Count,
                read,
                facts
            );
        return isStopped;
    }

    // One the live sweep has not opened yet. What it tried and will try again is not waiting.
    private async Task<bool> LiveDocumentWaits(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<DocumentRepository>()
            .GetLiveDocuments()
            .AnyAsync(
                d =>
                    d.XbrlStatus == XbrlCaptureStatus.Captured
                    && d.XbrlFactsVersion == 0
                    && d.XbrlFactsAttempts == 0,
                cancellationToken
            );
    }

    // One scope per report, so a failed reading leaves nothing tracked for the next one's save. Null when the report
    // was not read.
    private async Task<int?> Read(Guid documentId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        // Asked again: the filer may have relisted, or the last report read may have changed this one's evidence.
        var due = await SelectDue(Database(scope))
            .SingleOrDefaultAsync(row => row.Document.Id == documentId, cancellationToken);
        if (due == null)
            return null;
        var document = due.Document;
        var db = Database(scope);
        if (document.XbrlFactsAttemptVersion < NewAttemptsVersion)
            document.XbrlFactsAttempts = 0;

        document.XbrlFactsAttemptVersion = Math.Max(
            document.XbrlFactsAttemptVersion,
            XbrlFactExtractionService.CurrentVersion
        );
        document.XbrlCalendarEvidenceFingerprint = due.Evidence;
        // Counted before the report is opened, so one that takes the process down with it runs out of tries too. A stop
        // counts as well: nothing gives the try back.
        if (!await ExtractionAttempt.TryClaim(db, document, cancellationToken))
            return null;
        int stored;
        try
        {
            stored = await scope
                .ServiceProvider.GetRequiredService<XbrlFactExtractionService>()
                .ExtractArchived(document, cancellationToken);
        }
        catch (FiscalCalendarEvidencePendingException ex)
        {
            // The report is read: the years it compares are often not held, and new evidence brings it round again.
            stored = ex.PersistedCount;
            logger.LogInformation(
                "Archived document {DocumentId} states {Count} facts no historical calendar evidence places; the others were saved",
                document.Id,
                ex.DeferredCount
            );
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested
            )
        {
            document.XbrlFactsAttempts++;
            logger.LogWarning(
                ex,
                "Fact extraction failed for archived document {DocumentId} ({Accession}); attempt {Attempt} of {Limit}.",
                document.Id,
                document.AccessionNumber,
                document.XbrlFactsAttempts,
                Document.MaxXbrlFactsAttempts
            );
            await errorReporter.Report(
                errorSource,
                "XbrlFactsExtraction.ExtractArchived",
                ex,
                $"documentId: {document.Id}, accession: {document.AccessionNumber}"
            );
            await ExtractionAttempt.TrySave(db, document, cancellationToken);
            return null;
        }
        document.XbrlFactsVersion = Math.Max(
            document.XbrlFactsVersion,
            XbrlFactExtractionService.CurrentVersion
        );
        document.XbrlFactsAttempts = 0;
        await ExtractionAttempt.TrySave(db, document, cancellationToken);
        return stored;
    }

    internal static IQueryable<Due> SelectDue(EquiblesFinancialDbContext dbContext)
    {
        var forms = XbrlFactExtractionService.FinancialStatementForms;
        var annualForms = FiscalCalendarEvidenceReader.ArchivedAnnualForms;
        var documents = new DocumentRepository(dbContext);
        var departed = new EquityIssuerRepository(dbContext).GetDepartedSecFilers();
        var checkpoints = dbContext.Set<FinancialFactsSyncStatus>();
        var held = documents
            .GetAll()
            .Where(d => forms.Contains(d.DocumentType) && d.ReportingForDate > DateOnly.MinValue);
        return documents
            .GetArchivedDocuments()
            .Where(d =>
                d.XbrlStatus == XbrlCaptureStatus.Captured
                && forms.Contains(d.DocumentType)
                // Without a stated period no evidence can be tied to the report.
                && d.StatedReportingForDate != null
                && departed.Any(issuer => issuer.Id == d.EquityIssuerId)
            )
            .Select(d => new Due
            {
                Document = d,
                // What can place a period or contradict its place: the reports held around this one, the annual ones
                // among them whose spans were read, and the last Company Facts import. Only outcomes count, never
                // tries, and never the report itself, or a read would call for the next one.
                Evidence =
                    "archive-1:"
                    + held.Count(other =>
                        other.EquityIssuerId == d.EquityIssuerId
                        && other.Id != d.Id
                        && other.ReportingForDate
                            >= d.StatedReportingForDate.Value.AddYears(
                                -FiscalCalendarEvidenceReader.ArchivedEvidenceYearsBefore
                            )
                        && other.ReportingForDate
                            <= d.StatedReportingForDate.Value.AddYears(
                                FiscalCalendarEvidenceReader.ArchivedEvidenceYearsAfter
                            )
                    )
                    + ":"
                    + held.Count(other =>
                        other.EquityIssuerId == d.EquityIssuerId
                        && other.Id != d.Id
                        && annualForms.Contains(other.DocumentType)
                        && other.XbrlFactsVersion > 0
                        && other.ReportingForDate
                            >= d.StatedReportingForDate.Value.AddYears(
                                -FiscalCalendarEvidenceReader.ArchivedEvidenceYearsBefore
                            )
                        && other.ReportingForDate
                            <= d.StatedReportingForDate.Value.AddYears(
                                FiscalCalendarEvidenceReader.ArchivedEvidenceYearsAfter
                            )
                    )
                    + ":"
                    + (
                        checkpoints
                            .Where(s =>
                                s.EquityIssuerId == d.EquityIssuerId && s.LastFiledDateSeen != null
                            )
                            .Select(s => new
                            {
                                s.ImporterVersion,
                                s.CalendarEvidenceFingerprint,
                                // Never the default, which the filter leaves out. GetValueOrDefault has no SQL form.
                                LastFiled = s.LastFiledDateSeen ?? DateOnly.MinValue,
                            })
                            .Select(s =>
                                s.ImporterVersion
                                + ":"
                                + (
                                    s.LastFiled.Year * 10000
                                    + s.LastFiled.Month * 100
                                    + s.LastFiled.Day
                                )
                                + ":"
                                + (s.CalendarEvidenceFingerprint ?? "").Substring(0, 12)
                            )
                            .FirstOrDefault()
                        ?? "-"
                    ),
            })
            .Where(due =>
                (
                    due.Document.XbrlFactsAttempts < Document.MaxXbrlFactsAttempts
                    || due.Document.XbrlFactsAttemptVersion < NewAttemptsVersion
                )
                && (
                    due.Document.XbrlFactsVersion < XbrlFactExtractionService.TargetedReplayFloor
                    || due.Document.XbrlFactsAttempts > 0
                    || due.Document.XbrlCalendarEvidenceFingerprint == null
                    || due.Document.XbrlCalendarEvidenceFingerprint != due.Evidence
                )
            );
    }

    // The fewest failed tries first, so a report that fails waits for all the others. Then reports never read, and annual
    // ones before quarterly ones: the spans they store place the quarters of the same run.
    internal static IQueryable<Due> InReadingOrder(IQueryable<Due> due)
    {
        var annualForms = FiscalCalendarEvidenceReader.ArchivedAnnualForms;
        return due.OrderBy(row => row.Document.XbrlFactsAttempts)
            .ThenBy(row =>
                row.Document.XbrlFactsVersion >= XbrlFactExtractionService.TargetedReplayFloor
            )
            .ThenBy(row => !annualForms.Contains(row.Document.DocumentType))
            .ThenByDescending(row => row.Document.ReportingDate)
            .ThenBy(row => row.Document.Id);
    }

    private static EquiblesFinancialDbContext Database(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
}
