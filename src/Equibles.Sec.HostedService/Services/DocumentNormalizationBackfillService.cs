using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.FundSections;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Re-normalizes stale retrieval text from EDGAR sources or retained ESEF envelopes. Each successful replacement keeps the document id, removes stale
/// chunks, and returns it to the indexed pending queue for locked reprocessing.
/// </summary>
public class DocumentNormalizationBackfillService
{
    private static readonly Regex EdgarSourceUrlAccession = new(
        @"/Archives/edgar/data/\d+/(\d{10}-\d{2}-\d{6})\.txt$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private readonly DocumentRepository _documentRepository;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly ISecDocumentHtmlNormalizer _normalizer;
    private readonly ISecDocumentHtmlToMarkdownConverter _converter;
    private readonly IFileManager _fileManager;
    private readonly IDocumentPersistenceService _persistenceService;
    private readonly EsefVisualReportText _visualReports;
    private readonly ILogger<DocumentNormalizationBackfillService> _logger;

    // A JSON report pending here has no text, so building it downloads its visual report, which runs to
    // 160 MB from a public host over the server's one wireless link; a few a batch keeps that link usable.
    internal const int MaxVisualReportsPerBatch = 4;

    public DocumentNormalizationBackfillService(
        DocumentRepository documentRepository,
        ISecEdgarClient secEdgarClient,
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter,
        IFileManager fileManager,
        IDocumentPersistenceService persistenceService,
        EsefVisualReportText visualReports,
        ILogger<DocumentNormalizationBackfillService> logger
    )
    {
        _documentRepository = documentRepository;
        _secEdgarClient = secEdgarClient;
        _normalizer = normalizer;
        _converter = converter;
        _fileManager = fileManager;
        _persistenceService = persistenceService;
        _visualReports = visualReports;
        _logger = logger;
    }

    /// <summary>
    /// Rebuilds exactly these documents, in the order given, and nothing from the staged queue. A caller that already
    /// holds its documents names them here, which costs no lookup. A document that is not pending is left alone.
    /// </summary>
    public async Task<DocumentNormalizationBackfillResult> Backfill(
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken = default
    )
    {
        var result = new DocumentNormalizationBackfillResult();
        var requested = documentIds?.Distinct().ToList() ?? [];
        if (requested.Count == 0)
            return result;

        var pending = await _documentRepository
            .GetPendingNormalizedContent()
            .Where(d => requested.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        await Rebuild(requested.Where(pending.Contains), result, cancellationToken);
        return result;
    }

    /// <summary>
    /// Rebuilds the priority filings that are pending, then the staged queue up to the batch size. A priority is found
    /// by its accession, on that column's index. A filing stored without its accession can only be matched on the end
    /// of its address, which reads the whole table for each accession: <paramref name="matchPriorityAddresses"/> turns
    /// that second match off for a caller that knows it finds nothing (see <see cref="PriorityAddressMatchRest"/>).
    /// </summary>
    public async Task<DocumentNormalizationBackfillResult> Backfill(
        int batchSize,
        bool includeAllDocumentTypes = false,
        IReadOnlyCollection<string> priorityAccessions = null,
        bool matchPriorityAddresses = true,
        CancellationToken cancellationToken = default
    )
    {
        var result = new DocumentNormalizationBackfillResult();
        if (batchSize <= 0)
            return result;

        var pending = _documentRepository.GetPendingNormalizedContent();
        var priorities =
            priorityAccessions
                ?.Where(accession => !string.IsNullOrWhiteSpace(accession))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            ?? [];

        var priorityIds = new List<Guid>();
        foreach (var accession in priorities.Take(batchSize))
        {
            // Two statements, not one with both arms: joined by OR, the address arm kept the accession's index out of
            // the plan, so a priority that was already current cost a read of the whole table on every call.
            var priorityId =
                await PriorityByAccession(pending, accession, priorityIds)
                    .FirstOrDefaultAsync(cancellationToken)
                ?? (
                    matchPriorityAddresses
                        ? await PriorityByAddress(pending, accession, priorityIds)
                            .FirstOrDefaultAsync(cancellationToken)
                        : null
                );
            if (priorityId.HasValue)
            {
                priorityIds.Add(priorityId.Value);
            }
        }
        result.PrioritiesSelected = priorityIds.Count;

        var remaining = batchSize - priorityIds.Count;
        var stagedIds = new List<Guid>();
        if (remaining > 0)
        {
            var ordered = _documentRepository
                .GetOrderedPendingNormalizedContent(includeAllDocumentTypes)
                .Where(d => !priorityIds.Contains(d.Id));
            stagedIds = await ordered
                .Where(d =>
                    d.XbrlType == XbrlType.JsonXbrl
                    && (
                        d.DocumentType == DocumentType.EsefAnnualReport
                        || d.DocumentType == DocumentType.EsefReport
                    )
                )
                .Take(Math.Min(remaining, MaxVisualReportsPerBatch))
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);
            stagedIds.AddRange(
                await ordered
                    .Where(d =>
                        d.XbrlType != XbrlType.JsonXbrl
                        || (
                            d.DocumentType != DocumentType.EsefAnnualReport
                            && d.DocumentType != DocumentType.EsefReport
                        )
                    )
                    .Take(remaining - stagedIds.Count)
                    .Select(d => d.Id)
                    .ToListAsync(cancellationToken)
            );
        }

        await Rebuild(priorityIds.Concat(stagedIds), result, cancellationToken);
        return result;
    }

    internal static IQueryable<Guid?> PriorityByAccession(
        IQueryable<Document> pending,
        string accession,
        IReadOnlyCollection<Guid> taken
    ) =>
        pending
            .Where(d => !taken.Contains(d.Id) && d.AccessionNumber == accession)
            .Select(d => (Guid?)d.Id);

    // A filing stored before accessions were kept names its accession only at the end of its address; rebuilding it
    // writes the accession, so the next call finds the filing's other copies the same way until none is left.
    internal static IQueryable<Guid?> PriorityByAddress(
        IQueryable<Document> pending,
        string accession,
        IReadOnlyCollection<Guid> taken
    )
    {
        var sourceSuffix = $"/{accession}.txt";
        return pending
            .Where(d =>
                !taken.Contains(d.Id)
                && (d.AccessionNumber == null || d.AccessionNumber == "")
                && d.SourceUrl != null
                && d.SourceUrl.EndsWith(sourceSuffix)
            )
            .Select(d => (Guid?)d.Id);
    }

    private async Task Rebuild(
        IEnumerable<Guid> documentIds,
        DocumentNormalizationBackfillResult result,
        CancellationToken cancellationToken
    )
    {
        foreach (var documentId in documentIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The batch was read before its first fetch. A document another pass has rebuilt since is done, and
            // rebuilding it once more would only drop its new chunks.
            if (
                !await _documentRepository
                    .GetPendingNormalizedContent()
                    .AnyAsync(d => d.Id == documentId, cancellationToken)
            )
                continue;

            var document = await _documentRepository.GetWithContent(documentId, cancellationToken);
            if (document == null)
                continue;

            result.Processed++;
            // A legacy ESEF version of zero says nothing about whether the body is readable.
            // EDGAR version zero still needs the old chunking strategy replaced.
            var replayingReadableEsef =
                document.DocumentType?.IsEsef() == true && document.Content?.Size > 0;
            var replayingReadableText =
                replayingReadableEsef
                || (
                    document.NormalizedContentVersion >= Document.FirstContentBuilderVersion
                    && document.Content?.Size > 0
                );
            var priorVersion = document.NormalizedContentVersion;
            document.NormalizedContentAttempts++;
            var currentAttempt = document.NormalizedContentAttempts;
            if (
                document.DocumentType?.IsEsef() != true
                && string.IsNullOrEmpty(document.AccessionNumber)
            )
            {
                document.AccessionNumber = DeriveAccessionNumber(document.SourceUrl);
            }

            if (document.DocumentType?.IsEsef() != true && document.AccessionNumber == null)
            {
                result.Failed++;
                _logger.LogWarning(
                    "Document normalization backfill cannot derive an accession number from SourceUrl {SourceUrl} for document {DocumentId}.",
                    document.SourceUrl,
                    document.Id
                );
                await RevertAndPersistAttempt(document, cancellationToken);
                continue;
            }

            try
            {
                var (normalizedContent, emptyByDesign) = await BuildContent(
                    document,
                    cancellationToken
                );
                if (
                    (replayingReadableEsef || !emptyByDesign)
                    && EsefReportContent.IsBlank(normalizedContent)
                )
                {
                    if (emptyByDesign)
                        currentAttempt = Document.MaxNormalizedContentAttempts;
                    throw new InvalidOperationException(
                        $"Normalization produced no content for document {document.Id}."
                    );
                }
                if (emptyByDesign)
                    _logger.LogInformation(
                        "ESEF report {DocumentId} has no eligible retrieval text within the conversion limit ({EnvelopeBytes} envelope bytes); storing an empty body as the importer does.",
                        document.Id,
                        document.XbrlUncompressedSize
                    );

                document.NormalizedContentVersion = Document.ContentBuilderVersion(
                    document.DocumentType
                );
                document.NormalizedContentAttempts = 0;

                var matchedContentId = document.ContentId;
                if (await ContentMatches(document, normalizedContent))
                {
                    if (replayingReadableText)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // The text keeps its chunks, so funds declared just now are found in it here.
                        await _documentRepository.SaveUnchangedContent(
                            document,
                            matchedContentId,
                            () =>
                                DocumentFunds.Locate(
                                    document,
                                    Encoding.UTF8.GetString(normalizedContent)
                                ),
                            cancellationToken
                        );
                    }
                    else
                        await _persistenceService.ResetChunks(document, cancellationToken);
                    result.Unchanged++;
                    continue;
                }

                await _persistenceService.ReplaceContent(
                    document,
                    normalizedContent,
                    cancellationToken
                );
                result.Replaced++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // A host refusing requests says nothing about the document, so the try is not charged to it and the
            // document is rebuilt on a later cycle however long the refusals last. It still counts as failed, so
            // a batch the host refused does not run again at once.
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                result.Failed++;
                document.NormalizedContentAttempts = currentAttempt - 1;
                _documentRepository.ClearChangeTracker();
                _logger.LogInformation(
                    "Document normalization backfill deferred document {DocumentId}: its source host is refusing requests.",
                    document.Id
                );
            }
            catch (Exception ex)
            {
                result.Failed++;
                // Success bookkeeping is applied before persistence so it commits atomically with
                // the corrected content. Restore this run's attempt if comparison or persistence
                // fails, otherwise deterministic storage failures can retry forever.
                document.NormalizedContentVersion = priorVersion;
                document.NormalizedContentAttempts = currentAttempt;
                _logger.LogWarning(
                    ex,
                    "Document normalization backfill failed for document {DocumentId} ({Accession}). Attempts: {Attempts}, parked: {Parked}.",
                    document.Id,
                    document.AccessionNumber,
                    currentAttempt,
                    currentAttempt >= Document.MaxNormalizedContentAttempts
                );
                await RevertAndPersistAttempt(document, cancellationToken);
            }
        }
    }

    // Size refusals and JSON without eligible note text are terminal empty retrieval outcomes.
    private async Task<(byte[] Content, bool EmptyByDesign)> BuildContent(
        Document document,
        CancellationToken cancellationToken
    )
    {
        if (document.DocumentType?.IsEsef() != true)
        {
            var source = await _secEdgarClient.GetDocumentContent(
                document.AccessionNumber,
                EdgarSubmissionAddress.Cik(document),
                cancellationToken
            );
            // The submission's own header is the acceptance authority, so a filing stored before
            // acceptance times were captured gets one from this fetch at no extra request.
            document.AcceptedAt ??= SecSubmissionHeader.AcceptedAt(source);
            // The same for the funds the filing covers.
            DocumentFunds.Declare(document, source);
            return (
                Encoding.UTF8.GetBytes(
                    _converter.Convert(_normalizer.Normalize(source)) ?? string.Empty
                ),
                false
            );
        }

        return await BuildEsefContent(document, retainedOnly: false, cancellationToken);
    }

    internal async Task<(byte[] Content, bool EmptyByDesign)> BuildEsefContent(
        Document document,
        bool retainedOnly,
        CancellationToken cancellationToken
    )
    {
        var captured = await _documentRepository
            .GetAll()
            .Include(d => d.XbrlContent)
                .ThenInclude(f => f.FileContent)
            .Include(d => d.AsFiledHtmlContent)
                .ThenInclude(f => f.FileContent)
            .SingleAsync(d => d.Id == document.Id, cancellationToken);
        if (
            captured.DocumentType == DocumentType.EsefAnnualReport
            && captured.XbrlType == XbrlType.InlineIxbrl
            && captured.AsFiledHtmlContentId != null
        )
        {
            var originalContent = EsefReportContent.Build(
                await EsefRetainedOriginal.ReadRetrievalMarkup(
                    captured,
                    _fileManager,
                    cancellationToken
                ),
                _normalizer,
                _converter,
                out var originalPastLimit
            );
            return (originalContent, originalContent.Length == 0 && originalPastLimit);
        }

        const int maxEnvelopeBytes = EsefReportEnvelope.MaximumEnvelopeBytes;
        if (document.XbrlUncompressedSize > maxEnvelopeBytes)
            throw new InvalidOperationException(
                "ESEF envelope exceeds the normalization size limit."
            );
        await using var stream = await _fileManager.OpenRead(captured.XbrlContent);
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await gzip.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (output.Length + read > maxEnvelopeBytes)
                throw new InvalidOperationException(
                    "ESEF envelope exceeds the normalization size limit."
                );
            output.Write(buffer, 0, read);
        }
        if (output.Length == 0)
            throw new InvalidOperationException("Captured ESEF envelope is empty.");
        var html = Encoding.UTF8.GetString(output.ToArray());
        if (document.XbrlType == XbrlType.JsonXbrl)
        {
            if (document.ReportingForDate == default)
                throw new InvalidDataException("The JSON report has no recorded reporting period.");
            var notes = EsefJsonReportContent.Build(
                html,
                document.Issuer.LegalEntityIdentifier,
                document.ReportingForDate,
                _normalizer,
                _converter
            );
            if (notes.Length > 0)
                return (notes, false);
            // The daily pass may use only what was retained. A visual report would
            // require a new request to the index and may no longer be the same page.
            if (retainedOnly)
                return ([], true);
            var visual = await _visualReports.FromJsonAddress(
                document.Issuer.LegalEntityIdentifier,
                document.ReportingForDate,
                document.SourceUrl,
                cancellationToken
            );
            return (visual, visual.Length == 0);
        }
        var content = EsefReportContent.Build(html, _normalizer, _converter, out var pastLimit);
        return (content, content.Length == 0 && pastLimit);
    }

    internal async Task<bool> ContentMatches(Document document, byte[] normalizedContent)
    {
        if (document.Content == null)
            return false;

        var storedContent = await _fileManager.GetContent(document.Content);
        return storedContent.AsSpan().SequenceEqual(normalizedContent);
    }

    private static string DeriveAccessionNumber(string sourceUrl)
    {
        if (string.IsNullOrEmpty(sourceUrl))
            return null;

        var match = EdgarSourceUrlAccession.Match(sourceUrl);
        return match.Success ? match.Groups[1].Value : null;
    }

    private async Task RevertAndPersistAttempt(
        Document document,
        CancellationToken cancellationToken
    )
    {
        _documentRepository.ClearChangeTracker();
        try
        {
            await _documentRepository.PersistNormalizedContentAttempt(document, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to persist document normalization backfill attempt count."
            );
        }
    }
}
