using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;

namespace Equibles.Sec.HostedService.Services;

public interface IDocumentPersistenceService
{
    Task<bool> Exists(
        EquityIssuer company,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string accessionNumber = null
    );

    /// <summary>
    /// Batched form of <see cref="Exists"/> for one (company, type) scrape pass —
    /// see DocumentRepository.GetKnownFilingKeys.
    /// </summary>
    Task<(
        HashSet<string> KnownAccessions,
        HashSet<(DateOnly FilingDate, DateOnly ReportDate)> LegacyKeys
    )> GetKnownFilingKeys(
        EquityIssuer company,
        DocumentType documentType,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken = default
    );

    Task Save(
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
        // EDGAR's acceptance time from the submission header (UTC); null when the source carries none.
        DateTime? acceptedAt = null,
        // The filing's own PDF when its primary document is one; stored as the reader's original.
        byte[] asFiledPdf = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Applies a resolved XBRL capture result onto an already-persisted, tracked
    /// <see cref="Document"/> and saves — used by the backfill to fill in documents
    /// ingested before capture was enabled.
    /// </summary>
    Task UpdateXbrl(Document document, XbrlCaptureResult xbrl);

    /// <summary>
    /// Applies a resolved as-filed HTML build onto an already-persisted, tracked
    /// <see cref="Document"/> and saves — used by the backfill to stitch documents ingested
    /// before the as-filed view was built (or to re-stitch after a builder-version bump).
    /// </summary>
    Task UpdateAsFiledHtml(
        Document document,
        AsFiledHtmlCaptureResult asFiledHtml,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces the body of an already-persisted <see cref="Document"/> in place, keeping its id —
    /// so soft references to it (e.g. an earnings call's TranscriptDocumentId) stay valid with no
    /// re-link — and dropping its stale chunks (their embeddings cascade) so the chunking worker
    /// re-chunks the new body on its next pass. Used when a document's source data is re-derived,
    /// e.g. an audio transcript regenerated after its speakers are re-resolved. Throws
    /// <see cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException"/>, with nothing changed, when another
    /// writer has replaced the body since the document was loaded.
    /// </summary>
    /// <param name="madeFromAsFiledHtmlId">
    /// The retained as-filed page the content was made from, when it was: a document that has another page by now is
    /// refused in the same way.
    /// </param>
    Task ReplaceContent(
        Document document,
        byte[] content,
        CancellationToken cancellationToken = default,
        Guid? madeFromAsFiledHtmlId = null
    );

    /// <summary>
    /// Persists document bookkeeping and removes stale chunks without rewriting an unchanged
    /// content file. Used when a chunking-only pipeline change must rebuild the search corpus.
    /// </summary>
    Task ResetChunks(Document document, CancellationToken cancellationToken = default);
}
