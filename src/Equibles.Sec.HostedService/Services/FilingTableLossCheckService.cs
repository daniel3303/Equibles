using System.Text;
using Equibles.Core.Extensions;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Compares stored filing text with the retained as-filed page, one filing at a time, and records the outcome.
/// Each record is saved by itself, so a restart resumes with the first filing not yet recorded. It fetches nothing
/// and writes nothing but its own records.
/// </summary>
public class FilingTableLossCheckService
{
    // Enough to audit any filing; a text that lost most of its tables would otherwise store megabytes of findings.
    internal const int MaxStoredFindings = 100;

    private const int MaxReasonLength = 512;

    // A filing stored longer ago than this and still not searchable is stuck, not fresh.
    internal static readonly TimeSpan FreshWindow = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerSettings FindingsFormat = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        Converters = { new StringEnumConverter() },
    };

    private readonly FilingTableLossCheckRepository _checkRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly FilingTableLossDetector _detector;
    private readonly IFileManager _fileManager;
    private readonly FilingTableLossCheckOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FilingTableLossCheckService> _logger;

    public FilingTableLossCheckService(
        FilingTableLossCheckRepository checkRepository,
        DocumentRepository documentRepository,
        FilingTableLossDetector detector,
        IFileManager fileManager,
        IOptions<FilingTableLossCheckOptions> options,
        TimeProvider timeProvider,
        ILogger<FilingTableLossCheckService> logger
    )
    {
        _checkRepository = checkRepository;
        _documentRepository = documentRepository;
        _detector = detector;
        _fileManager = fileManager;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<FilingTableLossCheckResult> CheckBatch(
        CancellationToken cancellationToken = default
    )
    {
        var result = new FilingTableLossCheckResult();
        if (_options.BatchSize <= 0)
            return result;

        var documentIds = await _checkRepository
            .GetOrderedPendingEarningsReleases(
                _options.ReportedSince,
                FilingTableLossDetector.Version,
                _options.MaxOriginalBytes
            )
            .Take(_options.BatchSize)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);

        foreach (var documentId in documentIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await FreshFilingWaits(cancellationToken))
            {
                result.Yielded = true;
                break;
            }

            switch (await Check(documentId, cancellationToken))
            {
                case FilingTableLossOutcome.Clean:
                    result.Clean++;
                    break;
                case FilingTableLossOutcome.Damaged:
                    result.Damaged++;
                    break;
                case FilingTableLossOutcome.Ambiguous:
                    result.Ambiguous++;
                    break;
                case FilingTableLossOutcome.NotCompared:
                    result.NotCompared++;
                    break;
            }
        }

        return result;
    }

    /// <summary>How many filings this detector version has recorded under each outcome, over every batch.</summary>
    public Task<Dictionary<FilingTableLossOutcome, int>> Totals(
        CancellationToken cancellationToken = default
    ) =>
        _checkRepository
            .GetByDetectorVersion(FilingTableLossDetector.Version)
            .GroupBy(check => check.Outcome)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Key, group => group.Count, cancellationToken);

    private Task<bool> FreshFilingWaits(CancellationToken cancellationToken)
    {
        var since = _timeProvider.GetUtcNow().UtcDateTime - FreshWindow;
        return _documentRepository.GetAwaitingChunksStoredSince(since).AnyAsync(cancellationToken);
    }

    // Null when the filing is gone, or lost its original, since the batch was read.
    private async Task<FilingTableLossOutcome?> Check(
        Guid documentId,
        CancellationToken cancellationToken
    )
    {
        // Untracked: the files of a batch must not stay in memory through the change tracker.
        var document = await _documentRepository
            .GetAll()
            .AsNoTracking()
            .Include(d => d.Content)
                .ThenInclude(f => f.FileContent)
            .Include(d => d.AsFiledHtmlContent)
                .ThenInclude(f => f.FileContent)
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (
            document?.Content == null
            || document.AsFiledHtmlContent == null
            || document.AsFiledHtmlContentId is not { } originalContentId
        )
            return null;

        var check = await _checkRepository
            .GetByDocumentId(documentId)
            .SingleOrDefaultAsync(cancellationToken);
        if (check == null)
        {
            check = new FilingTableLossCheck { DocumentId = documentId };
            _checkRepository.Add(check);
        }
        if (
            check.DetectorVersion != FilingTableLossDetector.Version
            || check.ContentId != document.ContentId
            || check.OriginalContentId != originalContentId
            || check.SizeLimit != null
        )
            check.Attempts = 0;
        // What kept the text in place was said of the comparison this one takes the place of.
        check.RebuildVersion = 0;
        check.RebuildAttempts = 0;
        check.Deferral = null;
        check.DeferralDetail = null;

        check.DetectorVersion = FilingTableLossDetector.Version;
        check.ContentId = document.ContentId;
        check.OriginalContentId = originalContentId;
        check.CheckedAt = _timeProvider.GetUtcNow().UtcDateTime;

        if (document.AsFiledHtmlUncompressedSize > _options.MaxOriginalBytes)
        {
            NotCompared(check, "The as-filed page is larger than the size limit.");
            check.SizeLimit = _options.MaxOriginalBytes;
            check.Attempts = FilingTableLossCheck.MaxAttempts;
        }
        else
        {
            // Saved first: a filing that ends the process would otherwise be the first of every batch for good.
            check.Attempts++;
            NotCompared(check, "The comparison did not finish.");
            await _checkRepository.SaveChanges();
            try
            {
                var report = await Compare(document);
                Record(check, report);
                // What the detector declines it declines again.
                check.Attempts =
                    report.Outcome == FilingTableLossOutcome.NotCompared
                        ? FilingTableLossCheck.MaxAttempts
                        : 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                NotCompared(check, $"{ex.GetType().Name}: {ex.Message}");
                _logger.LogWarning(
                    ex,
                    "Filing table loss check could not compare document {DocumentId} (try {Attempt}).",
                    documentId,
                    check.Attempts
                );
            }
        }

        await _checkRepository.SaveChanges();
        _checkRepository.ClearChangeTracker();
        return check.Outcome;
    }

    private async Task<FilingTableLossReport> Compare(Document document)
    {
        var text = await _fileManager.GetContent(document.Content);
        var page = await _fileManager.GetContent(document.AsFiledHtmlContent);
        if (text is not { Length: > 0 } || page is not { Length: > 0 })
            throw new InvalidDataException("The stored text or the as-filed page is empty.");

        return _detector.Compare(
            Encoding.UTF8.GetString(text),
            Encoding.UTF8.GetString(GzipCompressor.Decompress(page))
        );
    }

    private static void Record(FilingTableLossCheck check, FilingTableLossReport report)
    {
        check.Outcome = report.Outcome;
        check.Tables = report.Tables;
        check.AffectedTables = report.AffectedTables;
        check.LostFigures = report.LostFigures;
        check.LostPeriods = report.LostPeriods;
        check.LostHeadings = report.LostHeadings;
        check.LostLabels = report.LostLabels;
        check.LostScales = report.LostScales;
        check.StoredOnlyTables = report.StoredOnlyTables;
        check.StoredOnlyFigures = report.StoredOnlyFigures;
        check.StoredOnlyLines = report.StoredOnlyLines;
        check.FindingCount = report.Findings.Count;
        check.Findings =
            report.Findings.Count == 0
                ? null
                : JsonConvert.SerializeObject(
                    report.Findings.Take(MaxStoredFindings),
                    FindingsFormat
                );
        check.Reason = report.Reason?.TruncateToFit(MaxReasonLength);
        check.SizeLimit = null;
    }

    private static void NotCompared(FilingTableLossCheck check, string reason) =>
        Record(
            check,
            new FilingTableLossReport
            {
                Outcome = FilingTableLossOutcome.NotCompared,
                Reason = reason,
            }
        );
}
