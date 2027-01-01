using System.Data;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Extensions;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.BusinessLogic;
using Equibles.Messaging.Contracts.Sec;
using Equibles.Sec.BusinessLogic.FundSections;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

public class DocumentPersistenceService : IDocumentPersistenceService
{
    private const int MaxFileNameLength = 256;

    private readonly DocumentRepository _documentRepository;
    private readonly ChunkRepository _chunkRepository;
    private readonly IFileManager _fileManager;
    private readonly DocumentImageService _documentImageService;
    private readonly IBus _bus;
    private readonly RepeatedReportMarker _repeatedReports;

    public DocumentPersistenceService(
        DocumentRepository documentRepository,
        ChunkRepository chunkRepository,
        IFileManager fileManager,
        DocumentImageService documentImageService,
        IBus bus,
        RepeatedReportMarker repeatedReports = null
    )
    {
        _documentRepository = documentRepository;
        _chunkRepository = chunkRepository;
        _fileManager = fileManager;
        _documentImageService = documentImageService;
        _bus = bus;
        _repeatedReports = repeatedReports;
    }

    public Task<bool> Exists(
        EquityIssuer company,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string accessionNumber = null
    )
    {
        return _documentRepository.Exists(
            (company).Id,
            documentType,
            reportingDate,
            reportingForDate,
            accessionNumber
        );
    }

    public Task<(
        HashSet<string> KnownAccessions,
        HashSet<(DateOnly FilingDate, DateOnly ReportDate)> LegacyKeys
    )> GetKnownFilingKeys(
        EquityIssuer company,
        DocumentType documentType,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken = default
    )
    {
        return _documentRepository.GetKnownFilingKeys(
            (company).Id,
            documentType,
            accessionNumbers,
            cancellationToken
        );
    }

    internal Task<bool> ExistsLive(EquityIssuer company, DocumentType type, FilingData filing) =>
        _documentRepository.ExistsLive(
            company.Id,
            type,
            filing.FilingDate,
            filing.ReportDate,
            filing.AccessionNumber
        );

    internal Task<bool> HasAccessionUnderAnyIssuer(
        string accessionNumber,
        CancellationToken token
    ) =>
        SecEdgarClient.CanonicalArchiveAccession(accessionNumber) is { } accession
            ? _documentRepository.HasAccessionUnderAnyIssuer(accession, token)
            : Task.FromResult(false);

    public async Task Save(
        EquityIssuer company,
        byte[] content,
        string fileName,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string sourceUrl,
        string accessionNumber = null,
        string items = null,
        XbrlCaptureResult xbrl = null,
        AsFiledHtmlCaptureResult asFiledHtml = null,
        // A document whose statements SEC never rendered says so here, so the capture lane that fetches
        // those renderings never queues it. The default leaves an EDGAR filing for that lane to examine.
        XbrlCaptureStatus reportedStatements = XbrlCaptureStatus.NotChecked,
        DateTime? acceptedAt = null,
        byte[] asFiledPdf = null,
        CancellationToken cancellationToken = default
    ) =>
        await SaveDocument(
            company,
            content,
            fileName,
            documentType,
            reportingDate,
            reportingForDate,
            sourceUrl,
            accessionNumber,
            items,
            xbrl,
            asFiledHtml,
            reportedStatements,
            acceptedAt,
            asFiledPdf,
            submission: null,
            skipAccessionUnderAnyIssuer: false,
            cancellationToken
        );

    internal async Task<bool> SaveDocument(
        EquityIssuer company,
        byte[] content,
        string fileName,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string sourceUrl,
        string accessionNumber,
        string items,
        XbrlCaptureResult xbrl,
        AsFiledHtmlCaptureResult asFiledHtml,
        XbrlCaptureStatus reportedStatements,
        DateTime? acceptedAt,
        byte[] asFiledPdf,
        string submission,
        bool skipAccessionUnderAnyIssuer,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await _documentRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );

        if (
            !documentType.IsEsef()
            && SecEdgarClient.CanonicalArchiveAccession(accessionNumber) is { } accession
            && _documentRepository.SupportsSecAccessionLock
        )
        {
            await _documentRepository.LockSecAccession(accession, cancellationToken);
            if (
                await _documentRepository.HasArchiveAccession(
                    company.Id,
                    accession,
                    cancellationToken
                )
                || (
                    skipAccessionUnderAnyIssuer
                    && await _documentRepository.HasAccessionUnderAnyIssuer(
                        accession,
                        cancellationToken
                    )
                )
            )
                return false;
        }

        var report = documentType.IsEsef()
            ? new ReportKey(company.Id, documentType, reportingForDate)
            : null;
        if (report != null && _repeatedReports != null)
            await _repeatedReports.Lock(report, cancellationToken);

        var document = await AddDocument(
            company,
            content,
            fileName,
            documentType,
            reportingDate,
            reportingForDate,
            sourceUrl,
            accessionNumber,
            items,
            xbrl,
            asFiledHtml,
            reportedStatements,
            acceptedAt,
            asFiledPdf,
            submission,
            cancellationToken
        );
        await _documentRepository.SaveChanges();
        await MarkRepeated(report, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Announce the save after the insert commits — OSS has no transactional outbox, so a
        // pre-commit publish could fire on a rolled-back insert. A consumer that misses this
        // event (process crash between commit and publish) is reconciled by the backfill.
        await _bus.Publish(
            new DocumentSaved(
                document.Id,
                company.Id,
                UsEquityDirectory.MainLine(company)?.Ticker,
                documentType.Value,
                reportingDate,
                reportingForDate,
                accessionNumber,
                items
            ),
            cancellationToken
        );
        return true;
    }

    internal async Task<Document> AddDocument(
        EquityIssuer company,
        byte[] content,
        string fileName,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string sourceUrl,
        string accessionNumber,
        string items,
        XbrlCaptureResult xbrl,
        AsFiledHtmlCaptureResult asFiledHtml,
        XbrlCaptureStatus reportedStatements,
        DateTime? acceptedAt,
        byte[] asFiledPdf,
        // The filing as EDGAR sent it, whose header names the funds it covers; null for any other source.
        string submission,
        CancellationToken cancellationToken
    )
    {
        var file = await SaveTextContent(content, fileName);
        var lineCount = CountLines(content);

        var document = new Document
        {
            EquityIssuerId = company.Id,
            Content = file,
            DocumentType = documentType,
            ReportingDate = reportingDate,
            ReportingForDate = reportingForDate,
            SourceUrl = sourceUrl,
            AccessionNumber = accessionNumber,
            AcceptedAt = acceptedAt,
            Items = items,
            LineCount = lineCount,
            NormalizedContentVersion = Document.ContentBuilderVersion(documentType),
            ReportedStatementsStatus = reportedStatements,
        };
        DocumentFunds.Declare(document, submission);

        await ApplyXbrlCapture(document, xbrl ?? XbrlCaptureResult.NotChecked);
        await ApplyAsFiledHtmlCapture(document, asFiledHtml, cancellationToken);
        if (asFiledPdf is { Length: > 0 })
        {
            // Already compressed; stored as filed so the reader can stream it with byte ranges.
            var name = $"original-{accessionNumber ?? document.Id.ToString()}".TruncateToFit(
                MaxFileNameLength
            );
            document.AsFiledPdfContent = await _fileManager.SaveInternalFile(
                asFiledPdf,
                name,
                "pdf",
                "application/pdf"
            );
        }

        _documentRepository.Add(document);
        return document;
    }

    public async Task UpdateXbrl(Document document, XbrlCaptureResult xbrl)
    {
        await ApplyXbrlCapture(document, xbrl ?? XbrlCaptureResult.NotChecked);
        await _documentRepository.SaveChanges();
    }

    public async Task UpdateAsFiledHtml(
        Document document,
        AsFiledHtmlCaptureResult asFiledHtml,
        CancellationToken cancellationToken = default
    )
    {
        // Wrap in a transaction so a re-stitch's image reconciliation is atomic: clearing the prior
        // images (an immediate ExecuteDelete) and inserting the new set + version stamp commit
        // together, so a mid-save failure can't leave the document with its old images gone and no
        // new ones (it stays below the builder version for a later backfill pass to retry cleanly).
        await using var transaction = await _documentRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await ApplyAsFiledHtmlCapture(document, asFiledHtml, cancellationToken);
        await _documentRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ReplaceContent(
        Document document,
        byte[] content,
        CancellationToken cancellationToken = default,
        Guid? madeFromAsFiledHtmlId = null
    )
    {
        await using var transaction = await _documentRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );

        var report =
            document.DocumentType?.IsEsef() == true
                ? new ReportKey(
                    document.EquityIssuerId,
                    document.DocumentType,
                    document.ReportingForDate
                )
                : null;
        if (report != null && _repeatedReports != null)
            await _repeatedReports.Lock(report, cancellationToken);

        await ReplaceInTransaction(document, content, cancellationToken, madeFromAsFiledHtmlId);
        await MarkRepeated(report, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Retained-source replay owns the same transaction so its input check, replacement
    // and comparison from preloaded texts commit together.
    internal async Task ReplaceInTransaction(
        Document document,
        byte[] content,
        CancellationToken cancellationToken,
        Guid? madeFromAsFiledHtmlId = null
    )
    {
        if (!_documentRepository.HasActiveTransaction())
            throw new InvalidOperationException("Replacing document text requires a transaction.");
        // The update holds the row until the commit, so the text compared here cannot change any more: content made
        // from a text that another writer has replaced meanwhile must not undo that writer.
        var replacedContentId = document.ContentId;
        await ClearChunkedAt(document, cancellationToken);
        var current = await _documentRepository
            .GetAll()
            .Where(d => d.Id == document.Id)
            .Select(d => new
            {
                d.ContentId,
                d.Content.Size,
                d.AsFiledHtmlContentId,
                d.EquityIssuerId,
                d.DocumentType,
                d.ReportingForDate,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (current?.ContentId != replacedContentId)
            throw new DbUpdateConcurrencyException(
                $"The text of document {document.Id} was replaced since it was loaded."
            );
        // The text may be unchanged even though the row now belongs to a different report.
        // Taking that group's lock after the document lock would invert the writers' order.
        if (
            (document.DocumentType?.IsEsef() == true || current.DocumentType?.IsEsef() == true)
            && (
                current.EquityIssuerId != document.EquityIssuerId
                || current.DocumentType != document.DocumentType
                || current.ReportingForDate != document.ReportingForDate
            )
        )
            throw new DbUpdateConcurrencyException(
                $"Document {document.Id} changed reports since it was loaded."
            );
        if (madeFromAsFiledHtmlId is { } page && current.AsFiledHtmlContentId != page)
            throw new DbUpdateConcurrencyException(
                $"The as-filed page of document {document.Id} was replaced since it was loaded."
            );

        // Check the locked row too: a caller may have loaded an empty or unstamped body.
        if (
            current.DocumentType?.IsEsef() == true
            && current.Size > 0
            && EsefReportContent.IsBlank(content)
        )
            throw new InvalidDataException(
                "A readable European report cannot be replaced with blank text."
            );

        // Swap in a new content file and recount lines. The document keeps its id, so every soft
        // reference to it (e.g. an earnings call's TranscriptDocumentId) stays valid with no re-link.
        var oldContent = document.Content;
        var fileName = oldContent?.NameWithExtension ?? $"{document.Id}.txt";
        var file = await SaveTextContent(content, fileName);
        document.Content = file;
        document.LineCount = CountLines(content);

        // Remove the superseded File row in the same transaction. Filesystem bytes are queued
        // for the reference-checked deletion sweep, so content-addressed blobs shared with the
        // replacement or another File row are never unlinked prematurely.
        _fileManager.DeleteFile(oldContent);

        // Drop the stale chunks (their embeddings cascade at the DB level). Clearing ChunkedAt
        // above returns the document to the worker's indexed pending queue after commit. The funds'
        // sections go with them: their positions are those of the replaced text.
        await DeleteChunks(document.Id, cancellationToken);
        document.FundSections.Clear();

        await _documentRepository.SaveChanges();
    }

    // Before the commit: neither a list nor a consumer of the save may see a further copy unmarked.
    private Task MarkRepeated(ReportKey report, CancellationToken cancellationToken) =>
        report?.Eligible != true || _repeatedReports == null
            ? Task.CompletedTask
            : _repeatedReports.Mark(report, rebuildOlderTexts: false, cancellationToken);

    public async Task ResetChunks(Document document, CancellationToken cancellationToken = default)
    {
        await using var transaction = await _documentRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );

        await ClearChunkedAt(document, cancellationToken);
        await DeleteChunks(document.Id, cancellationToken);
        await _documentRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    private Task<int> DeleteChunks(Guid documentId, CancellationToken cancellationToken) =>
        _chunkRepository
            .GetAll()
            .Where(c => c.DocumentId == documentId)
            .ExecuteDeleteAsync(cancellationToken);

    private async Task ClearChunkedAt(Document document, CancellationToken cancellationToken)
    {
        // A returning document gets a fresh retry budget: the failures that parked it were
        // about the content being replaced or the chunks being reset, not the new state.
        document.ChunkedAt = null;
        document.ChunkAttempts = 0;
        // The replaced chunks that waited for embeddings go with the reset.
        document.ChunkReplayAwaitingEmbeddingAt = null;
        await _documentRepository
            .GetAll()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(d => d.ChunkedAt, (DateTime?)null)
                        .SetProperty(d => d.ChunkAttempts, 0)
                        .SetProperty(d => d.ChunkReplayAwaitingEmbeddingAt, (DateTime?)null),
                cancellationToken
            );
    }

    // Line count = newline bytes + 1 — identical to the previous
    // GetString(content).Split('\n').Length, without decoding a multi-MB filing
    // into a throwaway string plus a string[] of every line.
    private static int CountLines(byte[] content)
    {
        var newlines = 0;
        foreach (var b in content)
        {
            if (b == (byte)'\n')
                newlines++;
        }
        return newlines + 1;
    }

    // The filing text body is system-generated (never a user upload), so it goes through the
    // internal save with a filesystem-store request — the bulk txt tier belongs on disk, not
    // in the database (falls back to the database while the store is disabled).
    private Task<Media.Data.Models.File> SaveTextContent(byte[] content, string fileName)
    {
        var extension = Path.GetExtension(fileName)?.TrimStart('.');
        if (string.IsNullOrEmpty(extension))
        {
            extension = "txt";
        }

        return _fileManager.SaveInternalFile(
            content,
            Path.GetFileNameWithoutExtension(fileName),
            extension,
            "text/plain"
        );
    }

    // Stores the captured XBRL envelope as a gzip-compressed internal File and records its
    // type/sizes on the document. NotChecked/NotPresent only set the status — no File is
    // created — so the document either stays a backfill target or is marked terminally empty.
    private async Task ApplyXbrlCapture(Document document, XbrlCaptureResult xbrl)
    {
        if (xbrl.Status != XbrlCaptureStatus.Captured || xbrl.RawBytes == null)
        {
            document.XbrlStatus = xbrl.Status;
            return;
        }

        var compressed = GzipCompressor.Compress(xbrl.RawBytes);
        // File.Name is capped at 256 chars; EDGAR document names are bare short tokens, but
        // guard against a pathological envelope value so the insert can never overflow.
        var name = xbrl.SourceFileName.TruncateToFit(MaxFileNameLength);
        var xbrlFile = await _fileManager.SaveInternalFile(
            compressed,
            name,
            "gz",
            "application/gzip"
        );

        document.XbrlContent = xbrlFile;
        document.XbrlType = xbrl.Type;
        document.XbrlUncompressedSize = xbrl.RawBytes.Length;
        document.XbrlStatus = XbrlCaptureStatus.Captured;
    }

    // Stores the stitched as-filed HTML as a gzip-compressed internal File, syncs the filing's
    // downloaded images, and stamps the builder version so the backfill won't re-process it. A
    // null result means "not built this pass" (left at version 0 for the backfill); an
    // examined-but-no-exhibit result (Html null) is stamped current with no File so it isn't
    // re-fetched.
    private async Task ApplyAsFiledHtmlCapture(
        Document document,
        AsFiledHtmlCaptureResult result,
        CancellationToken cancellationToken
    )
    {
        if (result == null)
        {
            return;
        }

        if (result.Html == null)
        {
            document.AsFiledHtmlVersion = AsFiledHtmlCaptureService.CurrentVersion;
            return;
        }

        var compressed = GzipCompressor.Compress(result.Html);
        var name = $"asfiled-{document.AccessionNumber ?? document.Id.ToString()}".TruncateToFit(
            MaxFileNameLength
        );
        var htmlFile = await _fileManager.SaveInternalFile(
            compressed,
            name,
            "gz",
            "application/gzip"
        );

        document.AsFiledHtmlContent = htmlFile;
        document.AsFiledHtmlUncompressedSize = result.Html.Length;

        // Replace the document's stored image set with the freshly captured one (clears prior
        // images on a re-stitch). Persisted in the same unit of work as the document/version stamp.
        await _documentImageService.SyncImages(document, result.Images, cancellationToken);

        // A page missing an image that failed to download stays pending: stamped current it would
        // never be captured again. The backfill's attempt ceiling bounds the retries.
        if (!result.ImagesIncomplete)
        {
            document.AsFiledHtmlVersion = AsFiledHtmlCaptureService.CurrentVersion;
        }
    }
}
