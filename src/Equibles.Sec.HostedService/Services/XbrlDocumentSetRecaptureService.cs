using System.Text;
using System.Text.RegularExpressions;
using Equibles.Core.Extensions;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Finite repair. Before the envelope parser read a whole inline document set, a filing that
/// tagged its cover in the primary document and its statements in an exhibit (a 40-F, many
/// 6-Ks) kept only the cover. Each periodic filing captured before <see cref="Cutoff"/> whose
/// facts name no currency is re-read from EDGAR once; a capture that grew is replaced and
/// re-extracted. A finished re-read stamps the capture-attempt ceiling so it never qualifies
/// again. It also re-reads every filing whose inline capture is a binary document
/// (<see cref="MisreadPending"/>): the parser once took a uuencoded image or PDF that spelled
/// "&lt;IX:" for inline XBRL, so the filing kept the binary as its capture and was never marked as
/// carrying none. Retire it when <see cref="Pending"/> and <see cref="MisreadPending"/> are empty
/// in production.
/// </summary>
public partial class XbrlDocumentSetRecaptureService
{
    // Captures written after this instant come from the document-set parser.
    internal static readonly DateTime Cutoff = new(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);

    private const int MaxFileNameLength = 256;

    // The document-set re-read already stamped the shared ceiling on most binary captures, so
    // their re-read counts its tries in a band above it, which needs no reset of spent attempts
    // and which a worker still on the earlier release never selects.
    internal const int MisreadAttemptCeiling = Document.MaxXbrlCaptureAttempts * 2;

    // The first repair left wrapped PDFs and standalone instances unchanged at its ceiling.
    // Those filenames reopen for a few tries, so one failed read cannot park a binary as inline
    // XBRL, while parked failures from images stay parked.
    internal const int WrappedMisreadAttemptCeiling = MisreadAttemptCeiling + 3;
    private const string PdfExtension = ".pdf";
    private const string XmlExtension = ".xml";

    private const string EdgarArchivePrefix = "https://www.sec.gov/Archives/edgar/data/";

    private static readonly DocumentType[] PeriodicTypes =
    [
        DocumentType.TenK,
        DocumentType.TenKa,
        DocumentType.TenQ,
        DocumentType.TenQa,
        DocumentType.TwentyF,
        DocumentType.TwentyFa,
        DocumentType.FortyF,
        DocumentType.FortyFa,
        DocumentType.SixK,
        DocumentType.SixKa,
    ];

    [GeneratedRegex(
        @"/Archives/edgar/data/\d+/(\d{10}-\d{2}-\d{6})\.txt$",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex EdgarSourceUrlAccession();

    private readonly DocumentRepository _documentRepository;
    private readonly FinancialFactRepository _financialFactRepository;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly IFileManager _fileManager;
    private readonly ILogger<XbrlDocumentSetRecaptureService> _logger;
    private readonly CancellationToken _hostStopping;

    public XbrlDocumentSetRecaptureService(
        DocumentRepository documentRepository,
        FinancialFactRepository financialFactRepository,
        ISecEdgarClient secEdgarClient,
        IFileManager fileManager,
        ILogger<XbrlDocumentSetRecaptureService> logger,
        IHostApplicationLifetime hostLifetime = null
    )
    {
        _documentRepository = documentRepository;
        _financialFactRepository = financialFactRepository;
        _secEdgarClient = secEdgarClient;
        _fileManager = fileManager;
        _logger = logger;
        _hostStopping = hostLifetime?.ApplicationStopping ?? CancellationToken.None;
    }

    /// <summary>
    /// Captured inline periodic filings written before <see cref="Cutoff"/> with no fact in a
    /// three-letter currency unit; also the completion query for retiring this repair. The fact
    /// check is a first-row lookup, never NOT EXISTS: PostgreSQL misjudges the currency filter as
    /// rare and plans NOT EXISTS as a scan of the whole fact table.
    /// </summary>
    public IQueryable<Document> Pending() =>
        _documentRepository
            .GetLiveDocuments()
            .Where(d =>
                d.XbrlStatus == XbrlCaptureStatus.Captured
                && d.XbrlType == XbrlType.InlineIxbrl
                && d.XbrlContentId != null
                && d.XbrlContent.CreationTime < Cutoff
                && d.XbrlCaptureAttempts < Document.MaxXbrlCaptureAttempts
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
                )
                && _financialFactRepository
                    .GetAll()
                    .Where(fact =>
                        fact.DocumentId == d.Id
                        && fact.Unit.Length == 3
                        && fact.Unit.ToUpper() == fact.Unit
                    )
                    .Select(fact => (Guid?)fact.Id)
                    .FirstOrDefault() == null
            );

    /// <summary>
    /// EDGAR filings of any form whose stored name suggests a binary was taken for inline XBRL.
    /// The replay reads the full submission to determine what it carries.
    /// </summary>
    public IQueryable<Document> MisreadPending() =>
        _documentRepository
            .GetLiveDocuments()
            .Where(d =>
                d.XbrlStatus == XbrlCaptureStatus.Captured
                && d.XbrlType == XbrlType.InlineIxbrl
                && d.XbrlContentId != null
                && (
                    d.XbrlCaptureAttempts < MisreadAttemptCeiling
                    || (
                        d.XbrlCaptureAttempts < WrappedMisreadAttemptCeiling
                        && (
                            d.XbrlContent.Name.ToLower().EndsWith(PdfExtension)
                            || d.XbrlContent.Name.ToLower().EndsWith(XmlExtension)
                        )
                    )
                )
                && d.SourceUrl.StartsWith(EdgarArchivePrefix)
                && !d.XbrlContent.Name.ToLower().EndsWith(".htm")
                && !d.XbrlContent.Name.ToLower().EndsWith(".html")
                && !d.XbrlContent.Name.ToLower().EndsWith(".xhtml")
            );

    public async Task<XbrlDocumentSetRecaptureResult> Recapture(
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        var result = new XbrlDocumentSetRecaptureResult();
        if (batchSize <= 0)
            return result;

        // Misread periodic reports first, since they keep a foreign filer's statements unpublished.
        var batchIds = await MisreadPending()
            .OrderBy(d => PeriodicTypes.Contains(d.DocumentType) ? 0 : 1)
            .ThenByDescending(d => d.ReportingDate)
            .Take(batchSize)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        var misread = batchIds.ToHashSet();

        // Annual reports next: a cover-only 40-F or 20-F leaves its issuer without statements
        // until re-read, while the queue is mostly 6-Ks. Each query walks the date index and stops
        // at the batch instead of sorting the whole cohort.
        if (batchIds.Count < batchSize)
        {
            batchIds.AddRange(
                await Pending()
                    .Where(d => !misread.Contains(d.Id))
                    .Where(d =>
                        d.DocumentType == DocumentType.TenK
                        || d.DocumentType == DocumentType.TwentyF
                        || d.DocumentType == DocumentType.FortyF
                    )
                    .OrderByDescending(d => d.ReportingDate)
                    .Take(batchSize - batchIds.Count)
                    .Select(d => d.Id)
                    .ToListAsync(cancellationToken)
            );
        }
        if (batchIds.Count < batchSize)
        {
            batchIds.AddRange(
                await Pending()
                    .Where(d => !misread.Contains(d.Id))
                    .Where(d =>
                        d.DocumentType != DocumentType.TenK
                        && d.DocumentType != DocumentType.TwentyF
                        && d.DocumentType != DocumentType.FortyF
                    )
                    .OrderByDescending(d => d.ReportingDate)
                    .Take(batchSize - batchIds.Count)
                    .Select(d => d.Id)
                    .ToListAsync(cancellationToken)
            );
        }

        foreach (var documentId in batchIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = await _documentRepository
                .GetAll()
                .Include(d => d.Issuer)
                .Include(d => d.XbrlContent)
                .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
            if (document == null)
                continue;

            result.Processed++;
            var isMisread = misread.Contains(documentId);
            var ceiling = Document.MaxXbrlCaptureAttempts;
            if (isMisread)
            {
                var name = document.XbrlContent.Name;
                var couldBeWrapped =
                    name.EndsWith(PdfExtension, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(XmlExtension, StringComparison.OrdinalIgnoreCase);
                ceiling = couldBeWrapped ? WrappedMisreadAttemptCeiling : MisreadAttemptCeiling;
            }
            var failedAttempts = document.XbrlCaptureAttempts + 1;
            try
            {
                switch (await Recapture(document, ceiling, isMisread, cancellationToken))
                {
                    case RecaptureOutcome.Replaced:
                        result.Grown++;
                        break;
                    case RecaptureOutcome.Absent:
                        result.Absent++;
                        break;
                    default:
                        result.Unchanged++;
                        break;
                }
                await _documentRepository.SaveChanges();
            }
            catch (OperationCanceledException) when (IsStopping(cancellationToken))
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed++;
                _logger.LogWarning(
                    ex,
                    "XBRL document-set recapture failed for document {DocumentId} ({Accession}), attempt {Attempt} of {MaxAttempts}.",
                    document.Id,
                    document.AccessionNumber,
                    failedAttempts,
                    ceiling
                );
                _documentRepository.ClearChangeTracker();
                await PersistAttempt(documentId, failedAttempts, cancellationToken);
            }
        }

        return result;
    }

    // The EDGAR client cancels on the host's stop before the worker's token, which fails every
    // remaining read at once; counted as failures, they would park the whole batch for good.
    private bool IsStopping(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested || _hostStopping.IsCancellationRequested;

    private enum RecaptureOutcome
    {
        Unchanged,
        Replaced,
        Absent,
    }

    private async Task<RecaptureOutcome> Recapture(
        Document document,
        int ceiling,
        bool isMisread,
        CancellationToken cancellationToken
    )
    {
        var accession = document.AccessionNumber ?? AccessionFromSourceUrl(document.SourceUrl);
        if (accession == null || string.IsNullOrEmpty(document.Issuer?.Cik))
            throw new InvalidOperationException("The filing has no EDGAR accession or issuer CIK.");

        var submission = await _secEdgarClient.GetDocumentContent(
            accession,
            EdgarSubmissionAddress.Cik(document),
            cancellationToken
        );
        if (submission == null)
            throw new InvalidOperationException("EDGAR returned no complete filing submission.");

        // A truncated response cannot establish the complete set or that the filing has none.
        var finalBlockStart = submission.LastIndexOf(
            "<DOCUMENT>",
            StringComparison.OrdinalIgnoreCase
        );
        if (
            finalBlockStart < 0
            || submission.LastIndexOf("</DOCUMENT>", StringComparison.OrdinalIgnoreCase)
                <= finalBlockStart
        )
            throw new InvalidOperationException("EDGAR returned no complete filing submission.");

        if (
            !SecDocumentEnvelopeParser.TryExtractXbrlEnvelope(
                submission,
                // A misread exhibit's stored name cannot identify the original primary.
                isMisread ? null : document.XbrlContent.Name,
                out var type,
                out var sourceFileName,
                out var body
            )
        )
        {
            var binary = document.XbrlContent;
            document.XbrlStatus = XbrlCaptureStatus.NotPresent;
            document.XbrlType = null;
            document.XbrlContent = null;
            document.XbrlContentId = null;
            document.XbrlUncompressedSize = null;
            document.XbrlFactsVersion = 0;
            document.XbrlFactsAttempts = 0;
            document.XbrlCaptureAttempts = ceiling;
            _fileManager.DeleteFile(binary);
            return RecaptureOutcome.Absent;
        }

        var raw = Encoding.UTF8.GetBytes(body);
        if (
            type == document.XbrlType
            && raw.LongLength == document.XbrlUncompressedSize
            && (!isMisread || sourceFileName == document.XbrlContent.Name)
        )
        {
            document.XbrlCaptureAttempts = ceiling;
            return RecaptureOutcome.Unchanged;
        }

        var previous = document.XbrlContent;
        document.XbrlContent = await _fileManager.SaveInternalFile(
            GzipCompressor.Compress(raw),
            sourceFileName.TruncateToFit(MaxFileNameLength),
            "gz",
            "application/gzip"
        );
        document.XbrlType = type;
        document.XbrlUncompressedSize = raw.LongLength;
        document.XbrlFactsVersion = 0;
        document.XbrlFactsAttempts = 0;
        document.XbrlCaptureAttempts = ceiling;
        // Fact extraction keys the replacement's facts by the filing's accession.
        document.AccessionNumber ??= accession;
        _fileManager.DeleteFile(previous);
        return RecaptureOutcome.Replaced;
    }

    private async Task PersistAttempt(
        Guid documentId,
        int attempts,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var document = await _documentRepository
                .GetAll()
                .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
            if (document == null)
                return;
            document.XbrlCaptureAttempts = attempts;
            await _documentRepository.SaveChanges();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to persist the XBRL document-set recapture attempt.");
        }
    }

    private static string AccessionFromSourceUrl(string sourceUrl)
    {
        if (string.IsNullOrEmpty(sourceUrl))
            return null;
        var match = EdgarSourceUrlAccession().Match(sourceUrl);
        return match.Success ? match.Groups[1].Value : null;
    }
}
