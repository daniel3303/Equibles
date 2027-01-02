using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Messaging.Contracts.Holdings;
using FlexLabs.EntityFrameworkCore.Upsert;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

[Service]
public partial class HoldingsImportService
{
    private const string AccessionNumberColumn = "ACCESSION_NUMBER";

    // Matches UnmappedCusip.IssuerName's column width; filers occasionally file a name longer
    // than the column, and the name is only ever a human-facing hint.
    private const int MaxIssuerNameLength = 256;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HoldingsImportService> _logger;
    private readonly WorkerOptions _workerOptions;
    private readonly IStockPriceProvider _stockPriceProvider;
    private readonly IBus _bus;

    public HoldingsImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<HoldingsImportService> logger,
        IOptions<WorkerOptions> workerOptions,
        IStockPriceProvider stockPriceProvider,
        IBus bus
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _workerOptions = workerOptions.Value;
        _stockPriceProvider = stockPriceProvider;
        _bus = bus;
    }

    public virtual Task<ImportResult> ImportDataSet(
        ZipArchive archive,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    ) => ImportDataSet(archive, minReportDate, TimeSpan.Zero, cancellationToken);

    public virtual Task<ImportResult> ImportDataSet(
        ZipArchive archive,
        DateOnly minReportDate,
        TimeSpan batchPause,
        CancellationToken cancellationToken
    ) => ImportDataSet(archive, minReportDate, batchPause, null, cancellationToken);

    // A bulk data set records each accession it commits under its file name, so an import the
    // process stopped part way through resumes after the accessions already stored.
    public virtual Task<ImportResult> ImportDataSet(
        ZipArchive archive,
        DateOnly minReportDate,
        TimeSpan batchPause,
        string dataSetFileName,
        CancellationToken cancellationToken
    ) =>
        ImportDataSetCore(
            archive,
            minReportDate,
            batchPause,
            null,
            dataSetFileName,
            cancellationToken
        );

    internal async Task<ImportResult> ImportZeroRestatement(
        Parsed13FFiling filing,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        if (!Filing13FZeroPositionEvidence.IsRestatement(filing))
            throw new InvalidDataException(
                "A zero restatement requires complete verified source evidence."
            );

        using var archive = new Realtime13FArchiveBuilder().Build([filing]);
        return await ImportDataSetCore(
            archive,
            minReportDate,
            TimeSpan.Zero,
            filing,
            null,
            cancellationToken
        );
    }

    private sealed class LateIdentityDrift : Exception { }

    private async Task<ImportResult> ImportDataSetCore(
        ZipArchive archive,
        DateOnly minReportDate,
        TimeSpan batchPause,
        Parsed13FFiling confirmedZeroRestatement,
        string dataSetFileName,
        CancellationToken cancellationToken
    )
    {
        // A series may be replaced with a different row at the same version. Rebuild the
        // complete capture once. Persistent drift stays retryable through ordinary recovery.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ImportCaptured(
                    archive,
                    minReportDate,
                    batchPause,
                    confirmedZeroRestatement,
                    dataSetFileName,
                    cancellationToken
                );
            }
            catch (LateIdentityDrift)
            {
                if (attempt != 0)
                    return new ImportResult(1, IsComplete: false);
            }
        }
    }

    private async Task<ImportResult> ImportCaptured(
        ZipArchive archive,
        DateOnly minReportDate,
        TimeSpan batchPause,
        Parsed13FFiling confirmedZeroRestatement,
        string dataSetFileName,
        CancellationToken cancellationToken
    )
    {
        var context = new ImportContext
        {
            TsvParser = new TsvParser(),
            Archive = archive,
            MinReportDate = minReportDate,
            BatchPause = batchPause,
            ConfirmedZeroRestatement = confirmedZeroRestatement,
        };

        // Every return before UpsertInstitutionalHolders precedes all holdings writes, so it
        // reports HoldingsUntouched.
        var parseResult = await ParseSubmissions(context, cancellationToken);
        if (parseResult == null)
            return new ImportResult(0, IsComplete: false, HoldingsUntouched: true);
        if (parseResult == false)
            return new ImportResult(0, IsComplete: true, HoldingsUntouched: true);
        // Cover pages must parse BEFORE the dedup: whether a later filing supersedes
        // its original depends on the amendment type, which lives on the cover page.
        if (!await ParseCoverPages(context, cancellationToken))
            return new ImportResult(
                context.Submissions.Count,
                IsComplete: false,
                HoldingsUntouched: true
            );
        // Before the dedup and before a restatement deletes the rollup of what it replaces: this
        // is the only record of when each of them was filed.
        await RecordFiledSubmissions(context, cancellationToken);
        DeduplicateSubmissions(context);
        var submissionCount = context.Submissions.Count;
        await ParseSummaryPages(context, cancellationToken);
        var cusipResult = await BuildCusipMapping(context, cancellationToken);
        if (cusipResult == CusipMappingOutcome.NoInfoTable)
            // A malformed publication is not evidence of an empty quarter. Keep it
            // retryable so a corrected archive can recover without clearing a false success.
            return new ImportResult(submissionCount, IsComplete: false, HoldingsUntouched: true);
        if (
            cusipResult
                is CusipMappingOutcome.NoTrackedStocks
                    or CusipMappingOutcome.UntrackedPositionsOnly
            && confirmedZeroRestatement == null
        )
            // No tracked stock mapped, typically a cold start before CUSIPs seed: leave the data
            // set unprocessed for a later cycle. UntrackedPositionsOnly tells a single-filing
            // caller the directory is seeded, so the filing itself has nothing to track.
            return new ImportResult(
                submissionCount,
                IsComplete: false,
                NoTrackedStocks: true,
                HoldingsUntouched: true,
                UntrackedPositionsOnly: cusipResult == CusipMappingOutcome.UntrackedPositionsOnly
            );
        await BuildPriceMap(context, cancellationToken);
        await BuildSplitMap(context, cancellationToken);
        await ParseOtherManagers(context, cancellationToken);
        await ParseOtherManagerCoverList(context, cancellationToken);
        await UpsertInstitutionalHolders(context, cancellationToken);
        if (dataSetFileName != null)
            context.Checkpoint = await LoadCheckpoint(dataSetFileName, archive, cancellationToken);
        var holdingsResult = await StreamAndInsertHoldings(context, cancellationToken);
        await FlushFilingOtherManagers(context, cancellationToken);
        await RecordConflictedFilings(
            context,
            holdingsResult.ConflictedAccessions,
            cancellationToken
        );
        if (holdingsResult.SkippedStaleParent)
        {
            // CompanySync replaced at least one mapped CommonStock after the CUSIP lookup. Keep
            // the valid filings already written, each with its own rollup, but leave this data
            // set eligible for retry so the replacement stock is resolved on the next pass. The
            // refused filing wrote nothing, and its quarters are published only once it lands.
            return new ImportResult(
                submissionCount,
                IsComplete: false,
                InsertedHoldings: holdingsResult.Inserted,
                ConflictedFilings: holdingsResult.ConflictedAccessions,
                VacatedDates: holdingsResult.VacatedDates
            );
        }
        // The single zero restatement already handled its summary under the book lock.
        // Another pass could overwrite a later filing's declared totals with this archive's nulls.
        if (confirmedZeroRestatement == null)
            await SyncFilingSummaries(context, cancellationToken);
        await PublishAffectedQuartersAsync(context, cancellationToken);
        // Conflicted accessions remain in the durable recovery queue. The archive can
        // finish without forcing every unaffected filing through another full replay.
        return new ImportResult(
            submissionCount,
            IsComplete: true,
            InsertedHoldings: holdingsResult.Inserted,
            ConflictedFilings: holdingsResult.ConflictedAccessions,
            VacatedDates: holdingsResult.VacatedDates
        )
        {
            IntentionalExclusion = context.IntentionalExclusion,
        };
    }

    private async Task RecordFiledSubmissions(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        // Left unnamed: the import skips submissions outside its window, so its rows never prove
        // that a data set was read whole.
        var filed = context
            .Submissions.Values.Select(submission =>
                Form13FSubmissionReader.Create(
                    submission,
                    context.CoverPages.GetValueOrDefault(submission.AccessionNumber)?.AmendmentType,
                    dataSetFileName: null
                )
            )
            .Where(submission => submission != null)
            .ToList();
        if (filed.Count == 0)
            return;
        using var scope = _scopeFactory.CreateScope();
        await Form13FSubmissionWriter.Record(
            scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
            filed,
            cancellationToken
        );
    }

    private async Task<DataSetCheckpoint> LoadCheckpoint(
        string fileName,
        ZipArchive archive,
        CancellationToken cancellationToken
    )
    {
        var fingerprint = ArchiveFingerprint(archive);
        using var scope = _scopeFactory.CreateScope();
        var committed = await scope
            .ServiceProvider.GetRequiredService<ProcessedDataSetRepository>()
            .GetCommittedAccessions(
                fileName,
                ProcessedDataSet.CurrentParserVersion,
                fingerprint,
                cancellationToken
            );
        if (committed.Count > 0)
            _logger.LogInformation(
                "Resuming data set {FileName}: {Count} accession(s) an interrupted import committed stay as stored",
                fileName,
                committed.Count
            );
        return new DataSetCheckpoint(
            fileName,
            ProcessedDataSet.CurrentParserVersion,
            fingerprint,
            committed
        );
    }

    // Every entry's name, length and checksum, so a republished archive starts over.
    internal static string ArchiveFingerprint(ZipArchive archive) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        "\n",
                        archive
                            .Entries.OrderBy(entry => entry.FullName, StringComparer.Ordinal)
                            .Select(entry => $"{entry.FullName}\t{entry.Length}\t{entry.Crc32}")
                    )
                )
            )
        );

    internal async Task<ImportContext> ReadCoverageContext(
        ZipArchive archive,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var context = new ImportContext
        {
            TsvParser = new TsvParser(),
            Archive = archive,
            MinReportDate = minReportDate,
        };
        var parsed = await ParseSubmissions(context, cancellationToken);
        if (parsed == null || !await ParseCoverPages(context, cancellationToken))
            throw new InvalidDataException("The SEC archive is missing required filing metadata.");
        DeduplicateSubmissions(context);
        if (await BuildCusipMapping(context, cancellationToken) != CusipMappingOutcome.Mapped)
            throw new InvalidDataException(
                "The SEC archive could not be reconciled to tracked securities."
            );
        return context;
    }

    private async Task RecordConflictedFilings(
        ImportContext context,
        IReadOnlyList<string> accessions,
        CancellationToken cancellationToken
    )
    {
        if (accessions.Count == 0)
            return;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var failures = scope.ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>();
        foreach (var accession in accessions)
        {
            var submission = context.Submissions[accession];
            if (submission.FormType.ToHoldingsFilingType() != FilingType.Form13F)
                continue;
            if (!TryParseDateOnly(submission.FilingDate, out var filed))
                throw new InvalidDataException(
                    $"Conflicted filing {accession} has no valid filing date; archive remains retryable."
                );
            DateOnly? report = TryParseDateOnly(submission.PeriodOfReport, out var parsed)
                ? parsed
                : null;
            await failures.Record(
                accession,
                submission.Cik,
                filed,
                report,
                HoldingsImportFailureReason.IdentityConflict,
                cancellationToken
            );
        }
    }

    // Bulk data sets routinely import many quarters at once, so group submissions
    // by ReportDate and publish one Filings13FImported per distinct quarter. The
    // consumer rebuilds the per-quarter AUM + sector snapshots; the work is
    // bounded per event, and deduplicating here keeps the import path from
    // stampeding the consumer with one event per filing.
    private async Task PublishAffectedQuartersAsync(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var byQuarter = new Dictionary<DateOnly, int>();
        foreach (var submission in context.Submissions.Values)
        {
            // 13F submissions only: a Schedule 13D/G carries an event DATE, not a
            // quarter end. Publishing it would seed a stub AumQuarterlySnapshot
            // (and downstream sector/activity snapshot rows) keyed to that
            // arbitrary day, polluting every market-wide quarterly surface.
            if (submission.FormType.ToHoldingsFilingType() != FilingType.Form13F)
                continue;

            if (TryParseDateOnly(submission.PeriodOfReport, out var reportDate))
            {
                byQuarter[reportDate] = byQuarter.GetValueOrDefault(reportDate) + 1;
            }
        }

        if (byQuarter.Count == 0)
        {
            return;
        }

        foreach (var (reportDate, count) in byQuarter)
        {
            await _bus.Publish(new Filings13FImported(reportDate, count), cancellationToken);
        }

        _logger.LogDebug(
            "Published Filings13FImported for {Quarters} distinct quarter(s)",
            byQuarter.Count
        );
    }

    // Looks up a required archive entry, warning once when it is absent so callers only branch on null.
    private ZipArchiveEntry FindRequiredEntry(ImportContext context, string fileName)
    {
        var entry = FindEntry(context.Archive, fileName);
        if (entry == null)
            _logger.LogWarning("{FileName} not found in archive", fileName);
        return entry;
    }

    /// <summary>
    /// Returns null if SUBMISSION.tsv is missing (structural failure).
    /// Returns false if no 13F-HR submissions match filters (legitimate empty).
    /// Returns true if submissions were parsed successfully.
    /// </summary>
    private async Task<bool?> ParseSubmissions(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var submissionEntry = FindRequiredEntry(context, "SUBMISSION.tsv");
        if (submissionEntry == null)
            return null;

        var offQuarter = new List<string>();
        var submissions = await ReadSubmissions(
            context.TsvParser,
            submissionEntry,
            context.MinReportDate,
            offQuarter
        );
        if (offQuarter.Count > 0)
            _logger.LogWarning(
                "Refused {Count} 13F submission(s) whose period of report is not a calendar quarter end, e.g. {Accession}",
                offQuarter.Count,
                offQuarter[0]
            );

        if (submissions.Count == 0)
        {
            _logger.LogInformation("No supported submissions found in data set");
            return false;
        }

        _logger.LogDebug("Found {Count} submissions", submissions.Count);
        context.Submissions = submissions;
        return true;
    }

    // The submissions an import keeps, by accession: the last accepted row stands for its accession.
    private static async Task<Dictionary<string, SubmissionRow>> ReadSubmissions(
        TsvParser parser,
        ZipArchiveEntry entry,
        DateOnly minReportDate,
        List<string> offQuarter
    )
    {
        var submissions = new Dictionary<string, SubmissionRow>(StringComparer.OrdinalIgnoreCase);
        await foreach (var row in parser.ParseEntry(entry))
        {
            if (TryParseSubmissionRow(row, minReportDate, out var submission))
                submissions[submission.AccessionNumber] = submission;
            else if (
                IsForm13FOutsideQuarterEnd(row)
                && TryParseDateOnly(GetValue(row, "PERIODOFREPORT"), out var period)
                && period >= minReportDate
            )
                offQuarter.Add(GetValue(row, AccessionNumberColumn));
        }
        return submissions;
    }

    // Whether the import keeps this row as its accession's submission; the CUSIP rescan selects the
    // same row.
    internal static bool AcceptsSubmissionRow(
        Dictionary<string, string> row,
        DateOnly minReportDate
    ) => TryParseSubmissionRow(row, minReportDate, out _);

    private static bool TryParseSubmissionRow(
        Dictionary<string, string> row,
        DateOnly minReportDate,
        out SubmissionRow submission
    )
    {
        submission = null;

        var formType = GetValue(row, "SUBMISSIONTYPE");
        // Accept every form the holdings pipeline ingests (13F-HR, and the
        // beneficial-ownership Schedules 13D/13G), keyed off the shared map.
        if (formType.ToHoldingsFilingType() is null)
            return false;

        var accession = GetValue(row, AccessionNumberColumn);
        if (string.IsNullOrWhiteSpace(accession))
            return false;

        var periodOfReport = GetValue(row, "PERIODOFREPORT");
        if (
            TryParseDateOnly(periodOfReport, out var reportDateCheck)
            && reportDateCheck < minReportDate
        )
            return false;
        if (IsForm13FOutsideQuarterEnd(row))
            return false;

        submission = new SubmissionRow
        {
            AccessionNumber = accession,
            FilingDate = GetValue(row, "FILING_DATE"),
            StatedFilingDate = GetValue(row, "STATED_FILING_DATE"),
            PeriodOfReport = periodOfReport,
            FormType = formType,
            Cik = GetValue(row, "CIK")?.TrimStart('0'),
        };
        return true;
    }

    // Form 13F reports as of a calendar quarter end; any other period is a filer or parser error
    // that would publish a phantom quarter on every stock the filer holds, so the row is refused.
    internal static bool IsForm13FOutsideQuarterEnd(Dictionary<string, string> row) =>
        GetValue(row, "SUBMISSIONTYPE") is { } formType
        && formType.ToHoldingsFilingType() == FilingType.Form13F
        && TryParseDateOnly(GetValue(row, "PERIODOFREPORT"), out var period)
        && !HoldingsCorpusCoverage.IsCalendarQuarterEnd(period);

    // A filer's submissions for one period of report, oldest first, where it filed more than one.
    private static IEnumerable<List<SubmissionRow>> SubmissionsByFilerAndPeriod(
        ImportContext context
    ) =>
        context
            .Submissions.Values.Where(s =>
                !string.IsNullOrWhiteSpace(s.Cik) && !string.IsNullOrWhiteSpace(s.PeriodOfReport)
            )
            .GroupBy(s => $"{s.Cik}|{s.PeriodOfReport}")
            .Where(g => g.Count() > 1)
            // FilingDate must be compared as a parsed date, not as a string: the
            // bulk datasets carry SEC `dd-MMM-yyyy` values ("14-FEB-2025"), so an
            // ordinal string sort compares the day-of-month first and orders
            // "29-JAN-2025" after "14-FEB-2025", dropping the genuinely later
            // amendment in favour of its original whenever the pair spans a month.
            // FilingDate is day-granular, so an original and its same-day amendment
            // can still tie on the parsed date; break those ties by accession
            // number — SEC assigns these monotonically per filer agent, so the
            // lexicographically greatest accession is the later submission.
            .Select(group =>
                group
                    .OrderBy(s =>
                        TryParseDateOnly(s.FilingDate, out var filingDate)
                            ? filingDate
                            : DateOnly.MinValue
                    )
                    .ThenBy(s => s.AccessionNumber, StringComparer.Ordinal)
                    .ToList()
            );

    internal static void DeduplicateSubmissions(ImportContext context)
    {
        var superseded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ordered in SubmissionsByFilerAndPeriod(context))
        {
            // A submission is superseded only by a later filing that REPLACES the
            // whole book: the newest original or RESTATEMENT amendment is the base,
            // and everything before it is dropped. A "NEW HOLDINGS" amendment only
            // ADDS positions, so it supersedes nothing — dropping its original
            // discarded the filer's entire book from every bulk import (all three
            // restructured Vanguard entities filed one for 2026-03-31, and the bulk
            // re-import could never heal what the realtime pass had missed —
            // EquiblesCommercial#7163). An amendment without a typed cover page
            // keeps the historical behaviour and counts as a restatement, matching
            // HandleAmendments' delete rule.
            var baseIndex = ordered.FindLastIndex(s =>
                !IsNewHoldingsAmendment(s.AccessionNumber, context)
            );
            if (baseIndex <= 0)
                continue;

            foreach (var s in ordered.Take(baseIndex))
            {
                superseded.Add(s.AccessionNumber);
            }
        }

        foreach (var accession in superseded)
        {
            context.Submissions.Remove(accession);
        }
    }

    // The 13F filings of this archive that the import drops because a RESTATEMENT is the base of
    // their filer's book for the period: the newest filing that is not an addition, as
    // DeduplicateSubmissions picks it. The restatement alone speaks for that quarter, and a replay
    // of a dropped filing ends on its delete of the whole quarter, or leaves behind rows the import
    // never stores where the restatement resolves to nothing. The CUSIP rescan leaves them out.
    // A later original as the base deletes nothing on a replay and an untyped cover page proves
    // nothing, so neither counts; nor does an archive whose cover pages are missing or unreadable.
    internal static async Task<HashSet<string>> ReadRestatedSubmissions(
        ZipArchive archive,
        DateOnly minReportDate
    )
    {
        var submissionEntry = FindEntry(archive, "SUBMISSION.tsv");
        var coverPageEntry = FindEntry(archive, "COVERPAGE.tsv");
        if (submissionEntry == null || coverPageEntry == null)
            return [];
        var parser = new TsvParser();
        var context = new ImportContext
        {
            TsvParser = parser,
            Archive = archive,
            MinReportDate = minReportDate,
        };
        try
        {
            context.Submissions = await ReadSubmissions(parser, submissionEntry, minReportDate, []);
            context.CoverPages = await ReadCoverPages(parser, coverPageEntry, context.Submissions);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return [];
        }
        var restated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A filing whose date cannot be read sorts first here, wherever it really falls, and a
        // replay orders it by the date EDGAR gives: its filer's quarter marks nothing.
        foreach (
            var ordered in SubmissionsByFilerAndPeriod(context)
                .Where(book => book.All(s => TryParseDateOnly(s.FilingDate, out _)))
        )
        {
            var baseIndex = ordered.FindLastIndex(s =>
                !IsNewHoldingsAmendment(s.AccessionNumber, context)
            );
            if (baseIndex <= 0 || !IsForm13FRestatement(ordered[baseIndex], context))
                continue;
            foreach (
                var s in ordered
                    .Take(baseIndex)
                    .Where(s => s.FormType.ToHoldingsFilingType() == FilingType.Form13F)
            )
            {
                restated.Add(s.AccessionNumber);
            }
        }
        return restated;
    }

    private static bool IsForm13FRestatement(SubmissionRow submission, ImportContext context) =>
        submission.FormType.ToHoldingsFilingType() == FilingType.Form13F
        && context.CoverPages.TryGetValue(submission.AccessionNumber, out var coverPage)
        && string.Equals(coverPage.IsAmendment, "Y", StringComparison.OrdinalIgnoreCase)
        && string.Equals(
            coverPage.AmendmentType,
            "RESTATEMENT",
            StringComparison.OrdinalIgnoreCase
        );

    /// <summary>
    /// Parses SUMMARYPAGE.tsv — the filer's own declared totals (<c>tableEntryTotal</c> /
    /// <c>tableValueTotal</c>) — into <see cref="ImportContext.SummaryPages"/>, normalising the
    /// declared value to whole dollars by the filing's era (pre-2023 filings declare thousands,
    /// exactly like the per-position value column). Optional: an archive without the section, or
    /// a 13F-NT row with empty cells, simply contributes nothing, and the filing rollup keeps
    /// null declared figures — a missing declaration is honest, an invented one is not.
    /// </summary>
    private async Task ParseSummaryPages(ImportContext context, CancellationToken cancellationToken)
    {
        var entry = FindEntry(context.Archive, "SUMMARYPAGE.tsv");
        if (entry == null)
        {
            _logger.LogInformation("No SUMMARYPAGE.tsv in this archive; declared totals stay null");
            return;
        }

        var parsed = 0;
        await foreach (var row in context.TsvParser.ParseEntry(entry))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var accession = GetValue(row, AccessionNumberColumn);
            if (
                string.IsNullOrEmpty(accession)
                || !context.Submissions.TryGetValue(accession, out var submission)
            )
                continue;

            TryParseDateOnly(submission.FilingDate, out var filingDate);

            var confidentialOmitted = GetValue(row, "ISCONFIDENTIALOMITTED");
            if (!string.IsNullOrWhiteSpace(confidentialOmitted))
                context.ConfidentialOmittedByAccession[accession] = IsYes(confidentialOmitted);

            int? entryTotal = null;
            if (int.TryParse(GetValue(row, "TABLEENTRYTOTAL"), out var entries) && entries >= 0)
                entryTotal = entries;

            long? valueTotal = null;
            if (long.TryParse(GetValue(row, "TABLEVALUETOTAL"), out var declared) && declared > 0)
            {
                var dollars = FiledValueScale.ToDollars(declared, filingDate);
                if (dollars <= long.MaxValue)
                    valueTotal = (long)dollars;
            }

            if (entryTotal.HasValue || valueTotal.HasValue)
            {
                context.SummaryPages[accession] = (entryTotal, valueTotal);
                parsed++;
            }
        }

        _logger.LogDebug("Parsed {Count} summary pages with declared totals", parsed);
    }

    private async Task<bool> ParseCoverPages(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var coverPageEntry = FindRequiredEntry(context, "COVERPAGE.tsv");
        if (coverPageEntry == null)
            return false;

        var coverPages = await ReadCoverPages(
            context.TsvParser,
            coverPageEntry,
            context.Submissions
        );

        _logger.LogDebug("Parsed {Count} cover pages", coverPages.Count);
        context.CoverPages = coverPages;
        return true;
    }

    private static async Task<Dictionary<string, CoverPageRow>> ReadCoverPages(
        TsvParser parser,
        ZipArchiveEntry entry,
        Dictionary<string, SubmissionRow> submissions
    )
    {
        var coverPages = new Dictionary<string, CoverPageRow>(StringComparer.OrdinalIgnoreCase);
        await foreach (var row in parser.ParseEntry(entry))
        {
            if (TryParseCoverPageRow(row, submissions, out var coverPage))
                coverPages[coverPage.AccessionNumber] = coverPage;
        }
        return coverPages;
    }

    private static bool TryParseCoverPageRow(
        Dictionary<string, string> row,
        Dictionary<string, SubmissionRow> submissions,
        out CoverPageRow coverPage
    )
    {
        coverPage = null;
        string Get(string field) => GetValue(row, field);

        var accession = Get(AccessionNumberColumn);
        if (string.IsNullOrEmpty(accession) || !submissions.ContainsKey(accession))
            return false;

        coverPage = new CoverPageRow
        {
            AccessionNumber = accession,
            IsAmendment = Get("ISAMENDMENT"),
            AmendmentType = Get("AMENDMENTTYPE"),
            CompanyName = Get("FILINGMANAGER_NAME"),
            City = Get("FILINGMANAGER_CITY"),
            StateOrCountry = Get("FILINGMANAGER_STATEORCOUNTRY"),
            Form13FFileNumber = NormalizeIdentifier(Get("FORM13FFILENUMBER")),
            CrdNumber = NormalizeIdentifier(Get("CRDNUMBER")),
            SecFileNumber = NormalizeIdentifier(Get("SECFILENUMBER")),
        };
        return true;
    }

    // Distinguishes a terminal structural failure (missing INFOTABLE) from a
    // recoverable "no tracked CUSIPs yet" so the caller can decide whether the
    // data set is permanently done or should be retried on a later cycle.
    private enum CusipMappingOutcome
    {
        Mapped,
        NoInfoTable,
        NoTrackedStocks,

        // Source CUSIPs exist and none resolves while the directory already tracks CUSIPs.
        UntrackedPositionsOnly,
    }

    private async Task<CusipMappingOutcome> BuildCusipMapping(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var infoTableEntry = FindRequiredEntry(context, "INFOTABLE.tsv");
        if (infoTableEntry == null)
            return CusipMappingOutcome.NoInfoTable;

        var uniqueCusips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scheduleCusipsByAccession = new Dictionary<string, HashSet<string>>(
            StringComparer.OrdinalIgnoreCase
        );
        await foreach (var row in context.TsvParser.ParseEntry(infoTableEntry))
        {
            var accession = GetValue(row, AccessionNumberColumn);
            if (!context.Submissions.TryGetValue(accession, out var submission))
                continue;

            context.InfoTableAccessions.Add(accession);

            var cusip = GetValue(row, "CUSIP");
            if (string.IsNullOrEmpty(cusip))
                continue;

            uniqueCusips.Add(cusip);

            // Remember which issuer(s) each Schedule 13D/G filing reports —
            // HandleAmendments scopes those filings' restatement delete to them.
            var filingType = submission.FormType.ToHoldingsFilingType();
            if (filingType is FilingType.Schedule13D or FilingType.Schedule13G)
            {
                if (!scheduleCusipsByAccession.TryGetValue(accession, out var cusips))
                {
                    cusips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    scheduleCusipsByAccession[accession] = cusips;
                }
                cusips.Add(cusip);
            }
        }

        _logger.LogDebug("Found {Count} unique CUSIPs in INFOTABLE", uniqueCusips.Count);

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var uniqueCusipsList = uniqueCusips.ToList();

        // Historical filings must resolve identities that are no longer in the live directory.
        // The default repository surface is active-only by design, so this importer opts into
        // retained inactive rows explicitly.
        var query = stockRepo.GetAll();
        if (_workerOptions.TickersToSync?.Count > 0)
        {
            query = query.Where(stock =>
                _workerOptions.TickersToSync.Contains(UsEquityDirectory.MainLine(stock).Ticker)
                || stock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != UsEquityDirectory.MainLine(stock).Id
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .Any(ticker => _workerOptions.TickersToSync.Contains(ticker))
            );
        }

        // Retired CUSIPs must keep resolving: after an issuer-level CUSIP change, laggard filers
        // reference the old CUSIP for a quarter or two and every historical data set does forever.
        // Sibling classes resolve through listing claims and keep their listed ticker.
        var claims = await CusipResolution.Load(
            stockRepo,
            query,
            uniqueCusipsList,
            cancellationToken
        );
        var contested = new List<string>();
        var cusipMapping = CusipResolution.Resolve(claims, contested);
        if (contested.Count > 0)
        {
            _logger.LogWarning(
                "Dropped {Count} CUSIP(s) claimed as both a retired alias and a secondary "
                    + "listing ({Cusips}) — resolving either way would merge two securities",
                contested.Count,
                string.Join(", ", contested)
            );
        }
        var cusipAliases = claims.Aliases;
        var listedCusips = claims.Listed;

        _logger.LogDebug(
            "Mapped {Count} CUSIPs to tracked stocks ({AliasCount} retired aliases, {ListedCount} secondary listings, out of {Total} in data set)",
            cusipMapping.Count,
            cusipAliases.Count,
            listedCusips.Count,
            uniqueCusips.Count
        );

        if (cusipMapping.Count == 0)
        {
            // Placeholder rows (CUSIP 000000000), bonds, warrants and delisted or mistyped CUSIPs
            // never resolve; with a seeded directory that is the filing's shape, not a cold start.
            if (
                uniqueCusips.Count > 0
                && await query.AnyAsync(
                    stock => stock.Securities.Any(security => security.Cusip != null),
                    cancellationToken
                )
            )
            {
                _logger.LogInformation(
                    "None of the {Count} source CUSIP(s) in this data set resolves to a tracked security",
                    uniqueCusips.Count
                );
                return CusipMappingOutcome.UntrackedPositionsOnly;
            }
            _logger.LogInformation(
                "No tracked stocks mapped for this data set (CUSIPs may not be seeded yet) — will retry on a later cycle"
            );
            return CusipMappingOutcome.NoTrackedStocks;
        }

        context.CusipMapping = cusipMapping;
        var mappedStockIds = cusipMapping.Values.Select(t => t.CommonStockId).Distinct().ToList();
        if (EnforcesLatePositions || context.RecordOnly)
        {
            var db = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            context.Watches = await LateWatch.Load(db, mappedStockIds, cancellationToken);
            context.WatchedIssuers = context.Watches.Values.Select(w => w.IssuerId).ToHashSet();
            context.LiveNumbers = context
                .Watches.Values.SelectMany(w =>
                    w.Numbers().Select(number => (Watch: w, Number: number))
                )
                .ToLookup(pair => (pair.Watch.IssuerId, pair.Number), pair => pair.Watch);
        }
        context.IssuerSizes = await LoadIssuerSizes(stockRepo, mappedStockIds, cancellationToken);
        var tickerIdentities = await stockRepo
            .GetByIds(mappedStockIds)
            .Select(cs => new
            {
                cs.Id,
                Ticker = UsEquityDirectory.MainLine(cs).Ticker,
                SecondaryTickers = cs
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != UsEquityDirectory.MainLine(cs).Id
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        context.PrimaryTickers = tickerIdentities.ToDictionary(cs => cs.Id, cs => cs.Ticker);
        context.SecondaryTickers = tickerIdentities.ToDictionary(
            cs => cs.Id,
            cs => cs.SecondaryTickers ?? []
        );

        foreach (var (accession, cusips) in scheduleCusipsByAccession)
        {
            var targets = new HashSet<CusipTarget>();
            foreach (var cusip in cusips)
            {
                if (cusipMapping.TryGetValue(cusip, out var target))
                    targets.Add(target);
            }
            context.ScheduleAccessionTargets[accession] = targets;
        }

        return CusipMappingOutcome.Mapped;
    }

    /// <summary>
    /// Loads how big each mapped issuer is, so a position can be checked against the company it
    /// claims to be part of (see <see cref="ImpossiblePositionGuard"/>). One query over the stocks
    /// this data set actually references.
    /// </summary>
    private static async Task<Dictionary<Guid, IssuerSize>> LoadIssuerSizes(
        EquityIssuerRepository stockRepo,
        List<Guid> stockIds,
        CancellationToken cancellationToken
    )
    {
        var sizes = await stockRepo
            .GetAll()
            .Where(cs => stockIds.Contains(cs.Id) && cs.Presentation != null)
            .Select(cs => new
            {
                cs.Id,
                SharesOutStanding = UsEquityDirectory.MainLine(cs).Security.SharesOutstanding,
                MarketCapitalization = UsEquityDirectory.DollarMarketCapitalization(cs),
            })
            .ToListAsync(cancellationToken);

        return sizes.ToDictionary(
            s => s.Id,
            s => new IssuerSize(s.SharesOutStanding, s.MarketCapitalization)
        );
    }

    /// <summary>
    /// Pre-fetches the stored closing prices for all (stock, reportDate) pairs in this dataset.
    /// Holdings without an available price will be marked as ValuePending during import.
    /// </summary>
    private async Task BuildPriceMap(ImportContext context, CancellationToken cancellationToken)
    {
        var reportDates = new HashSet<DateOnly>();
        foreach (var submission in context.Submissions.Values)
        {
            if (TryParseDateOnly(submission.PeriodOfReport, out var date))
                reportDates.Add(date);
        }

        var listings = context.CusipMapping.Values.Distinct().ToList();

        var requests = reportDates
            .SelectMany(date =>
                listings.Select(listing => (listing.CommonStockId, listing.ListedTicker, date))
            )
            .ToList();

        context.StockPrices = await _stockPriceProvider.GetClosingPrices(
            requests,
            cancellationToken
        );

        _logger.LogDebug(
            "Read stored closing prices for {Found}/{Requested} (stock, date) pairs",
            context.StockPrices.Count,
            requests.Count
        );
    }

    /// <summary>
    /// Pre-fetches every split for the stocks in this data set. Stored prices are on today's
    /// post-split basis, so an as-filed share count has to be restated by these before it can be
    /// multiplied into a dollar value — see <see cref="HoldingValueBasis"/> for why, and for what
    /// happens while a split is still awaiting its price adjustment.
    /// </summary>
    private async Task BuildSplitMap(ImportContext context, CancellationToken cancellationToken)
    {
        var stockIds = context.CusipMapping.Values.Select(t => t.CommonStockId).Distinct().ToList();

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        var splits = await StockSplitQueries
            .EffectiveForIssuers(dbContext, stockIds, DateOnly.FromDateTime(DateTime.UtcNow))
            .ToListAsync(cancellationToken);

        context.StockSplits = splits
            .GroupBy(s => s.EquityIssuerId)
            .ToDictionary(g => g.Key, g => g.ToList());
        context.RegisteredSeriesByTicker = await RegisteredSeriesTickers.Load(
            dbContext,
            splits,
            cancellationToken
        );

        _logger.LogDebug(
            "Loaded {Splits} split(s) across {Stocks} stock(s) for share-basis restatement",
            splits.Count,
            context.StockSplits.Count
        );
    }

    // Reports how the values this import derived compared with the values the filers themselves
    // reported. Advisory: a gross disagreement means a basis is wrong somewhere (a split we never
    // captured, a depositary ratio we do not model), and naming the securities makes it something
    // an operator can chase rather than a number that only trends.
    private void LogValueBasisAudit(ImportContext context)
    {
        var audit = context.ValueBasisAudit;
        if (audit.Disagreed == 0)
        {
            _logger.LogInformation(
                "Value basis check: {Compared} common-stock position(s) compared against their filed value, none disagreeing beyond {Multiple}x. Options (tallied apart — filers often report the premium, not the notional we derive): {OptionDisagreed} of {OptionCompared} apart",
                audit.Compared,
                ValueBasisAudit.DisagreementMultiple,
                audit.OptionDisagreed,
                audit.OptionCompared
            );
            return;
        }

        _logger.LogWarning(
            "Value basis check: {Disagreed} of {Compared} common-stock position(s) disagree with their filed value by more than {Multiple}x. Options (tallied apart — filers often report the premium, not the notional we derive): {OptionDisagreed} of {OptionCompared} apart. Samples: {Samples}",
            audit.Disagreed,
            audit.Compared,
            ValueBasisAudit.DisagreementMultiple,
            audit.OptionDisagreed,
            audit.OptionCompared,
            string.Join(
                "; ",
                audit.Samples.Select(s =>
                    $"{s.Cusip}@{s.ReportDate:yyyy-MM-dd} {s.Shares} sh derived {s.DerivedValue} vs filed {s.FiledValue}"
                )
            )
        );
    }

    // Notes one position the import could not attach to a tracked stock, so the gap is countable
    // instead of vanishing into a skip counter. Accumulated in memory and written once per data
    // set by FlushUnmappedCusips.
    private static void RecordUnmappedCusip(
        ImportContext context,
        Dictionary<string, string> row,
        string cusip,
        string accession,
        SubmissionRow submission
    )
    {
        if (string.IsNullOrWhiteSpace(cusip))
            return;

        // One filing reporting a security across several otherManager legs is ONE position we
        // failed to map, not several. Counting raw rows inflates both the position count and the
        // dollars the queue ranks on — the tracked lane collapses those legs in AddOrMergeHolding,
        // so the untracked lane has to collapse them too or the two are not comparable. Rows for
        // an accession arrive contiguously, so remembering only the current filing's CUSIPs is
        // enough and keeps this bounded.
        if (!string.Equals(context.UnmappedCusipAccession, accession, StringComparison.Ordinal))
        {
            context.UnmappedCusipAccession = accession;
            context.UnmappedCusipsSeenInAccession.Clear();
        }

        if (!context.UnmappedCusipsSeenInAccession.Add(cusip))
            return;

        if (!TryParseDateOnly(submission.PeriodOfReport, out var reportDate))
            return;

        TryParseDateOnly(submission.FilingDate, out var filingDate);
        var filed = ParseLong(GetValue(row, "VALUE"));
        var filedDollars = filed > 0 ? FiledValueScale.ToDollars(filed, filingDate) : 0m;

        var key = (cusip, reportDate);
        if (!context.UnmappedCusips.TryGetValue(key, out var tally))
        {
            tally = new UnmappedCusipTally();
            context.UnmappedCusips[key] = tally;
        }

        tally.Add(GetValue(row, "NAMEOFISSUER"), filedDollars);
    }

    // Writes this import's unmapped identifiers into the queue without destroying what other
    // imports contributed. One report date's filings are spread across SEVERAL data sets — the
    // filing windows straddle quarter boundaries, and amendments land months later — so deleting
    // a whole report-date slice here let the last data set processed wipe every other one's rows:
    // Scion's $13.1M Bruker preferred vanished behind a later data set's $3.3M sighting of the
    // same identifier. Instead, each import replaces only the (CUSIP, quarter) keys it actually
    // saw, and clears rows whose identifier it can now resolve — that is how a newly-added alias
    // empties its backlog from the queue on the forced re-import, since a mapped CUSIP appears in
    // no tally. A key seen by two data sets keeps the most recent import's figures (a floor, not a
    // census); the queue ranks leads by materiality, so surviving with a floor beats vanishing.
    private async Task FlushUnmappedCusips(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var reportDates = new HashSet<DateOnly>();
        foreach (var submission in context.Submissions.Values)
        {
            if (TryParseDateOnly(submission.PeriodOfReport, out var date))
                reportDates.Add(date);
        }

        if (reportDates.Count == 0)
            return;

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        var dates = reportDates.ToList();

        // Identifiers this import resolved are no longer gaps anywhere in the covered window,
        // whichever data set recorded them.
        var mappedCusips = context.CusipMapping.Keys.ToList();
        var cleared =
            mappedCusips.Count == 0
                ? 0
                : await dbContext
                    .Set<UnmappedCusip>()
                    .Where(u => dates.Contains(u.ReportDate) && mappedCusips.Contains(u.Cusip))
                    .ExecuteDeleteAsync(cancellationToken);

        if (context.UnmappedCusips.Count == 0)
        {
            if (cleared > 0)
            {
                _logger.LogInformation(
                    "Cleared {Cleared} parked CUSIP row(s) whose identifier now resolves",
                    cleared
                );
            }
            return;
        }

        // Update-or-insert per key the import saw; rows for keys only other data sets saw are
        // untouched. The candidate load is bounded by this import's own distinct CUSIPs.
        var tallyCusips = context.UnmappedCusips.Keys.Select(key => key.Cusip).Distinct().ToList();
        var existingByKey = (
            await dbContext
                .Set<UnmappedCusip>()
                .Where(u => dates.Contains(u.ReportDate) && tallyCusips.Contains(u.Cusip))
                .ToListAsync(cancellationToken)
        ).ToDictionary(u => (u.Cusip, u.ReportDate));

        foreach (var ((cusip, reportDate), tally) in context.UnmappedCusips)
        {
            if (existingByKey.TryGetValue((cusip, reportDate), out var existing))
            {
                existing.IssuerName = tally.IssuerName.TruncateToFit(MaxIssuerNameLength);
                existing.Positions = tally.Positions;
                existing.FiledValue = tally.FiledValue;
                existing.CreationTime = DateTime.UtcNow;
                continue;
            }

            dbContext
                .Set<UnmappedCusip>()
                .Add(
                    new UnmappedCusip
                    {
                        Cusip = cusip,
                        ReportDate = reportDate,
                        IssuerName = tally.IssuerName.TruncateToFit(MaxIssuerNameLength),
                        Positions = tally.Positions,
                        FiledValue = tally.FiledValue,
                    }
                );
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Parked {Count} unmapped CUSIP(s) carrying {Total:N0} filed dollars; cleared {Cleared} now-resolved row(s). Largest: {Largest}",
            context.UnmappedCusips.Count,
            context.UnmappedCusips.Values.Sum(t => (decimal)t.FiledValue),
            cleared,
            string.Join(
                ", ",
                context
                    .UnmappedCusips.OrderByDescending(pair => pair.Value.FiledValue)
                    .Take(5)
                    .Select(pair =>
                        $"{pair.Key.Cusip} ({pair.Value.IssuerName}) {pair.Value.FiledValue:N0}"
                    )
            )
        );
    }

    private async Task UpsertInstitutionalHolders(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var cikToHolderId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);

        using var scope = _scopeFactory.CreateScope();
        var holderRepo = scope.ServiceProvider.GetRequiredService<InstitutionalHolderRepository>();

        var allCiks = context
            .Submissions.Values.Where(s => !string.IsNullOrEmpty(s.Cik))
            .Select(s => s.Cik)
            .Distinct()
            .ToList();

        var existingHolders = await holderRepo.GetByCiks(allCiks, cancellationToken);
        foreach (var holder in existingHolders)
        {
            cikToHolderId[holder.Cik] = holder.Id;
        }

        var latestStoredReportDates = await holderRepo.GetLatest13FReportDates(
            existingHolders.Select(holder => holder.Id).ToList(),
            cancellationToken
        );
        RefreshExistingHolderConfidentialTreatment(
            context,
            existingHolders,
            latestStoredReportDates
        );
        CreateMissingHolders(context, existingHolders, holderRepo, cikToHolderId);
        // After creation, so a new holder's numbers come from its newest report, not the first row seen.
        RefreshHolderIdentityNumbers(context, existingHolders, latestStoredReportDates);

        await holderRepo.SaveChanges();

        _logger.LogDebug("Upserted {Count} institutional holders", cikToHolderId.Count);
        context.CikToHolderId = cikToHolderId;
    }

    // Refresh the identity numbers (13F file number, CRD, SEC file number) from each filer's newest
    // 13F report in this import, unless a stored 13F covers a later quarter, so an oldest-first replay
    // never moves them backward. A blank keeps a known number (HolderIdentityNumbers).
    internal static void RefreshHolderIdentityNumbers(
        ImportContext context,
        List<InstitutionalHolder> holders,
        IReadOnlyDictionary<Guid, DateOnly> latestStoredReportDates
    )
    {
        var latestByCik = BuildLatestReportByCanonicalCik(context);

        foreach (var holder in holders)
        {
            var canonicalCik = CikNormalizer.Canonicalize(holder.Cik);
            if (canonicalCik == null || !latestByCik.TryGetValue(canonicalCik, out var submission))
                continue;
            if (submission.FormType.ToHoldingsFilingType() != FilingType.Form13F)
                continue;
            if (!context.CoverPages.TryGetValue(submission.AccessionNumber, out var coverPage))
                continue;
            TryParseDateOnly(submission.PeriodOfReport, out var period);
            if (
                latestStoredReportDates.TryGetValue(holder.Id, out var storedPeriod)
                && storedPeriod > period
            )
                continue;

            context.CoverPageOtherManagers.TryGetValue(
                submission.AccessionNumber,
                out var coverManagers
            );
            coverManagers ??= [];
            holder.Form13FFileNumber = ClampLength(
                HolderIdentityNumbers.Resolve(
                    coverPage.Form13FFileNumber,
                    holder.Form13FFileNumber,
                    coverManagers.Select(manager => manager.Form13FFileNumber)
                ),
                32
            );
            holder.CrdNumber = ClampLength(
                HolderIdentityNumbers.Resolve(
                    coverPage.CrdNumber,
                    holder.CrdNumber,
                    coverManagers.Select(manager => manager.CrdNumber)
                ),
                32
            );
            holder.SecFileNumber = ClampLength(
                HolderIdentityNumbers.Resolve(
                    coverPage.SecFileNumber,
                    holder.SecFileNumber,
                    coverManagers.Select(manager => manager.SecFileNumber)
                ),
                32
            );
            holder.IdentityAccession = submission.AccessionNumber;
        }
    }

    // Refresh the confidential-treatment flag on holders we already track from their newest report
    // in this import, unless a stored 13F covers a later quarter.
    internal void RefreshExistingHolderConfidentialTreatment(
        ImportContext context,
        List<InstitutionalHolder> existingHolders,
        IReadOnlyDictionary<Guid, DateOnly> latestStoredReportDates
    )
    {
        var omittedByCanonicalCik = BuildLatestReportConfidentialOmission(context);

        foreach (var holder in existingHolders)
        {
            var canonicalCik = CikNormalizer.Canonicalize(holder.Cik);
            if (
                canonicalCik == null
                || !omittedByCanonicalCik.TryGetValue(canonicalCik, out var report)
            )
                continue;
            if (
                latestStoredReportDates.TryGetValue(holder.Id, out var storedPeriod)
                && storedPeriod > report.Period
            )
                continue;
            holder.ConfidentialTreatmentRequested = report.Omitted;
        }
    }

    // Whether each filer's newest report (latest original or RESTATEMENT for the newest period) omits
    // confidential positions, by canonical CIK; a NEW HOLDINGS amendment only adds what it discloses.
    internal static Dictionary<
        string,
        (DateOnly Period, bool Omitted)
    > BuildLatestReportConfidentialOmission(ImportContext context)
    {
        var latestByCik = BuildLatestReportByCanonicalCik(context);

        var omittedByCik = new Dictionary<string, (DateOnly Period, bool Omitted)>(
            StringComparer.Ordinal
        );
        foreach (var (canonicalCik, submission) in latestByCik)
        {
            if (
                context.ConfidentialOmittedByAccession.TryGetValue(
                    submission.AccessionNumber,
                    out var omitted
                )
            )
            {
                TryParseDateOnly(submission.PeriodOfReport, out var period);
                omittedByCik[canonicalCik] = (period, omitted);
            }
        }

        return omittedByCik;
    }

    // Each filer's newest report by canonical CIK: the latest original or RESTATEMENT for the newest
    // period; a NEW HOLDINGS amendment only adds what it discloses, so it never speaks for the book.
    internal static Dictionary<string, SubmissionRow> BuildLatestReportByCanonicalCik(
        ImportContext context
    )
    {
        var latestByCik = new Dictionary<string, SubmissionRow>(StringComparer.Ordinal);
        foreach (var submission in context.Submissions.Values)
        {
            var canonicalCik = CikNormalizer.Canonicalize(submission.Cik);
            if (canonicalCik == null || IsNewHoldingsAmendment(submission.AccessionNumber, context))
                continue;
            if (
                !latestByCik.TryGetValue(canonicalCik, out var current)
                || CompareByPeriodThenFilingDate(submission, current) > 0
            )
            {
                latestByCik[canonicalCik] = submission;
            }
        }
        return latestByCik;
    }

    internal static int CompareByPeriodThenFilingDate(SubmissionRow left, SubmissionRow right)
    {
        TryParseDateOnly(left.PeriodOfReport, out var leftPeriod);
        TryParseDateOnly(right.PeriodOfReport, out var rightPeriod);
        var byPeriod = leftPeriod.CompareTo(rightPeriod);
        return byPeriod != 0 ? byPeriod : CompareByFilingDateThenAccession(left, right);
    }

    // The most recently filed submission per CIK — same ordering contract as
    // DeduplicateSubmissions (parsed FilingDate, accession breaks same-day ties).
    internal static Dictionary<string, SubmissionRow> BuildLatestSubmissionByCik(
        IEnumerable<SubmissionRow> submissions
    )
    {
        var latestByCik = new Dictionary<string, SubmissionRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var submission in submissions)
        {
            if (string.IsNullOrEmpty(submission.Cik))
                continue;
            if (
                !latestByCik.TryGetValue(submission.Cik, out var current)
                || CompareByFilingDateThenAccession(submission, current) > 0
            )
            {
                latestByCik[submission.Cik] = submission;
            }
        }
        return latestByCik;
    }

    internal static int CompareByFilingDateThenAccession(SubmissionRow left, SubmissionRow right)
    {
        TryParseDateOnly(left.FilingDate, out var leftDate);
        TryParseDateOnly(right.FilingDate, out var rightDate);
        var byDate = leftDate.CompareTo(rightDate);
        return byDate != 0
            ? byDate
            : string.CompareOrdinal(left.AccessionNumber, right.AccessionNumber);
    }

    // Submissions whose CIK has no holder row yet become new InstitutionalHolder
    // records populated from the cover page where available.
    internal void CreateMissingHolders(
        ImportContext context,
        List<InstitutionalHolder> existingHolders,
        InstitutionalHolderRepository holderRepo,
        Dictionary<string, Guid> cikToHolderId
    )
    {
        var existingByCik = existingHolders.ToDictionary(
            holder => holder.Cik,
            StringComparer.Ordinal
        );
        var omittedByCanonicalCik = BuildLatestReportConfidentialOmission(context);

        foreach (var submission in context.Submissions.Values)
        {
            if (string.IsNullOrEmpty(submission.Cik))
                continue;

            existingByCik.TryGetValue(submission.Cik, out var existingHolder);
            if (existingHolder == null)
            {
                var alternateCik = InstitutionalHolderRepository.AlternateCikSpelling(
                    submission.Cik
                );
                if (alternateCik != null)
                    existingByCik.TryGetValue(alternateCik, out existingHolder);
            }
            if (existingHolder != null)
            {
                cikToHolderId[submission.Cik] = existingHolder.Id;
                continue;
            }

            context.CoverPages.TryGetValue(submission.AccessionNumber, out var coverPage);
            var canonicalCik = CikNormalizer.Canonicalize(submission.Cik);
            var confidentialOmitted =
                canonicalCik != null
                && omittedByCanonicalCik.TryGetValue(canonicalCik, out var report)
                && report.Omitted;

            // Cover-page strings are unbounded in the source TSV/XML; one over-length
            // value rejects the whole batch flush (22001) and discards the filing's
            // rows, so each is clamped to its column bound.
            var holder = new InstitutionalHolder
            {
                Cik = submission.Cik,
                Name = ClampLength(coverPage?.CompanyName, 512),
                City = ClampLength(coverPage?.City, 128),
                StateOrCountry = ClampLength(coverPage?.StateOrCountry, 64),
                Form13FFileNumber = ClampLength(coverPage?.Form13FFileNumber, 32),
                CrdNumber = ClampLength(coverPage?.CrdNumber, 32),
                SecFileNumber = ClampLength(coverPage?.SecFileNumber, 32),
                ConfidentialTreatmentRequested = confidentialOmitted,
            };

            holderRepo.Add(holder);
            cikToHolderId[submission.Cik] = holder.Id;
            existingHolders.Add(holder);
            existingByCik[holder.Cik] = holder;
        }
    }

    // Truncates a parsed string to its destination column bound. The cover page is
    // free text; a value past the bound is malformed, and storing the prefix beats
    // losing the filer's whole batch to a 22001 abort.
    internal static string ClampLength(string value, int maxLength) =>
        value.TruncateToFit(maxLength);

    private async Task ParseOtherManagers(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var entry = FindEntry(context.Archive, "OTHERMANAGER2.tsv");
        if (entry == null)
        {
            _logger.LogInformation("OTHERMANAGER2.tsv not found, skipping other-manager parsing");
            return;
        }

        var managers = new Dictionary<string, Dictionary<int, OtherManagerIdentity>>(
            StringComparer.OrdinalIgnoreCase
        );
        await foreach (var row in context.TsvParser.ParseEntry(entry))
        {
            if (
                !TryParseOtherManagerRow(
                    row,
                    context.Submissions,
                    out var accession,
                    out var seq,
                    out var identity
                )
            )
                continue;

            if (!managers.TryGetValue(accession, out var seqMap))
            {
                seqMap = [];
                managers[accession] = seqMap;
            }

            seqMap[seq] = identity;
        }

        context.OtherManagers = managers;
        _logger.LogDebug("Parsed other-manager mappings for {Count} filings", managers.Count);
    }

    /// <summary>
    /// Parses OTHERMANAGER.tsv — the cover page's list of managers who report FOR the filer, the
    /// opposite edge to the summary page's list. Absent from archives built before this lane
    /// existed (and from the Schedule 13D/G synthetic archive), so a missing entry is normal.
    /// </summary>
    private async Task ParseOtherManagerCoverList(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var entry = FindEntry(context.Archive, "OTHERMANAGER.tsv");
        if (entry == null)
        {
            _logger.LogInformation(
                "OTHERMANAGER.tsv not found, skipping cover-page other-manager parsing"
            );
            return;
        }

        // Ordered by the SEC's surrogate key where present so the stored ordinal follows filed
        // order rather than however the archive happened to stream. Rows without one keep their
        // file position, which is the same order for every archive seen so far.
        var ordered = new Dictionary<string, List<(long Sort, OtherManagerIdentity Identity)>>(
            StringComparer.OrdinalIgnoreCase
        );
        var position = 0L;
        await foreach (var row in context.TsvParser.ParseEntry(entry))
        {
            position++;
            var accession = GetValue(row, AccessionNumberColumn);
            if (string.IsNullOrEmpty(accession) || !context.Submissions.ContainsKey(accession))
                continue;

            var name = GetValue(row, "NAME");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var sort = ParseNullableLong(GetValue(row, "OTHERMANAGER_SK")) ?? position;
            if (!ordered.TryGetValue(accession, out var list))
            {
                list = [];
                ordered[accession] = list;
            }

            list.Add((sort, BuildOtherManagerIdentity(row, name)));
        }

        context.CoverPageOtherManagers = ordered.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(item => item.Sort).Select(item => item.Identity).ToList(),
            StringComparer.OrdinalIgnoreCase
        );
        _logger.LogDebug(
            "Parsed cover-page other-manager lists for {Count} filings",
            context.CoverPageOtherManagers.Count
        );
    }

    private bool TryParseOtherManagerRow(
        Dictionary<string, string> row,
        Dictionary<string, SubmissionRow> submissions,
        out string accession,
        out int seq,
        out OtherManagerIdentity identity
    )
    {
        seq = 0;
        identity = null;

        accession = GetValue(row, AccessionNumberColumn);
        if (string.IsNullOrEmpty(accession) || !submissions.ContainsKey(accession))
            return false;

        var seqStr = GetValue(row, "SEQUENCENUMBER");
        if (!int.TryParse(seqStr, out seq))
        {
            _logger.LogDebug(
                "Failed to parse sequence number '{SeqStr}' in OTHERMANAGER2.tsv",
                seqStr
            );
            return false;
        }

        var name = GetValue(row, "NAME");
        if (string.IsNullOrWhiteSpace(name))
            return false;

        identity = BuildOtherManagerIdentity(row, name);
        return true;
    }

    /// <summary>
    /// Reads a manager's filed identifiers off an other-manager row. Every identifier column is
    /// optional at the source and absent entirely from archives written before this lane existed,
    /// so each read tolerates a missing column and yields null rather than failing the row — the
    /// name alone still makes a usable, if unlinkable, entry.
    /// </summary>
    private static OtherManagerIdentity BuildOtherManagerIdentity(
        Dictionary<string, string> row,
        string name
    )
    {
        return new OtherManagerIdentity(
            ClampLength(name, 256),
            NormalizeCik(GetValue(row, "CIK")),
            ClampLength(NormalizeIdentifier(GetValue(row, "FORM13FFILENUMBER")), 32),
            ClampLength(NormalizeIdentifier(GetValue(row, "CRDNUMBER")), 32),
            ClampLength(NormalizeIdentifier(GetValue(row, "SECFILENUMBER")), 32)
        );
    }

    /// <summary>
    /// Persists both other-manager lists for every 13F accession this import covers, replacing
    /// whatever those accessions held before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The delete spans every 13F accession in the import, not only the ones that produced rows,
    /// so a filing that no longer declares a manager has its stale list cleared rather than kept
    /// forever. Accessions outside the import are left alone on purpose: a "new holdings"
    /// amendment merges without deleting, so a holder's quarter can span several accessions and
    /// the positions still carrying an older one need its list to resolve. Sweeping orphans the
    /// way the filing summaries do would strand exactly those positions.
    /// </para>
    /// <para>
    /// Restricted to Form 13F because the Schedule 13D/G lane shares this pipeline and ships a
    /// header-only OTHERMANAGER2.tsv — without the filter a 13D/G import would delete a 13F
    /// filing's managers and write nothing back.
    /// </para>
    /// <para>
    /// The write is an upsert on the (accession, direction, sequence) key followed by a stale-row
    /// delete, in that order, so a portal read never catches an accession's list empty
    /// mid-replace. The bulk and realtime importers run in the same process and can flush the
    /// same accession concurrently; the unique index makes that interleave converge on one copy
    /// instead of accumulating duplicates. A crash between the two statements leaves stale rows,
    /// not duplicates, and the re-import heals them — a data set is only marked processed once
    /// the whole import returns.
    /// </para>
    /// <para>
    /// One asymmetry is accepted: a RESTATEMENT amendment re-homes the original filing's
    /// positions under the amendment's accession, so the original's rows here become unreachable
    /// and are never deleted (nothing joins to them). They are small, and sweeping them would
    /// need the very orphan scan that breaks the NEW-HOLDINGS case above.
    /// </para>
    /// </remarks>
    private async Task FlushFilingOtherManagers(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var accessions = context
            .Submissions.Values.Where(s => s.FormType.ToHoldingsFilingType() == FilingType.Form13F)
            .Select(s => s.AccessionNumber)
            .ToList();
        if (accessions.Count == 0)
            return;

        var rows = new List<FilingOtherManager>();
        foreach (var accession in accessions)
        {
            if (context.OtherManagers.TryGetValue(accession, out var seqMap))
            {
                foreach (var (sequence, identity) in seqMap)
                {
                    rows.Add(
                        BuildFilingOtherManager(
                            accession,
                            OtherManagerDirection.IncludedInReport,
                            sequence,
                            identity
                        )
                    );
                }
            }

            if (!context.CoverPageOtherManagers.TryGetValue(accession, out var coverList))
                continue;

            // The cover page files no sequence numbers, so the stored ordinal is positional. It
            // orders the list and keeps the column non-null; nothing points at it.
            for (var index = 0; index < coverList.Count; index++)
            {
                rows.Add(
                    BuildFilingOtherManager(
                        accession,
                        OtherManagerDirection.ReportsForFiler,
                        index + 1,
                        coverList[index]
                    )
                );
            }
        }

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        // Dedupe within the batch on the upsert key: a malformed filing repeating a sequence
        // would otherwise make ON CONFLICT touch the same row twice and abort the statement.
        var deduped = rows.GroupBy(r => (r.AccessionNumber, r.Direction, r.SequenceNumber))
            .Select(g => g.First())
            .ToList();

        if (deduped.Count > 0)
        {
            await dbContext
                .Set<FilingOtherManager>()
                .UpsertRange(deduped)
                .On(m => new
                {
                    m.AccessionNumber,
                    m.Direction,
                    m.SequenceNumber,
                })
                .WhenMatched(
                    (existing, incoming) =>
                        new FilingOtherManager
                        {
                            Cik = incoming.Cik,
                            Form13FFileNumber = incoming.Form13FFileNumber,
                            CrdNumber = incoming.CrdNumber,
                            SecFileNumber = incoming.SecFileNumber,
                            Name = incoming.Name,
                            CreationTime = incoming.CreationTime,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Rows a covered accession no longer declares. Compared in memory: the survivor set is
        // this import's own rows, and the candidate load is bounded by the covered accessions.
        var keep = deduped
            .Select(r => (r.AccessionNumber, r.Direction, r.SequenceNumber))
            .ToHashSet();
        var existingRows = await dbContext
            .Set<FilingOtherManager>()
            .Where(m => accessions.Contains(m.AccessionNumber))
            .Select(m => new
            {
                m.Id,
                m.AccessionNumber,
                m.Direction,
                m.SequenceNumber,
            })
            .ToListAsync(cancellationToken);
        var staleIds = existingRows
            .Where(m => !keep.Contains((m.AccessionNumber, m.Direction, m.SequenceNumber)))
            .Select(m => m.Id)
            .ToList();
        var removed =
            staleIds.Count == 0
                ? 0
                : await dbContext
                    .Set<FilingOtherManager>()
                    .Where(m => staleIds.Contains(m.Id))
                    .ExecuteDeleteAsync(cancellationToken);

        _logger.Log(
            removed > 0 ? LogLevel.Information : LogLevel.Debug,
            "Stored {Count} other-manager row(s) across {Filings} filing(s), removing {Removed} stale row(s)",
            deduped.Count,
            accessions.Count,
            removed
        );
    }

    private static FilingOtherManager BuildFilingOtherManager(
        string accession,
        OtherManagerDirection direction,
        int sequenceNumber,
        OtherManagerIdentity identity
    )
    {
        return new FilingOtherManager
        {
            AccessionNumber = ClampLength(accession, 32),
            Direction = direction,
            SequenceNumber = sequenceNumber,
            Cik = ClampLength(identity.Cik, 16),
            Form13FFileNumber = identity.Form13FFileNumber,
            CrdNumber = identity.CrdNumber,
            SecFileNumber = identity.SecFileNumber,
            Name = identity.Name,
        };
    }

    private async Task HandleAmendment(
        EquiblesFinancialDbContext dbContext,
        string accession,
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        if (
            !TryResolveAmendmentTarget(
                accession,
                context.Submissions[accession],
                context,
                out var holderId,
                out var reportDate,
                out var filingType
            ) || IsNewHoldingsAmendment(accession, context)
        )
            return;
        var existing = dbContext
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.InstitutionalHolderId == holderId
                && h.ReportDate == reportDate
                && h.FilingType == filingType
            );
        var deleted = 0;
        if (filingType == FilingType.Form13F)
        {
            // A stale zero restatement must never erase a strictly later filing's rows, even when
            // late-position enforcement is off or recovery re-applies the restatement out of order.
            if (
                (
                    EnforcesLatePositions
                    || context.ConfirmedZeroRestatement?.AccessionNumber == accession
                ) && TryParseDateOnly(context.Submissions[accession].FilingDate, out var filed)
            )
                existing = existing.Where(h =>
                    h.FilingDate < filed
                    || (h.FilingDate == filed && string.Compare(h.AccessionNumber, accession) <= 0)
                );
            deleted = await existing.ExecuteDeleteAsync(cancellationToken);
        }
        else if (context.ScheduleAccessionTargets.TryGetValue(accession, out var targets))
            foreach (var target in targets)
                deleted += await existing
                    .Where(h =>
                        h.EquityIssuerId == target.CommonStockId
                        && h.ListedTicker == target.ListedTicker
                    )
                    .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
            _logger.LogInformation(
                "Deleted {Count} {FilingType} holdings for RESTATEMENT amendment {Accession}",
                deleted,
                filingType,
                accession
            );
    }

    internal static bool IsNewHoldingsAmendment(string accession, ImportContext context)
    {
        return context.CoverPages != null
            && context.CoverPages.TryGetValue(accession, out var coverPage)
            && string.Equals(
                coverPage.AmendmentType,
                "NEW HOLDINGS",
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static bool TryResolveAmendmentTarget(
        string accession,
        SubmissionRow submission,
        ImportContext context,
        out Guid holderId,
        out DateOnly reportDate,
        out FilingType filingType
    )
    {
        holderId = default;
        reportDate = default;
        // The form the amendment restates — the delete is scoped to this so a
        // Schedule 13D/G amendment never deletes a 13F-HR portfolio (or vice
        // versa) sharing the same (holder, quarter). Defaults to 13F for an
        // unrecognised form so behaviour matches the historical 13F-only path.
        filingType = FilingType.Form13F;

        if (!context.CoverPages.TryGetValue(accession, out var coverPage))
            return false;
        if (!string.Equals(coverPage.IsAmendment, "Y", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(submission.Cik))
            return false;
        if (!context.CikToHolderId.TryGetValue(submission.Cik, out holderId))
            return false;
        if (!TryParseDateOnly(submission.PeriodOfReport, out reportDate))
            return false;

        filingType = submission.FormType.ToHoldingsFilingType() ?? FilingType.Form13F;
        return true;
    }

    private async Task<HoldingsStreamResult> StreamAndInsertHoldings(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var infoTableEntry = FindEntry(context.Archive, "INFOTABLE.tsv");
        var bufferedRows = new List<BufferedHoldingRow>();
        var totalInserted = 0;
        var totalSkipped = 0;
        var totalDuplicates = 0;
        var totalPending = 0;
        var conflictedAccessions = new List<string>();
        var vacatedDates = new HashSet<DateOnly>();
        var skippedStaleParent = false;
        string currentAccession = null;

        // Each pass contains at most one filing per manager/report/form book. SEC's
        // physical TSV order is not amendment order; bases must commit before additions.
        // Re-reading the compressed entry keeps memory bounded to one filing.
        var books = context
            .Submissions.Values.GroupBy(submission => new
            {
                Cik = CikNormalizer.Canonicalize(submission.Cik),
                ReportDate = TryParseDateOnly(submission.PeriodOfReport, out var date)
                    ? date
                    : DateOnly.MinValue,
                FilingType = submission.FormType.ToHoldingsFilingType(),
            })
            .Select(group =>
                group
                    .OrderBy(
                        submission => submission,
                        Comparer<SubmissionRow>.Create(CompareByFilingDateThenAccession)
                    )
                    .Select(submission => submission.AccessionNumber)
                    .ToList()
            )
            .ToList();
        // A recorded filing stays as stored only while every earlier filing of its book did too:
        // an unrecorded original flushed after its recorded restatement would undo it.
        if (context.Checkpoint is { } checkpoint)
            context.Checkpoint = checkpoint with
            {
                Committed = books
                    .SelectMany(book => book.TakeWhile(checkpoint.Committed.Contains))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase),
            };
        var passes = books
            .SelectMany(book =>
                book.Select((accession, index) => (Accession: accession, Pass: index))
            )
            .GroupBy(item => item.Pass)
            .OrderBy(group => group.Key)
            .Select(group =>
                group.Select(item => item.Accession).ToHashSet(StringComparer.OrdinalIgnoreCase)
            );
        foreach (var pass in passes)
        {
            currentAccession = null;
            // Empty and non-empty accessions share the same metadata-order pass.
            foreach (var emptyAccession in pass.Except(context.InfoTableAccessions))
            {
                var flushed = await RepairMergeAndFlush(
                    emptyAccession,
                    [],
                    context,
                    cancellationToken
                );
                skippedStaleParent |= flushed.SkippedStaleParent;
                vacatedDates.UnionWith(flushed.VacatedDates);
                if (flushed.Conflicted)
                    conflictedAccessions.Add(emptyAccession);
            }

            await foreach (var row in context.TsvParser.ParseEntry(infoTableEntry))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var accession = GetValue(row, AccessionNumberColumn);
                if (!pass.Contains(accession))
                    continue;

                // Flush at the accession boundary, not at a fixed row count. Every
                // row sharing an upsert key inside one filing lives in that filing's
                // INFOTABLE section (a holder splits a position across otherManager
                // codes so the same security can appear several times with rows
                // scattered hundreds apart). FlushBatch's WhenMatched clause
                // REPLACES — so if a key's rows fall in different flushes, only
                // the last one's sum survives. SEC orders the bulk INFOTABLE by
                // INFOTABLE_SK and the realtime archive by XML element order, so
                // a single accession's rows are always contiguous; flushing only
                // when the accession changes guarantees both the per-filing
                // share-count repair and the in-memory aggregation see the whole
                // filing before any UPSERT for its keys runs.
                if (
                    currentAccession != null
                    && accession != currentAccession
                    && context.Submissions.ContainsKey(currentAccession)
                )
                {
                    var flushed = await RepairMergeAndFlush(
                        currentAccession,
                        bufferedRows,
                        context,
                        cancellationToken
                    );
                    totalInserted += flushed.Inserted;
                    totalDuplicates += flushed.Duplicates;
                    totalPending += flushed.Pending;
                    skippedStaleParent |= flushed.SkippedStaleParent;
                    vacatedDates.UnionWith(flushed.VacatedDates);
                    if (flushed.Conflicted)
                        conflictedAccessions.Add(currentAccession);
                    bufferedRows.Clear();
                }
                currentAccession = accession;

                // The explicit-zero source rows prove an empty book; they are not securities.
                if (accession == context.ConfirmedZeroRestatement?.AccessionNumber)
                    continue;

                if (!context.Submissions.TryGetValue(accession, out var submission))
                    continue;

                var cusip = GetValue(row, "CUSIP");
                if (!context.CusipMapping.TryGetValue(cusip, out var target))
                {
                    totalSkipped++;
                    RecordUnmappedCusip(context, row, cusip, accession, submission);
                    continue;
                }

                if (!context.CikToHolderId.TryGetValue(submission.Cik, out var holderId))
                    continue;

                TryParseDateOnly(submission.FilingDate, out var filingDate);
                TryParseDateOnly(submission.PeriodOfReport, out var reportDate);

                var (holding, managerEntry, _, reportedValue) = ParseHoldingRow(
                    row,
                    accession,
                    cusip,
                    target,
                    holderId,
                    filingDate,
                    reportDate,
                    context
                );
                bufferedRows.Add(
                    new BufferedHoldingRow
                    {
                        Holding = holding,
                        ManagerEntry = managerEntry,
                        ReportedValue = reportedValue,
                        Source = context.WatchedIssuers.Contains(holding.EquityIssuerId)
                            ? LateSourcePart.Read(row, context)
                            : null,
                    }
                );
            }

            if (currentAccession != null && context.Submissions.ContainsKey(currentAccession))
            {
                var flushed = await RepairMergeAndFlush(
                    currentAccession,
                    bufferedRows,
                    context,
                    cancellationToken
                );
                totalInserted += flushed.Inserted;
                totalDuplicates += flushed.Duplicates;
                totalPending += flushed.Pending;
                skippedStaleParent |= flushed.SkippedStaleParent;
                vacatedDates.UnionWith(flushed.VacatedDates);
                if (flushed.Conflicted)
                    conflictedAccessions.Add(currentAccession);
                bufferedRows.Clear();
            }
        }

        _logger.LogInformation(
            "Import complete. Inserted: {Inserted}, Skipped (untracked): {Skipped}, Duplicates: {Duplicates}, Pending price: {Pending}, Conflicted filings: {Conflicted}",
            totalInserted,
            totalSkipped,
            totalDuplicates,
            totalPending,
            conflictedAccessions.Count
        );

        LogValueBasisAudit(context);
        await FlushUnmappedCusips(context, cancellationToken);

        return new HoldingsStreamResult(
            totalInserted,
            skippedStaleParent,
            conflictedAccessions,
            vacatedDates.OrderBy(date => date).ToList()
        );
    }

    private readonly record struct HoldingsStreamResult(
        int Inserted,
        bool SkippedStaleParent,
        IReadOnlyList<string> ConflictedAccessions,
        IReadOnlyList<DateOnly> VacatedDates
    );

    // Runs the per-filing share-count repair over one accession's buffered rows,
    // merges them by upsert key, and flushes the batch. Repair must happen here —
    // after the whole filing is buffered, before any row merges — because the
    // duplicated-column signal is a property of the filing, not of a single row.
    private async Task<(
        int Inserted,
        int Duplicates,
        int Pending,
        bool SkippedStaleParent,
        bool Conflicted,
        IReadOnlyList<DateOnly> VacatedDates
    )> RepairMergeAndFlush(
        string accession,
        List<BufferedHoldingRow> bufferedRows,
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        // An interrupted import of this archive already committed the filing.
        if (context.Checkpoint?.Committed.Contains(accession) == true)
            return (0, 0, 0, false, false, []);

        // Preserve source identity before repair can remove an unpriceable source leg.
        // Identity-only copies also validate groups with no surviving writable rows.
        var identityRows = bufferedRows
            .Select(row => row.Holding)
            .GroupBy(BuildHoldingKey)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var row = group.First();
                    return new InstitutionalHolding
                    {
                        EquityIssuerId = row.EquityIssuerId,
                        InstitutionalHolderId = row.InstitutionalHolderId,
                        ReportDate = row.ReportDate,
                        ShareType = row.ShareType,
                        OptionType = row.OptionType,
                        FilingType = row.FilingType,
                        ListedTicker = row.ListedTicker,
                        Cusip = row.Cusip,
                    };
                }
            );
        var sourceCusips = bufferedRows
            .Select(row => row.Holding)
            .GroupBy(BuildHoldingKey)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.Cusip).ToHashSet(StringComparer.OrdinalIgnoreCase)
            );
        var late = Separate(bufferedRows, context);
        var splitBasisCorrections = await RepairSource(
            accession,
            bufferedRows,
            late,
            context,
            cancellationToken
        );

        var holdingsMap = new Dictionary<string, InstitutionalHolding>();
        var duplicates = 0;
        var pending = 0;

        foreach (var row in bufferedRows)
        {
            if (AddOrMergeHolding(holdingsMap, row.Holding, row.ManagerEntry))
            {
                if (row.Holding.ValuePending)
                    pending++;
            }
            else
            {
                duplicates++;
            }
        }

        HoldingsFlushResult flushResult;
        try
        {
            flushResult = await HoldingsBatchPacer.Complete(
                FlushBatch(
                    holdingsMap.Values.ToList(),
                    late,
                    identityRows,
                    sourceCusips,
                    accession,
                    splitBasisCorrections,
                    context,
                    cancellationToken
                ),
                static result => result.Inserted > 0,
                context.BatchPause,
                cancellationToken
            );
        }
        catch (HoldingObservationConflictException conflict)
        {
            // FlushBatch owns its scope and transaction, so this batch is already rolled back and
            // nothing partial was written. A conflicted identity never resolves itself on a retry,
            // so failing the whole data set would abandon every other filing in it for good — the
            // refusal is scoped to the one filing instead, and named so it can be repaired.
            _logger.LogError(
                conflict,
                "Filing {Accession} skipped — its positions cannot be told apart under their "
                    + "retained identities. {Conflict}",
                accession,
                conflict.Message
            );
            return (0, duplicates, pending, false, true, []);
        }

        return (
            flushResult.Inserted,
            duplicates,
            pending,
            flushResult.SkippedStaleParent,
            false,
            flushResult.VacatedDates ?? []
        );
    }

    // A duplicated or swapped share-count column is a property of the filing, never of one row,
    // so both repairs read the whole buffered table before any row merges; a zeroed count is
    // repaired per row, before a merge can add it to a filed count of the same position.
    internal static List<SplitBasisCorrection> RepairFiling(
        string accession,
        List<BufferedHoldingRow> bufferedRows,
        ImportContext context,
        ILogger logger,
        SplitBasisInputs splitBasisInputs = null
    )
    {
        var duplicated = Corrupt13FShareCountRepairer.IsSuspect(bufferedRows);
        var swapped =
            !duplicated
            && Swapped13FColumnRepairer.IsSuspect(
                bufferedRows,
                holding => FilingBasisPrice(holding, context)
            );
        // Both columns are diagnosed over the whole filing. A suspect old count cannot
        // validate itself with a price-derived repair, or pass untested without a price.
        if (context.Watches.Count != 0)
        {
            foreach (var row in bufferedRows.Where(row => row.IsLateNumber))
                row.UnreliableCount =
                    (duplicated && Corrupt13FShareCountRepairer.IsDuplicatedRow(row))
                    || (
                        swapped
                        && Swapped13FColumnRepairer.NeedsSwap(
                            row,
                            holding => FilingBasisPrice(holding, context)
                        )
                    );
            bufferedRows.RemoveAll(row => row.IsLateNumber);
        }
        if (duplicated)
        {
            var outcome = Corrupt13FShareCountRepairer.Repair(
                bufferedRows,
                holding => FilingBasisPrice(holding, context),
                row => Revalue(row, context)
            );
            logger.LogWarning(
                "Filing {Accession} duplicates its value column into the share-count column; "
                    + "recovered {Repaired} row(s) from the filed value, dropped {Dropped} unrepairable row(s)",
                accession,
                outcome.RepairedRows,
                outcome.DroppedRows
            );
        }
        else if (swapped)
        {
            var repaired = Swapped13FColumnRepairer.Repair(
                bufferedRows,
                holding => FilingBasisPrice(holding, context),
                row => Revalue(row, context)
            );
            logger.LogWarning(
                "Filing {Accession} swaps its share-count and value columns; swapped {Repaired} row(s) back",
                accession,
                repaired
            );
        }

        // Rows the corrupt and swapped repairs never touch: their share column holds zero.
        var zeroedRepaired = Zeroed13FShareCountRepairer.Repair(
            bufferedRows,
            holding => FilingBasisPrice(holding, context),
            row => Revalue(row, context)
        );
        if (zeroedRepaired > 0)
        {
            logger.LogWarning(
                "Filing {Accession} leaves the share count at zero and states it in voting "
                    + "authority; recovered {Repaired} row(s) from the voting total",
                accession,
                zeroedRepaired
            );
        }

        // Per position, on the figures the filing-level repairs left: a filer can state one
        // position on a straddled split's later basis and every other on the report date's.
        var corrections = SplitBasisShareCountRepairer.Repair(
            bufferedRows,
            BuildHoldingKey,
            holding => SplitBasisStraddle(holding, context),
            holding => FilingBasisPrice(holding, context),
            splitBasisInputs ?? SplitBasisInputs.None,
            row => Revalue(row, context)
        );
        if (corrections.Count > 0)
        {
            logger.LogWarning(
                "Filing {Accession} states {Positions} position(s) on a later split's basis; "
                    + "rebased {Shares} share count(s) and {Values} filed value(s)",
                accession,
                corrections.Count,
                corrections.Count(c => c.Kind == SplitBasisShareCountRepairer.Kind.PostSplitShares),
                corrections.Count(c => c.Kind == SplitBasisShareCountRepairer.Kind.PostSplitValue)
            );
        }
        return corrections;
    }

    // The ratio of the splits between a position's report date and its filing, on its own series.
    private static decimal? SplitBasisStraddle(
        InstitutionalHolding holding,
        ImportContext context
    ) =>
        SplitBasisShareCountRepairer.StraddledFactor(
            holding.ReportDate,
            holding.FilingDate,
            asOf => ShareCountFactorAt(holding.EquityIssuerId, holding.ListedTicker, asOf, context)
        );

    private static decimal? ShareCountFactorAt(
        Guid commonStockId,
        string listedTicker,
        DateOnly asOf,
        ImportContext context
    )
    {
        context.StockSplits.TryGetValue(commonStockId, out var splits);
        context.PrimaryTickers.TryGetValue(commonStockId, out var primaryTicker);
        context.SecondaryTickers.TryGetValue(commonStockId, out var secondaryTickers);
        context.RegisteredSeriesByTicker.TryGetValue(commonStockId, out var seriesByTicker);
        return HoldingValueBasis.TryResolveShareCountFactor(
            asOf,
            splits,
            listedTicker,
            primaryTicker,
            secondaryTickers,
            out var shareCountFactor,
            seriesByTicker
        )
            ? shareCountFactor
            : null;
    }

    /// <summary>
    /// The stored data the split-basis repair needs for the positions of one filing whose figures
    /// sit on a straddled split's later basis: whether the quarter's other holders confirm its
    /// price basis, and the holder's nearest other quarter. A filing with no such position costs no
    /// query.
    /// </summary>
    private async Task<SplitBasisInputs> LoadSplitBasisInputs(
        string accession,
        List<BufferedHoldingRow> bufferedRows,
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var candidates = new List<(InstitutionalHolding Position, decimal Factor, decimal Price)>();
        foreach (
            var position in bufferedRows
                .Where(row => !row.IsLateNumber)
                .Select(row => row.Holding)
                .Where(SplitBasisShareCountRepairer.MayClassify)
                .GroupBy(BuildHoldingKey)
        )
        {
            var first = position.First();
            if (
                SplitBasisStraddle(first, context) is { } factor
                && FilingBasisPrice(first, context) is { } price
                && SplitBasisShareCountRepairer.PositionTotals(position)
                    is (var shares, var filedValue)
                && SplitBasisShareCountRepairer.OffByTheRatio(shares, filedValue, price, factor)
            )
                candidates.Add((first, factor, price));
        }
        if (candidates.Count == 0)
            return SplitBasisInputs.None;

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var corroborated = new List<InstitutionalHolding>();
        foreach (
            var quarter in candidates.GroupBy(candidate =>
                (
                    candidate.Position.EquityIssuerId,
                    candidate.Position.ListedTicker,
                    candidate.Position.ReportDate
                )
            )
        )
        {
            // Only a confirmed basis is remembered: holders still being imported can confirm it later.
            if (!context.CorroboratedSplitBasisQuarters.Contains(quarter.Key))
            {
                var (issuerId, listedTicker, reportDate) = quarter.Key;
                var others = await dbContext
                    .Set<InstitutionalHolding>()
                    .AsNoTracking()
                    .ValuedSharePositionsOfListedSeries(issuerId, listedTicker, reportDate)
                    .Where(h => h.AccessionNumber != accession)
                    .ToListAsync(cancellationToken);
                var (_, factor, price) = quarter.First();
                if (
                    !SplitBasisShareCountRepairer.PriceBasisCorroborated(
                        others.Select(h => (h.Shares, h.FiledValue ?? 0L)),
                        price,
                        factor
                    )
                )
                    continue;
                context.CorroboratedSplitBasisQuarters.Add(quarter.Key);
            }
            corroborated.AddRange(quarter.Select(candidate => candidate.Position));
        }
        if (corroborated.Count == 0)
            return SplitBasisInputs.None;

        var holderIds = corroborated.Select(h => h.InstitutionalHolderId).Distinct().ToList();
        var issuerIds = corroborated.Select(h => h.EquityIssuerId).Distinct().ToList();
        var window = SplitBasisShareCountRepairer.NeighbourWindowDays;
        var from = corroborated.Min(h => h.ReportDate).AddDays(-window);
        var to = corroborated.Max(h => h.ReportDate).AddDays(window);
        // The filing's own rows stored under another quarter carry the same late figures, so they
        // cannot stand as the holder's neighbour.
        var stored = await dbContext
            .Set<InstitutionalHolding>()
            .AsNoTracking()
            .Where(h =>
                holderIds.Contains(h.InstitutionalHolderId)
                && issuerIds.Contains(h.EquityIssuerId)
                && h.ReportDate >= from
                && h.ReportDate <= to
                && h.AccessionNumber != accession
                && h.FilingType == FilingType.Form13F
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
            )
            .Select(h => new
            {
                h.InstitutionalHolderId,
                h.EquityIssuerId,
                h.ListedTicker,
                h.ReportDate,
                h.Shares,
            })
            .ToListAsync(cancellationToken);

        var neighbours = new Dictionary<string, long>();
        foreach (var candidate in corroborated)
        {
            var neighbour = SplitBasisNeighbour(
                candidate,
                stored
                    .Where(h =>
                        h.InstitutionalHolderId == candidate.InstitutionalHolderId
                        && h.EquityIssuerId == candidate.EquityIssuerId
                        && string.Equals(
                            h.ListedTicker ?? "",
                            candidate.ListedTicker ?? "",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    .Select(h => (h.ReportDate, h.Shares)),
                context
            );
            if (neighbour is { } shares)
                neighbours[BuildHoldingKey(candidate)] = shares;
        }
        return new SplitBasisInputs(neighbours, corroborated.Select(BuildHoldingKey).ToHashSet());
    }

    // The holder's nearest stored quarter of one position, on the position's report-date basis.
    internal static long? SplitBasisNeighbour(
        InstitutionalHolding position,
        IEnumerable<(DateOnly ReportDate, long Shares)> storedQuarters,
        ImportContext context
    ) =>
        SplitBasisShareCountRepairer.NearestNeighbour(
            position.ReportDate,
            storedQuarters,
            asOf =>
                ShareCountFactorAt(position.EquityIssuerId, position.ListedTicker, asOf, context)
        );

    // Re-derives a repaired row from its corrected share count and filed dollars.
    private static void Revalue(BufferedHoldingRow row, ImportContext context)
    {
        var holding = row.Holding;
        var valuation = ValuePosition(
            holding.Shares,
            holding.ShareType,
            holding.FiledValue,
            holding.EquityIssuerId,
            holding.ListedTicker,
            holding.ReportDate,
            context
        );
        holding.Value = valuation.Value;
        holding.ValuePending = valuation.ValuePending;
        holding.ValueUnavailable = valuation.ValueUnavailable;
        holding.ValueSource = valuation.ValueSource;
        row.ManagerEntry.Value = valuation.Value;
    }

    // Buffers a parsed row by its upsert key. A 13F holder can split one security
    // across several otherManager codes, so the same key recurs within a filing;
    // those rows accumulate into the in-memory position rather than overwriting it.
    // Returns true when the row started a new position, false when it merged into
    // an existing buffered one.
    private static bool AddOrMergeHolding(
        Dictionary<string, InstitutionalHolding> holdingsMap,
        InstitutionalHolding holding,
        HoldingManagerEntry managerEntry
    )
    {
        var uniqueKey = BuildHoldingKey(holding);
        if (holdingsMap.TryGetValue(uniqueKey, out var existing))
        {
            existing.Shares += holding.Shares;
            existing.Value += holding.Value;
            // The filed value has to accumulate with the value it is there to audit. A filer that
            // splits one position across otherManager codes files a value per leg, so keeping only
            // the first leg's figure leaves the merged row claiming a fraction of what was filed —
            // and every such position then reads as a gross derived-vs-filed disagreement that is
            // really an artefact of this merge.
            existing.FiledValue =
                existing.FiledValue is null && holding.FiledValue is null
                    ? null
                    : (existing.FiledValue ?? 0) + (holding.FiledValue ?? 0);
            existing.VotingAuthSole += holding.VotingAuthSole;
            existing.VotingAuthShared += holding.VotingAuthShared;
            existing.VotingAuthNone += holding.VotingAuthNone;
            // One unpriceable leg makes the merged position unpriceable: the surviving legs would
            // otherwise sum to a value that silently omits part of the holding.
            existing.ValueUnavailable |= holding.ValueUnavailable;
            // Likewise one filed-value leg makes the merged figure partly filed: keeping the
            // Derived label would present the mixed sum as a clean derivation — and expose it to
            // the implausible-derivation reset, which must never touch a filer's own figure.
            if (holding.ValueSource == ValueSource.Filed)
            {
                existing.ValueSource = ValueSource.Filed;
            }
            existing.ManagerEntries.Add(managerEntry);
            return false;
        }

        holding.ManagerEntries.Add(managerEntry);
        holdingsMap[uniqueKey] = holding;
        return true;
    }

    private static (
        InstitutionalHolding Holding,
        HoldingManagerEntry ManagerEntry,
        bool ValuePending,
        long ReportedValue
    ) ParseHoldingRow(
        Dictionary<string, string> row,
        string accession,
        string cusip,
        CusipTarget target,
        Guid holderId,
        DateOnly filingDate,
        DateOnly reportDate,
        ImportContext context
    )
    {
        var commonStockId = target.CommonStockId;
        var shareType = ParseShareType(GetValue(row, "SSHPRNAMTTYPE"));
        var optionType = ParseOptionType(GetValue(row, "PUTCALL"));

        var isAmendment =
            context.CoverPages.TryGetValue(accession, out var cp)
            && string.Equals(cp.IsAmendment, "Y", StringComparison.OrdinalIgnoreCase);

        long ParseLongField(string field) => ParseLong(GetValue(row, field));

        var shares = ParseLongField("SSHPRNAMT");
        // Keep filed value for audit and fallback; principal-denominated positions use it
        // directly because their quantity cannot be multiplied by an equity share price.
        var reportedValue = ParseLongField("VALUE");
        var votingAuthSole = ParseLongField("VOTING_AUTH_SOLE");
        var votingAuthShared = ParseLongField("VOTING_AUTH_SHARED");
        var votingAuthNone = ParseLongField("VOTING_AUTH_NONE");

        // Pre-2023 filings report value in thousands, so the filed figure is only comparable to
        // the derived one after being scaled by its own era.
        var filedDollars =
            reportedValue > 0 ? FiledValueScale.ToDollars(reportedValue, filingDate) : 0m;
        var filedValue =
            filedDollars > 0 && filedDollars <= long.MaxValue ? (long?)filedDollars : null;

        var valuation = ValuePosition(
            shares,
            shareType,
            filedValue,
            commonStockId,
            target.ListedTicker,
            reportDate,
            context
        );
        if (shareType == ShareType.Shares && valuation.Derived > 0 && filedValue.HasValue)
        {
            context.ValueBasisAudit.Record(
                cusip,
                reportDate,
                shares,
                valuation.Derived,
                filedValue.Value,
                isOption: optionType != null
            );
        }
        var value = valuation.Value;
        var valuePending = valuation.ValuePending;
        var valueUnavailable = valuation.ValueUnavailable;
        var valueSource = valuation.ValueSource;

        var (otherManagerNumber, sharedManagerNumbers) = ParseOtherManagerAttribution(
            GetValue(row, "OTHERMANAGER")
        );
        var discretion = ParseInvestmentDiscretion(GetValue(row, "INVESTMENTDISCRETION"));

        // The filing type follows the submission's form (13F-HR vs Schedule
        // 13D/13G); fall back to 13F if the submission is somehow missing. The
        // percent-of-class column is only present on the 13D/13G archive — it is
        // absent (null) for 13F INFOTABLE rows.
        var filingType =
            context.Submissions != null
            && context.Submissions.TryGetValue(accession, out var submission)
                ? submission.FormType.ToHoldingsFilingType() ?? FilingType.Form13F
                : FilingType.Form13F;
        var percentOfClass = ParseNullableDecimal(GetValue(row, "PERCENTOFCLASS"));

        var managerEntry = new HoldingManagerEntry
        {
            ManagerNumber = otherManagerNumber,
            SharedManagerNumbers = sharedManagerNumbers,
            ManagerName = ResolveManagerName(context, accession, otherManagerNumber),
            Shares = shares,
            Value = value,
            InvestmentDiscretion = discretion,
        };

        var holding = new InstitutionalHolding
        {
            InstitutionalHolderId = holderId,
            EquityIssuerId = commonStockId,
            FilingDate = filingDate,
            ReportDate = reportDate,
            Value = value,
            FiledValue = filedValue,
            Shares = shares,
            ShareType = shareType,
            OptionType = optionType,
            InvestmentDiscretion = discretion,
            FilingType = filingType,
            PercentOfClass = percentOfClass,
            VotingAuthSole = votingAuthSole,
            VotingAuthShared = votingAuthShared,
            VotingAuthNone = votingAuthNone,
            TitleOfClass = GetValue(row, "TITLEOFCLASS"),
            Cusip = cusip,
            ListedTicker = target.ListedTicker,
            AccessionNumber = accession,
            IsAmendment = isAmendment,
            ValueUnavailable = valueUnavailable,
            ValuePending = valuePending,
            ValueSource = valueSource,
        };

        return (holding, managerEntry, valuePending, reportedValue);
    }

    // One position's published valuation: shares restated onto the price series' basis times the
    // close, guarded against implausible closes, impossible sizes and gross disagreement with the
    // filed figure. Derived is the shares x close figure before the filed figure can replace it.
    private readonly record struct PositionValuation(
        long Value,
        long Derived,
        bool ValuePending,
        bool ValueUnavailable,
        ValueSource ValueSource
    );

    private static PositionValuation ValuePosition(
        long shares,
        ShareType shareType,
        long? filedValue,
        Guid commonStockId,
        string listedTicker,
        DateOnly reportDate,
        ImportContext context
    )
    {
        var canValue = TryPriceBasis(
            commonStockId,
            listedTicker,
            reportDate,
            context,
            out var closePrice,
            out var shareCountFactor,
            out var basisKnown
        );

        // shares comes from filer-controlled SSHPRNAMT; an oversized count makes the decimal
        // product exceed Int64, so range-check before the cast (mirrors Filing13DGXmlParser)
        // instead of throwing OverflowException and aborting the whole filing's import.
        var product =
            shareType == ShareType.Principal ? 0m : shares * shareCountFactor * closePrice;
        var value =
            canValue && product >= long.MinValue && product <= long.MaxValue ? (long)product : 0L;
        var valuePending = !canValue;

        // A count bigger than the whole issuer is not a position we can price: the shares are in
        // different units from the price (a depositary-share issuer whose filer reports the
        // underlying ordinary shares), and multiplying them together states a holding worth many
        // times the company. Keep the filer's share count, withhold the valuation, and stop the
        // repricing lane from re-deriving the same wrong figure later.
        var issuerSize =
            context.IssuerSizes != null
            && context.IssuerSizes.TryGetValue(commonStockId, out var size)
                ? size
                : null;
        // Shares outstanding is today's figure, so the comparison needs today's count: an as-filed
        // count from before a reverse split is inflated by the ratio and would read as impossible
        // when it is only old. With the basis unknown there is nothing to compare against, and the
        // row is already pending rather than unpriceable.
        var valueUnavailable =
            issuerSize != null
            && basisKnown
            && ImpossiblePositionGuard.ExceedsTheIssuer(
                SplitAdjustment.AdjustShareCount(shares, shareCountFactor),
                issuerSize.SharesOutstanding,
                issuerSize.MarketCapitalization
            );
        if (valueUnavailable)
        {
            value = 0L;
            valuePending = false;
        }

        var derived = value;

        // A derivation grossly above the filer's own figure is a basis error (a depositary ratio,
        // a split the series never captured) — the value basis audit measures it; this acts on it.
        // Publish the filed figure instead of the wrong derivation — unless the disagreement is
        // the ~1,000× signature of a filer still reporting thousands, where the filed figure is
        // the wrong one and the derivation stands.
        var valueSource = ValueSource.Derived;
        if (HoldingValueSanityGuard.ShouldPublishFiledInsteadOfDerived(value, shares, filedValue))
        {
            value = filedValue.Value;
            valueSource = ValueSource.Filed;
        }

        // PRN states a principal amount, never a share quantity compatible with an equity price.
        // Preserve the source quantity and publish only the filing's own monetary value.
        if (shareType == ShareType.Principal)
        {
            value = filedValue ?? 0L;
            valuePending = false;
            valueUnavailable = !filedValue.HasValue;
            valueSource = filedValue.HasValue ? ValueSource.Filed : ValueSource.Derived;
        }

        return new PositionValuation(value, derived, valuePending, valueUnavailable, valueSource);
    }

    // The stored close and the factor restating an as-filed count onto its basis; false when no
    // honest price exists. basisKnown is reported apart, since the size check needs it unpriced.
    private static bool TryPriceBasis(
        Guid commonStockId,
        string listedTicker,
        DateOnly reportDate,
        ImportContext context,
        out decimal closePrice,
        out decimal shareCountFactor,
        out bool basisKnown
    )
    {
        var hasPrice = context.StockPrices.TryGetValue(
            (commonStockId, listedTicker, reportDate),
            out closePrice
        );
        // The count is quoted as of the report date while the stored price is on today's
        // post-split basis, so the count has to be restated before the two are multiplied. While a
        // captured split is still awaiting its price adjustment the series straddles both bases and
        // no honest value exists — the row stays pending for the repricing lane. For a SECONDARY
        // listing the factor must come from that class's own splits; see HoldingValueBasis for the
        // conservative rule while per-class split capture does not exist yet.
        context.StockSplits.TryGetValue(commonStockId, out var splits);
        context.PrimaryTickers.TryGetValue(commonStockId, out var primaryTicker);
        context.SecondaryTickers.TryGetValue(commonStockId, out var secondaryTickers);
        context.RegisteredSeriesByTicker.TryGetValue(commonStockId, out var seriesByTicker);
        basisKnown = HoldingValueBasis.TryResolveShareCountFactor(
            reportDate,
            splits,
            listedTicker,
            primaryTicker,
            secondaryTickers,
            out shareCountFactor,
            seriesByTicker
        );
        // An implausible close (a corrupt bar in the price series) is no price at all: deriving
        // from it once stated a $13.7T position for a $1.09M filing. The row stays pending and the
        // repricing lane values it when the series heals — or falls back to the filed value.
        return hasPrice && basisKnown && !HoldingValueSanityGuard.IsImplausibleClose(closePrice);
    }

    // A position's quarter-end price on its filing's share basis, or null when none is honest.
    internal static decimal? FilingBasisPrice(
        InstitutionalHolding holding,
        ImportContext context
    ) =>
        TryPriceBasis(
            holding.EquityIssuerId,
            holding.ListedTicker,
            holding.ReportDate,
            context,
            out var closePrice,
            out var shareCountFactor,
            out _
        )
            ? shareCountFactor * closePrice
            : null;

    private readonly record struct HoldingsFlushResult(
        int Inserted,
        bool SkippedStaleParent,
        IReadOnlyList<DateOnly> VacatedDates = null
    );

    private async Task<HoldingsFlushResult> FlushBatch(
        List<InstitutionalHolding> holdings,
        LateBatch late,
        Dictionary<string, InstitutionalHolding> identityRows,
        Dictionary<string, HashSet<string>> sourceCusips,
        string accession,
        IReadOnlyCollection<SplitBasisCorrection> splitBasisCorrections,
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var submission = context.Submissions[accession];
        if (
            string.IsNullOrWhiteSpace(submission.Cik)
            || !context.CikToHolderId.TryGetValue(submission.Cik, out var holderId)
        )
            return new HoldingsFlushResult(0, SkippedStaleParent: true);
        TryParseDateOnly(submission.PeriodOfReport, out var reportDate);
        var filingType = submission.FormType.ToHoldingsFilingType() ?? FilingType.Form13F;
        // Quarters this accession is also stored under, read before any lock so every book lock
        // is taken ascending ahead of the issuer locks, the order every other writer uses.
        var vacatedDates =
            filingType == FilingType.Form13F && context.PeriodSweptAccessions.Add(accession)
                ? await LoadDatesOutsideReportPeriod(
                    dbContext,
                    holderId,
                    accession,
                    reportDate,
                    cancellationToken
                )
                : [];
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        var bookLocks = vacatedDates
            .Append(reportDate)
            .Select(date =>
                $"holdings-book:{holderId}:{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{(int)filingType}"
            )
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH ordered_books AS MATERIALIZED (
                SELECT key FROM unnest({bookLocks}) AS books(key) ORDER BY key
            )
            SELECT pg_advisory_xact_lock(hashtextextended(key, 0)) FROM ordered_books
            """,
            cancellationToken
        );
        // Validate the stable issuer owner immediately before writing. Removing a legacy
        // directory row must not discard an otherwise valid historical position.
        var issuerIds = identityRows.Values.Select(row => row.EquityIssuerId).Distinct().ToArray();
        var existingIssuerIds = await dbContext
            .Set<EquityIssuer>()
            .Where(row => issuerIds.Contains(row.Id))
            .Select(row => row.Id)
            .ToHashSetAsync(cancellationToken);
        var safeHoldings = holdings
            .Where(row => existingIssuerIds.Contains(row.EquityIssuerId))
            .ToList();
        var skipped = identityRows.Values.Count(row =>
            !existingIssuerIds.Contains(row.EquityIssuerId)
        );
        if (skipped > 0)
        {
            _logger.LogWarning(
                "Holdings batch: skipping {Count} rows whose issuer was removed before flush",
                skipped
            );
        }
        if (skipped > 0)
            return new HoldingsFlushResult(0, SkippedStaleParent: true);
        var retainedIssuerIds = await dbContext
            .Set<InstitutionalHolding>()
            .Where(row =>
                row.InstitutionalHolderId == holderId
                && row.ReportDate == reportDate
                && row.FilingType == filingType
            )
            .Select(row => row.EquityIssuerId)
            .Distinct()
            .ToListAsync(cancellationToken);
        issuerIds = issuerIds.Concat(retainedIssuerIds).Distinct().ToArray();
        // Serialise overlapping import batches by stable issuer, including a presentation change
        // between two captures. NO KEY UPDATE remains compatible with dependent-row FK checks.
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "EquityIssuer" WHERE "Id" = ANY({issuerIds}) ORDER BY "Id" FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        var enforce = EnforcesLatePositions && filingType == FilingType.Form13F;
        await ValidateCapturedCusipMapping(
            dbContext,
            sourceCusips,
            context,
            cancellationToken,
            enforce
        );
        List<LateCusipPosition> decisions = [];
        if (enforce)
        {
            TryParseDateOnly(submission.FilingDate, out var filed);
            var book = await LatePositionBook.Read(
                dbContext,
                submission.Cik,
                reportDate,
                accession,
                cancellationToken
            );
            var replacement = book.Any(p =>
                p.IsApplied && !p.IsAddition && LatePositionBook.Later(p, filed, accession)
            );
            if (
                replacement
                || book.Any(p =>
                    p.AccessionNumber == accession
                    && p.IsApplied
                    && p.SupersededBy != null
                    && p.SupersededBy != accession
                    && p.SupersededByAddition == false
                )
            )
            {
                context.IntentionalExclusion = true;
                // The filing that replaced this one speaks for its own quarter alone.
                if (vacatedDates.Count > 0)
                {
                    await DeleteRowsOutsideReportPeriod(
                        dbContext,
                        holderId,
                        accession,
                        reportDate,
                        vacatedDates,
                        cancellationToken
                    );
                    await RefreshFilingSummaries(
                        dbContext,
                        vacatedDates.Select(date => (holderId, date, filingType)).ToHashSet(),
                        context,
                        cancellationToken
                    );
                    await MarkVacatedQuartersDirty(dbContext, vacatedDates, cancellationToken);
                }
                await RecordCommitted(dbContext, accession, context, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new HoldingsFlushResult(0, SkippedStaleParent: false, vacatedDates);
            }
            decisions = await JudgeLate(
                dbContext,
                late,
                context,
                safeHoldings,
                true,
                cancellationToken
            );
            var addition = IsNewHoldingsAmendment(accession, context);
            // An addition that published nothing cannot protect the key. Check actual owners
            // even for a live-only addition whose fully read quarter needed no evidence row.
            var affected = decisions
                .Where(p => p.IsLate)
                .Select(p => p.EquityIssuerId)
                .Concat(
                    book.Where(p =>
                            p.IsApplied
                            && (
                                p.AccessionNumber == accession
                                || (p.IsAddition && LatePositionBook.Later(p, filed, accession))
                            )
                        )
                        .Select(p => p.EquityIssuerId)
                )
                .Distinct()
                .ToList();
            if (affected.Count != 0)
            {
                await PrepareLateReplay(
                    dbContext,
                    holderId,
                    reportDate,
                    accession,
                    filed,
                    addition,
                    affected,
                    book,
                    decisions,
                    safeHoldings,
                    identityRows,
                    sourceCusips,
                    cancellationToken
                );
                context.IntentionalExclusion |= safeHoldings.Count == 0;
            }
            var published = safeHoldings
                .Where(LateWatch.Outright)
                .Select(h => h.EquityIssuerId)
                .ToHashSet();
            LatePositionBook.Store(
                dbContext,
                book,
                decisions,
                accession,
                filed,
                addition,
                published,
                true
            );
        }
        var writableKeys = safeHoldings.Select(BuildHoldingKey).ToHashSet(StringComparer.Ordinal);
        var retiredDuplicates = await PreserveStoredObservationKeys(
            dbContext,
            identityRows.Values.ToList(),
            sourceCusips,
            writableKeys,
            cancellationToken
        );
        foreach (var row in safeHoldings)
        {
            var identity = identityRows[BuildHoldingKey(row)];
            row.Cusip = identity.Cusip;
            row.ListedTicker = identity.ListedTicker;
            if (decisions.Count != 0 && row.ShareType == ShareType.Shares && row.OptionType == null)
                foreach (
                    var part in decisions.Where(p =>
                        p.EquityIssuerId == row.EquityIssuerId && p.StoredCusip == row.Cusip
                    )
                )
                    part.ListedTicker = row.ListedTicker;
        }
        if (enforce)
            await dbContext.SaveChangesAsync(cancellationToken);
        if (retiredDuplicates.Count > 0)
        {
            var retired = await dbContext
                .Set<InstitutionalHolding>()
                .Where(h => retiredDuplicates.Contains(h.Id))
                .ExecuteDeleteAsync(cancellationToken);
            _logger.LogInformation(
                "Retired {Count} superseded duplicate holding row(s) while replaying {Accession}",
                retired,
                accession
            );
        }
        if (vacatedDates.Count > 0)
            await DeleteRowsOutsideReportPeriod(
                dbContext,
                holderId,
                accession,
                reportDate,
                vacatedDates,
                cancellationToken
            );
        await HandleAmendment(dbContext, accession, context, cancellationToken);
        // A filing's rollup commits with its positions: readers take "this holder filed the
        // quarter" from either, so a rollup trailing the rows left a cached holder list keyed on
        // the rollups stale for the rest of the import. The end-of-import sync stays as the net.
        var lockedBooks = vacatedDates
            .Append(reportDate)
            .Select(date => (holderId, date, filingType))
            .ToHashSet();
        if (safeHoldings.Count == 0)
        {
            if (context.ConfirmedZeroRestatement is { } zero && zero.AccessionNumber == accession)
            {
                await StoreZeroRestatement(dbContext, zero, holderId, cancellationToken);
                // The zero rollup was either stored directly or belongs to a later filing.
                lockedBooks.Remove((holderId, reportDate, filingType));
            }
            if (lockedBooks.Count > 0)
                await RefreshFilingSummaries(dbContext, lockedBooks, context, cancellationToken);
            await MarkVacatedQuartersDirty(dbContext, vacatedDates, cancellationToken);
            await RecordCommitted(dbContext, accession, context, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new HoldingsFlushResult(0, SkippedStaleParent: false, vacatedDates);
        }

        // PostgreSQL takes a KEY SHARE lock on each issuer while checking the holding FK.
        // Bulk and realtime imports can flush overlapping stocks concurrently; one shared parent
        // order prevents the two multi-row upserts from forming a circular lock dependency.
        safeHoldings = OrderForUpsert(safeHoldings);

        var entriesByKey = new Dictionary<string, List<HoldingManagerEntry>>();
        foreach (var h in safeHoldings)
        {
            entriesByKey[BuildHoldingKey(h)] = h.ManagerEntries.ToList();
            h.ManagerEntries.Clear();
        }

        await dbContext
            .Set<InstitutionalHolding>()
            .UpsertRange(safeHoldings)
            .On(h => new
            {
                h.EquityIssuerId,
                h.InstitutionalHolderId,
                h.ReportDate,
                h.ShareType,
                h.OptionType,
                h.FilingType,
                h.ListedTicker,
            })
            .WhenMatched(
                (existing, incoming) =>
                    new InstitutionalHolding
                    {
                        Value = incoming.Value,
                        FiledValue = incoming.FiledValue,
                        Shares = incoming.Shares,
                        FilingDate = incoming.FilingDate,
                        // A re-import re-derives the value from scratch, so the previous attempt's
                        // backoff must not carry over: a row that had been given up on would
                        // otherwise be abandoned again without ever being retried.
                        ValueRetryCount = incoming.ValueRetryCount,
                        ValueLastRetryAt = incoming.ValueLastRetryAt,
                        AccessionNumber = incoming.AccessionNumber,
                        InvestmentDiscretion = incoming.InvestmentDiscretion,
                        VotingAuthSole = incoming.VotingAuthSole,
                        VotingAuthShared = incoming.VotingAuthShared,
                        VotingAuthNone = incoming.VotingAuthNone,
                        PercentOfClass = incoming.PercentOfClass,
                        TitleOfClass = incoming.TitleOfClass,
                        Cusip = incoming.Cusip,
                        IsAmendment = incoming.IsAmendment,
                        ValuePending = incoming.ValuePending,
                        ValueUnavailable = incoming.ValueUnavailable,
                        // The label must travel with the figure it describes: without it a
                        // re-import that re-derives a previously Filed row keeps the stale Filed
                        // label (shielding the new derivation from the implausible-derivation
                        // reset), and one that publishes filed over a previously derived row
                        // keeps Derived (exposing the filer's own figure to that same reset).
                        ValueSource = incoming.ValueSource,
                    }
            )
            .RunAsync(cancellationToken);

        var accessions = safeHoldings.Select(h => h.AccessionNumber).Distinct().ToList();
        var dbHoldings = await dbContext
            .Set<InstitutionalHolding>()
            .Include(h => h.ManagerEntries)
            .Where(h => accessions.Contains(h.AccessionNumber))
            .ToListAsync(cancellationToken);

        foreach (var dbHolding in dbHoldings)
        {
            if (!entriesByKey.TryGetValue(BuildHoldingKey(dbHolding), out var entries))
                continue;

            // Replacing the collection deletes every stored row and re-inserts it, and each
            // re-insert draws a fresh value from the owned type's synthetic key sequence. A
            // re-import re-derives identical attribution for almost every position it revisits,
            // so rewriting unconditionally burned roughly 45 keys per surviving row and
            // exhausted the int sequence — halting the entire lane — five months after the table
            // was created. Rewrite only when the attribution actually changed.
            if (ManagerEntriesMatch(dbHolding.ManagerEntries, entries))
                continue;

            dbHolding.ManagerEntries.Clear();
            dbHolding.ManagerEntries.AddRange(entries);
        }

        await SplitBasisCorrectionEvidence.Stage(
            dbContext,
            splitBasisCorrections,
            cancellationToken
        );
        await dbContext.SaveChangesAsync(cancellationToken);
        await RefreshFilingSummaries(dbContext, lockedBooks, context, cancellationToken);

        // Stamped last: the snapshot rows carry the drain's lease, so they must not stay locked
        // behind the position upsert.
        await MarkVacatedQuartersDirty(dbContext, vacatedDates, cancellationToken);
        if (retiredDuplicates.Count > 0 && filingType == FilingType.Form13F)
            await HoldingsRollupRefresher.MarkAumSnapshotsDirty(
                dbContext,
                [reportDate],
                cancellationToken
            );
        await RecordCommitted(dbContext, accession, context, cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);

        return new HoldingsFlushResult(
            safeHoldings.Count,
            SkippedStaleParent: skipped > 0,
            vacatedDates
        );
    }

    // Inside the accession's own transaction, so every recorded accession is a committed one.
    private static Task RecordCommitted(
        EquiblesFinancialDbContext dbContext,
        string accession,
        ImportContext context,
        CancellationToken cancellationToken
    ) =>
        context.Checkpoint is not { } checkpoint
            ? Task.CompletedTask
            : dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "ProcessedDataSetAccession" ("FileName", "AccessionNumber", "ParserVersion", "ArchiveFingerprint", "CreationTime")
                VALUES ({checkpoint.FileName}, {accession}, {checkpoint.ParserVersion}, {checkpoint.ArchiveFingerprint}, clock_timestamp())
                ON CONFLICT ("FileName", "AccessionNumber") DO NOTHING
                """,
                cancellationToken
            );

    // A filing's rows live only under its period of report; rows of this accession stored under
    // any other quarter are stale labels of this same filing.
    private static Task<List<DateOnly>> LoadDatesOutsideReportPeriod(
        EquiblesFinancialDbContext dbContext,
        Guid holderId,
        string accession,
        DateOnly reportDate,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.InstitutionalHolderId == holderId
                && h.AccessionNumber == accession
                && h.FilingType == FilingType.Form13F
                && h.ReportDate != reportDate
            )
            .Select(h => h.ReportDate)
            .Distinct()
            .OrderBy(date => date)
            .ToListAsync(cancellationToken);

    // Runs under the book locks of every vacated date; a date that appeared after the read is
    // swept by the accession's next import.
    private async Task DeleteRowsOutsideReportPeriod(
        EquiblesFinancialDbContext dbContext,
        Guid holderId,
        string accession,
        DateOnly reportDate,
        List<DateOnly> vacatedDates,
        CancellationToken cancellationToken
    )
    {
        var deleted = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.InstitutionalHolderId == holderId
                && h.AccessionNumber == accession
                && h.FilingType == FilingType.Form13F
                && vacatedDates.Contains(h.ReportDate)
            )
            .ExecuteDeleteAsync(cancellationToken);
        _logger.LogInformation(
            "Deleted {Count} row(s) of 13F {Accession} stored under {StaleDates}; its period of report is {Period}",
            deleted,
            accession,
            vacatedDates,
            reportDate
        );
    }

    private static Task MarkVacatedQuartersDirty(
        EquiblesFinancialDbContext dbContext,
        List<DateOnly> vacatedDates,
        CancellationToken cancellationToken
    ) =>
        vacatedDates.Count == 0
            ? Task.CompletedTask
            : HoldingsRollupRefresher.MarkAumSnapshotsDirty(
                dbContext,
                vacatedDates,
                cancellationToken
            );

    private static async Task StoreZeroRestatement(
        EquiblesFinancialDbContext dbContext,
        Parsed13FFiling filing,
        Guid holderId,
        CancellationToken cancellationToken
    )
    {
        // Keep an empty filing as positive evidence that the quarter was reported.
        // This write shares the position deletion's transaction and book lock.
        // A later filing already owns the book: leave its rows and rollup untouched.
        if (
            await dbContext
                .Set<InstitutionalHolding>()
                .AnyAsync(
                    h =>
                        h.InstitutionalHolderId == holderId
                        && h.ReportDate == filing.PeriodOfReport
                        && h.FilingType == FilingType.Form13F
                        && (
                            h.FilingDate > filing.FilingDate
                            || (
                                h.FilingDate == filing.FilingDate
                                && string.Compare(h.AccessionNumber, filing.AccessionNumber) > 0
                            )
                        ),
                    cancellationToken
                )
            || await dbContext
                .Set<InstitutionalFiling>()
                .AnyAsync(
                    f =>
                        f.InstitutionalHolderId == holderId
                        && f.ReportDate == filing.PeriodOfReport
                        && f.FilingType == FilingType.Form13F
                        && (
                            f.FilingDate > filing.FilingDate
                            || (
                                f.FilingDate == filing.FilingDate
                                && string.Compare(f.AccessionNumber, filing.AccessionNumber) > 0
                            )
                        ),
                    cancellationToken
                )
        )
            return;
        await dbContext
            .Set<InstitutionalFiling>()
            .Where(f =>
                f.InstitutionalHolderId == holderId
                && f.ReportDate == filing.PeriodOfReport
                && f.FilingType == FilingType.Form13F
            )
            .ExecuteDeleteAsync(cancellationToken);
        dbContext
            .Set<InstitutionalFiling>()
            .Add(
                new InstitutionalFiling
                {
                    AccessionNumber = filing.AccessionNumber,
                    InstitutionalHolderId = holderId,
                    FilingDate = filing.FilingDate,
                    ReportDate = filing.PeriodOfReport,
                    IsAmendment = true,
                    FilingType = FilingType.Form13F,
                    PositionCount = 0,
                    TotalValue = 0,
                    DeclaredPositionCount = filing.TableEntryTotal,
                    DeclaredTotalValue = 0,
                }
            );
        await dbContext.SaveChangesAsync(cancellationToken);
        await HoldingsRollupRefresher.MarkAumSnapshotsDirty(
            dbContext,
            [filing.PeriodOfReport],
            cancellationToken
        );
    }

    private static async Task ValidateCapturedCusipMapping(
        EquiblesFinancialDbContext dbContext,
        Dictionary<string, HashSet<string>> sourceGroups,
        ImportContext context,
        CancellationToken cancellationToken,
        bool enforce
    )
    {
        var sourceCusips = sourceGroups
            .Values.SelectMany(group => group)
            .Where(cusip => !string.IsNullOrWhiteSpace(cusip))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Query the database spelling captured by resolution, even when a filing spells
        // the same identifier with different casing. The dictionary matches case-insensitively.
        var cusips = context.CusipMapping.Keys.Where(sourceCusips.Contains).ToArray();
        if (cusips.Length == 0)
            return;
        // Identity writers hold the same issuer locks. Re-read after acquiring them:
        // a lock alone cannot make the mapping captured before a long archive current.
        // Never acquire the global CUSIP lock here; identity writers take it first.
        var stockRepo = new EquityIssuerRepository(dbContext);
        var claims = await CusipResolution.Load(
            stockRepo,
            stockRepo.GetAll(),
            cusips,
            cancellationToken
        );
        var current = CusipResolution.Resolve(claims, []);
        if (enforce && (claims.Aliases.Count != 0 || cusips.Any(context.Watches.ContainsKey)))
        {
            var owners = cusips
                .Select(c => context.CusipMapping[c].CommonStockId)
                .Distinct()
                .ToList();
            var now = await LateWatch.Load(dbContext, owners, cancellationToken);
            foreach (var cusip in cusips)
            {
                var captured = context.Watches.GetValueOrDefault(cusip);
                var actual = now.GetValueOrDefault(cusip);
                if (captured == null ? actual != null : !captured.Same(actual))
                    throw new LateIdentityDrift();
            }
        }
        foreach (var cusip in cusips)
            if (
                !current.TryGetValue(cusip, out var target)
                || !context.CusipMapping.TryGetValue(cusip, out var captured)
                || target != captured
            )
            {
                if (enforce)
                    throw new LateIdentityDrift();
                throw new HoldingObservationConflictException(
                    $"CUSIP {cusip} changed or lost its resolved security during import; retry with a fresh source mapping."
                );
            }
    }

    private sealed record IssuerConvergenceIdentity(
        string PresentationTicker,
        bool PresentationIdentified,
        HashSet<string> UsTickers,
        HashSet<string> ClaimedTickers
    );

    private static async Task<IssuerConvergenceIdentity> LoadIssuerConvergenceIdentity(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var info = await dbContext
            .Set<EquityIssuer>()
            .Where(issuer => issuer.Id == issuerId)
            .Select(issuer => new
            {
                PresentationTicker = issuer.Presentation != null
                    ? UsEquityDirectory.MainLine(issuer).Ticker
                    : null,
                PresentationHasSecurityCusip = issuer.Presentation != null
                    && UsEquityDirectory.MainLine(issuer).Security.Cusip != null,
                PresentationHasListingEvidence = issuer.Presentation != null
                    && dbContext
                        .Set<EquityListingCusipEvidence>()
                        .Any(evidence =>
                            evidence.EquityIssuerId == issuer.Id
                            && evidence.ListedTicker == UsEquityDirectory.MainLine(issuer).Ticker
                        ),
                UsTickers = issuer
                    .Securities.SelectMany(security => security.Listings)
                    .Where(listing => listing.MarketCountryCode == "US")
                    .Select(listing => listing.Ticker)
                    .ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (info == null)
            return new IssuerConvergenceIdentity(null, false, [], []);

        var stockRepo = new EquityIssuerRepository(dbContext);
        var own = await CusipResolution.Load(
            stockRepo,
            stockRepo.GetAll().Where(stock => stock.Id == issuerId),
            null,
            cancellationToken
        );
        var cusips = own
            .Listed.Select(claim => claim.Cusip)
            .Concat(own.Aliases.Select(claim => claim.Cusip))
            .Concat(own.Securities.Select(claim => claim.Cusip))
            .ToList();
        var claims =
            cusips.Count == 0
                ? new CusipResolution.Claims()
                : await CusipResolution.Load(
                    stockRepo,
                    stockRepo.GetAll(),
                    cusips,
                    cancellationToken
                );
        var mapping = CusipResolution.Resolve(claims, []);
        var claimedTickers = mapping
            .Values.Where(target => target.CommonStockId == issuerId && target.ListedTicker != null)
            .Select(target => target.ListedTicker)
            .ToHashSet(StringComparer.Ordinal);
        return new IssuerConvergenceIdentity(
            info.PresentationTicker,
            info.PresentationHasSecurityCusip || info.PresentationHasListingEvidence,
            info.UsTickers.ToHashSet(StringComparer.Ordinal),
            claimedTickers
        );
    }

    private static async Task<List<Guid>> PreserveStoredObservationKeys(
        EquiblesFinancialDbContext dbContext,
        List<InstitutionalHolding> incoming,
        Dictionary<string, HashSet<string>> sourceCusips,
        IReadOnlySet<string> writableKeys,
        CancellationToken cancellationToken
    )
    {
        // CUSIP is the filing's stated identity. Presentation changes cannot turn a replay of
        // that observation into a second position. Match the full position grain except for
        // its previously assigned display ticker, retaining option/principal/form distinctions.
        var keys = JsonSerializer.Serialize(
            incoming
                .Where(row => row.Cusip != null)
                .SelectMany(row =>
                    sourceCusips[BuildHoldingKey(row)]
                        .Select(cusip => new
                        {
                            row.EquityIssuerId,
                            row.InstitutionalHolderId,
                            row.ReportDate,
                            Cusip = cusip,
                            ShareType = (int)row.ShareType,
                            OptionType = (int?)row.OptionType,
                            FilingType = (int)row.FilingType,
                        })
                )
                .Distinct()
        );
        var stored = await dbContext
            .Set<InstitutionalHolding>()
            .FromSqlInterpolated(
                $"""
                SELECT h.* FROM "InstitutionalHolding" h
                JOIN jsonb_to_recordset({keys}::jsonb) AS k(
                    "EquityIssuerId" uuid, "InstitutionalHolderId" uuid, "ReportDate" date,
                    "Cusip" text, "ShareType" integer, "OptionType" integer, "FilingType" integer)
                  ON h."EquityIssuerId" = k."EquityIssuerId"
                 AND h."InstitutionalHolderId" = k."InstitutionalHolderId"
                 AND h."ReportDate" = k."ReportDate" AND h."Cusip" = k."Cusip"
                 AND h."ShareType" = k."ShareType" AND h."FilingType" = k."FilingType"
                 AND h."OptionType" IS NOT DISTINCT FROM k."OptionType"
                """
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        static object ObservationKey(InstitutionalHolding row, string cusip) =>
            new
            {
                row.EquityIssuerId,
                row.InstitutionalHolderId,
                row.ReportDate,
                Cusip = cusip,
                row.ShareType,
                row.OptionType,
                row.FilingType,
            };
        var retained = stored
            .GroupBy(row => ObservationKey(row, row.Cusip))
            .ToDictionary(group => group.Key, group => group.ToList());
        var retiredDuplicates = new List<Guid>();
        Dictionary<Guid, IssuerConvergenceIdentity> convergenceIdentities = null;
        foreach (var row in incoming)
        {
            if (row.Cusip == null)
                continue;
            var holdingKey = BuildHoldingKey(row);
            var matches = sourceCusips[holdingKey]
                .SelectMany(cusip => retained.GetValueOrDefault(ObservationKey(row, cusip)) ?? [])
                .DistinctBy(match => match.Id)
                .ToList();
            if (matches.Count == 0)
                continue;
            if (matches.Count == 1)
            {
                row.ListedTicker = matches[0].ListedTicker;
                row.Cusip = matches[0].Cusip;
                continue;
            }

            InstitutionalHolding survivor = null;
            var extras = new List<InstitutionalHolding>();
            foreach (var match in matches)
            {
                if (match.ListedTicker == null)
                    survivor = match;
                else
                    extras.Add(match);
            }

            if (
                row.ListedTicker == null
                && writableKeys.Contains(holdingKey)
                && survivor != null
                && extras.Count == matches.Count - 1
            )
            {
                convergenceIdentities ??= [];
                if (!convergenceIdentities.TryGetValue(row.EquityIssuerId, out var identity))
                {
                    identity = await LoadIssuerConvergenceIdentity(
                        dbContext,
                        row.EquityIssuerId,
                        cancellationToken
                    );
                    convergenceIdentities[row.EquityIssuerId] = identity;
                }

                // Retire only rows that stored-label convergence itself could not collapse onto
                // primary because the primary slot was already occupied by the sibling CUSIP leg.
                if (
                    extras.All(extra =>
                        string.Equals(
                            extra.ListedTicker,
                            identity.PresentationTicker,
                            StringComparison.Ordinal
                        )
                        || (
                            identity.PresentationIdentified
                            && identity.UsTickers.Contains(extra.ListedTicker)
                            && !identity.ClaimedTickers.Contains(extra.ListedTicker)
                        )
                    )
                )
                {
                    row.ListedTicker = survivor.ListedTicker;
                    row.Cusip = survivor.Cusip;
                    retiredDuplicates.AddRange(extras.Select(extra => extra.Id));
                    continue;
                }
            }

            throw new HoldingObservationConflictException(
                "The stored filing security has conflicting observation identities; replay was "
                    + $"refused. {DescribeObservation(row)}; stored display tickers: "
                    + string.Join(", ", matches.Select(DescribeTicker))
                    + "."
            );
        }
        var collision = FindRetainedIdentityCollision(incoming);
        if (collision != null)
            throw collision;
        return retiredDuplicates;
    }

    /// <summary>
    /// Returns the refusal for the first set of positions that retention has collapsed onto one
    /// upsert key, or null when every position still stands apart. Retention restores each row's
    /// stored display ticker, so it can hand two rows the same identity when one CUSIP keeps a
    /// ticker another CUSIP now claims — writing that would merge two securities into one row.
    /// </summary>
    internal static HoldingObservationConflictException FindRetainedIdentityCollision(
        List<InstitutionalHolding> incoming
    )
    {
        var collision = incoming
            .GroupBy(BuildHoldingKey)
            .FirstOrDefault(group => group.Count() > 1);
        if (collision == null)
            return null;
        return new HoldingObservationConflictException(
            "Retained observation identities would merge incoming positions; replay was "
                + $"refused. {DescribeObservation(collision.First())}; colliding positions: "
                + string.Join(
                    ", ",
                    collision.Select(row =>
                        $"CUSIP {row.Cusip ?? "(none)"} -> {DescribeTicker(row)}"
                    )
                )
                + ". One of those CUSIPs keeps a stored display ticker another now claims, so "
                + "the stored row's identity has to be corrected before this filing replays."
        );
    }

    private static string DescribeTicker(InstitutionalHolding row) =>
        row.ListedTicker ?? "(primary)";

    // Names the position grain the refusal is about. The importer only ever sees the conflict
    // once, at the moment it skips the filing, so every identifier needed to find the stored
    // rows again has to be in the message.
    private static string DescribeObservation(InstitutionalHolding row) =>
        $"Issuer {row.EquityIssuerId}, holder {row.InstitutionalHolderId}, report date "
        + $"{row.ReportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, CUSIP "
        + $"{row.Cusip ?? "(none)"}, share type {row.ShareType}, option type "
        + $"{row.OptionType?.ToString() ?? "(none)"}, filing type {row.FilingType}";

    internal static List<InstitutionalHolding> OrderForUpsert(
        IEnumerable<InstitutionalHolding> holdings
    ) =>
        holdings
            .OrderBy(holding => holding.EquityIssuerId)
            .ThenBy(holding => holding.InstitutionalHolderId)
            .ThenBy(holding => holding.ReportDate)
            .ThenBy(holding => holding.AccessionNumber, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// True when the stored attribution already says exactly what the re-parsed filing says.
    /// Stored rows come back in whatever order Postgres returns them, which need not be the
    /// order the filing was parsed in, so the two sides are compared as multisets rather than
    /// as sequences — otherwise a re-ordered read would be mistaken for a real change.
    /// </summary>
    private static bool ManagerEntriesMatch(
        List<HoldingManagerEntry> stored,
        List<HoldingManagerEntry> incoming
    )
    {
        if (stored.Count != incoming.Count)
            return false;

        var remaining = new Dictionary<ManagerEntryIdentity, int>();
        foreach (var entry in stored)
        {
            var identity = ToIdentity(entry);
            remaining[identity] = remaining.GetValueOrDefault(identity) + 1;
        }

        foreach (var entry in incoming)
        {
            var identity = ToIdentity(entry);
            if (!remaining.TryGetValue(identity, out var count) || count == 0)
                return false;

            remaining[identity] = count - 1;
        }

        return true;
    }

    private static ManagerEntryIdentity ToIdentity(HoldingManagerEntry entry) =>
        new(
            entry.ManagerNumber,
            entry.ManagerName,
            entry.SharedManagerNumbers,
            entry.Shares,
            entry.Value,
            entry.InvestmentDiscretion
        );

    /// <summary>
    /// Every persisted column of a manager entry except the synthetic key. Record-struct
    /// equality compares the names ordinally, so no culture rule can report two different
    /// attributions as the same one and suppress a write that was needed.
    /// </summary>
    private readonly record struct ManagerEntryIdentity(
        int? ManagerNumber,
        string ManagerName,
        string SharedManagerNumbers,
        long Shares,
        long Value,
        InvestmentDiscretion InvestmentDiscretion
    );

    // Recomputes the InstitutionalFiling rollup for every (holder, quarter) this
    // import touched, straight from the resulting holdings. The latest-filings feed
    // reads one indexed row per filing from this table instead of grouping the whole
    // holdings table on each request.
    //
    // The unit of consistency is (holder, report date), not accession: every filing
    // an import mutates — a fresh original, a restatement (delete + reinsert under a
    // new accession), or a "new holdings" amendment that overwrites an existing
    // position's accession — files under the submission's period, so recomputing all
    // filings for the touched (holder, quarter) pairs covers all of them in one pass.
    // Any accession that no longer has holdings (e.g. a restated original) is dropped
    // so it can't ghost the feed. Aggregates count only tracked positions — the same
    // grouping the feed used to do inline.
    private async Task SyncFilingSummaries(
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        var affected = new HashSet<(Guid HolderId, DateOnly ReportDate, FilingType FilingType)>();
        foreach (var submission in context.Submissions.Values)
        {
            if (string.IsNullOrEmpty(submission.Cik))
                continue;
            if (!context.CikToHolderId.TryGetValue(submission.Cik, out var holderId))
                continue;
            if (!TryParseDateOnly(submission.PeriodOfReport, out var reportDate))
                continue;
            if (submission.FormType.ToHoldingsFilingType() is not { } filingType)
                continue;
            affected.Add((holderId, reportDate, filingType));
        }
        if (affected.Count == 0)
            return;

        // Bound lock ownership per transaction; a bulk archive contains thousands of books.
        foreach (
            var batch in affected
                .OrderBy(book => book.HolderId)
                .ThenBy(book => book.ReportDate)
                .ThenBy(book => book.FilingType)
                .Chunk(100)
        )
            await SyncFilingSummaryBatch(context, batch.ToHashSet(), cancellationToken);
    }

    private async Task SyncFilingSummaryBatch(
        ImportContext context,
        HashSet<(Guid HolderId, DateOnly ReportDate, FilingType FilingType)> affected,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        var bookLocks = affected
            .Select(book =>
                $"holdings-book:{book.HolderId}:{book.ReportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}:{(int)book.FilingType}"
            )
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH ordered_books AS MATERIALIZED (
                SELECT key FROM unnest({bookLocks}) AS books(key) ORDER BY key
            )
            SELECT pg_advisory_xact_lock(hashtextextended(key, 0)) FROM ordered_books
            """,
            cancellationToken
        );
        var synced = await RefreshFilingSummaries(dbContext, affected, context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _logger.LogDebug(
            "Synced {Count} filing summaries across {Pairs} (holder, quarter) pair(s)",
            synced,
            affected.Count
        );
    }

    // Each touched book's per-accession rollups, derived from its stored rows, and the book's
    // rollups whose accession has no row left removed. The caller holds the books' locks and owns
    // the transaction, so a flush commits its filing's rollup with its positions.
    private static async Task<int> RefreshFilingSummaries(
        EquiblesFinancialDbContext dbContext,
        IReadOnlySet<(Guid HolderId, DateOnly ReportDate, FilingType FilingType)> affected,
        ImportContext context,
        CancellationToken cancellationToken
    )
    {
        // The two IN lists widen to a (holder × quarter) cross-product in SQL; the
        // in-memory HashSet narrows the result back to the exact pairs we touched.
        var holderIds = affected.Select(a => a.HolderId).Distinct().ToList();
        var reportDates = affected.Select(a => a.ReportDate).Distinct().ToList();
        var rows = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h =>
                holderIds.Contains(h.InstitutionalHolderId) && reportDates.Contains(h.ReportDate)
            )
            .GroupBy(h => new
            {
                h.AccessionNumber,
                h.InstitutionalHolderId,
                h.FilingDate,
                h.ReportDate,
                h.IsAmendment,
                h.FilingType,
            })
            .Select(g => new
            {
                g.Key.AccessionNumber,
                g.Key.InstitutionalHolderId,
                g.Key.FilingDate,
                g.Key.ReportDate,
                g.Key.IsAmendment,
                g.Key.FilingType,
                PositionCount = g.Count(),
                TotalValue = g.Sum(h => h.Value),
            })
            .ToListAsync(cancellationToken);
        var summaries = SummarizeFilings(
            rows.Select(r => new FilingSummaryRow(
                r.AccessionNumber,
                r.InstitutionalHolderId,
                r.FilingDate,
                r.ReportDate,
                r.IsAmendment,
                r.FilingType,
                r.PositionCount,
                r.TotalValue
            )),
            affected,
            context.SummaryPages
        );

        if (summaries.Count > 0)
        {
            await dbContext
                .Set<InstitutionalFiling>()
                .UpsertRange(summaries)
                .On(f => f.AccessionNumber)
                .WhenMatched(
                    (existing, incoming) =>
                        new InstitutionalFiling
                        {
                            InstitutionalHolderId = incoming.InstitutionalHolderId,
                            FilingDate = incoming.FilingDate,
                            ReportDate = incoming.ReportDate,
                            IsAmendment = incoming.IsAmendment,
                            FilingType = incoming.FilingType,
                            PositionCount = incoming.PositionCount,
                            TotalValue = incoming.TotalValue,
                            DeclaredPositionCount = incoming.DeclaredPositionCount,
                            DeclaredTotalValue = incoming.DeclaredTotalValue,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Within the touched (holder, quarter) pairs, any existing filing row whose
        // accession no longer has holdings (a restated original) must be removed,
        // otherwise it ghosts the feed.
        var present = summaries.Select(s => s.AccessionNumber).ToHashSet(StringComparer.Ordinal);
        var existingFilings = await dbContext
            .Set<InstitutionalFiling>()
            .Where(f =>
                holderIds.Contains(f.InstitutionalHolderId) && reportDates.Contains(f.ReportDate)
            )
            .ToListAsync(cancellationToken);
        var orphans = existingFilings
            .Where(f =>
                affected.Contains((f.InstitutionalHolderId, f.ReportDate, f.FilingType))
                && !present.Contains(f.AccessionNumber)
                && !(
                    f.FilingType == FilingType.Form13F
                    && f.IsAmendment
                    && f.PositionCount == 0
                    && f.DeclaredTotalValue == 0
                    && !summaries.Any(s =>
                        s.InstitutionalHolderId == f.InstitutionalHolderId
                        && s.ReportDate == f.ReportDate
                        && s.FilingType == FilingType.Form13F
                    )
                )
            )
            .ToList();
        if (orphans.Count > 0)
        {
            dbContext.Set<InstitutionalFiling>().RemoveRange(orphans);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return summaries.Count;
    }

    // One rollup per touched accession, in accession order, so flushes sharing filings lock
    // their rows in one order. The upsert conflicts on AccessionNumber alone, and Postgres rejects
    // a statement that touches the same conflict key twice (21000): an accession whose rows
    // disagree on grouping metadata (a mixed amendment flag, inconsistent dates) collapses to its
    // dominant variant instead of aborting the whole data set.
    internal static List<InstitutionalFiling> SummarizeFilings(
        IEnumerable<FilingSummaryRow> rows,
        IReadOnlySet<(Guid HolderId, DateOnly ReportDate, FilingType FilingType)> affected,
        IReadOnlyDictionary<string, (int? EntryTotal, long? ValueTotal)> summaryPages
    ) =>
        rows.Where(r => affected.Contains((r.InstitutionalHolderId, r.ReportDate, r.FilingType)))
            .GroupBy(r => r.AccessionNumber, StringComparer.Ordinal)
            .Select(g =>
                g.OrderByDescending(r => r.PositionCount)
                    .ThenByDescending(r => r.FilingDate)
                    .ThenByDescending(r => r.ReportDate)
                    .ThenByDescending(r => r.IsAmendment)
                    .First()
            )
            .OrderBy(r => r.AccessionNumber, StringComparer.Ordinal)
            .Select(r => new InstitutionalFiling
            {
                AccessionNumber = r.AccessionNumber,
                InstitutionalHolderId = r.InstitutionalHolderId,
                FilingDate = r.FilingDate,
                ReportDate = r.ReportDate,
                IsAmendment = r.IsAmendment,
                FilingType = r.FilingType,
                PositionCount = r.PositionCount,
                TotalValue = r.TotalValue,
                DeclaredPositionCount = summaryPages.TryGetValue(
                    r.AccessionNumber,
                    out var declared
                )
                    ? declared.EntryTotal
                    : null,
                DeclaredTotalValue = summaryPages.TryGetValue(
                    r.AccessionNumber,
                    out var declaredValue
                )
                    ? declaredValue.ValueTotal
                    : null,
            })
            .ToList();

    private static string BuildHoldingKey(
        Guid commonStockId,
        Guid institutionalHolderId,
        DateOnly reportDate,
        ShareType shareType,
        OptionType? optionType,
        FilingType filingType,
        string listedTicker
    ) =>
        $"{commonStockId}|{institutionalHolderId}|{reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}|{(int)shareType}|{optionType?.ToString() ?? ""}|{(int)filingType}|{listedTicker ?? ""}";

    internal static string BuildHoldingKey(InstitutionalHolding h) =>
        BuildHoldingKey(
            h.EquityIssuerId,
            h.InstitutionalHolderId,
            h.ReportDate,
            h.ShareType,
            h.OptionType,
            h.FilingType,
            h.ListedTicker
        );

    internal static bool IsYes(string raw) =>
        !string.IsNullOrEmpty(raw)
        && (
            raw.Equals("Y", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
            || raw == "1"
        );
}
