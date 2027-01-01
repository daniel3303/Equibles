using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Microsoft.EntityFrameworkCore;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.Sec.Data.Models;

[Index(nameof(EquityIssuerId), nameof(DocumentType))]
[Index(nameof(DocumentType), IsUnique = false)]
[Index(nameof(ReportingDate), IsUnique = false)]
[Index(nameof(ReportingForDate), IsUnique = false)]
[Index(nameof(AccessionNumber), IsUnique = false)]
[Index(nameof(XbrlStatus), IsUnique = false)]
[Index(nameof(XbrlStatus), nameof(XbrlFactsVersion))]
[Index(nameof(DocumentType), nameof(AsFiledHtmlVersion))]
[Index(
    nameof(DocumentType),
    nameof(NormalizedContentVersion),
    nameof(NormalizedContentAttempts),
    nameof(ReportingDate),
    nameof(Id),
    IsDescending = new[] { false, false, false, true, false },
    Name = "IX_Document_NormalizationBackfill"
)]
[Index(nameof(ReportedStatementsStatus), IsUnique = false)]
[Index(nameof(ReportedStatementsStatus), nameof(ReportedStatementsParseVersion))]
[Index(nameof(CreationTime), IsUnique = false)]
public class Document
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public virtual List<Chunk> Chunks { get; set; } = [];

    /// <summary>
    /// Images referenced by this filing's as-filed HTML (8-K deck slides, logos, figures),
    /// downloaded from EDGAR and stored so the viewer can serve them from our own origin instead
    /// of hotlinking SEC. Cascade-deleted with the document; see <see cref="DocumentImage"/>.
    /// </summary>
    public virtual List<DocumentImage> Images { get; set; } = [];

    /// <summary>
    /// Named files inside this filing's submission envelope. Unlike normalized filing content,
    /// these rows preserve the boundary between the primary form and individual exhibits.
    /// </summary>
    public virtual List<SecFilingArtifact> Artifacts { get; set; } = [];

    /// <summary>The funds the filing's SEC header declares; empty for a filing that is not about fund series.</summary>
    public virtual List<DocumentFundSeries> FundSeries { get; set; } = [];

    /// <summary>Which parts of the stored text belong to which of those funds.</summary>
    public virtual List<DocumentFundSection> FundSections { get; set; } = [];

    /// <summary>
    /// The file containing the document content.
    /// </summary>
    public Guid ContentId { get; set; }

    [Required]
    public virtual File Content { get; set; }

    public DocumentType DocumentType { get; set; }

    /// <summary>
    /// The day the source filed or published the document. For a type marked
    /// <see cref="DocumentType.DatedByFirstSeen"/> it is the day the file was first stored here, which
    /// says nothing about its publication; <see cref="DatedLabel"/> words either one.
    /// </summary>
    public DateOnly ReportingDate { get; set; }

    /// <summary>
    /// Name of the query filter that hides documents dated by the day they were first stored. A reader
    /// lifts it by this name alone, through the repository methods that say so, and labels their date.
    /// </summary>
    public const string FirstSeenFilter = "FirstSeenDocuments";

    /// <summary>The date with the word it stands for: "filed 2026-03-12" or "first seen 2026-03-12".</summary>
    public string DatedLabel =>
        (DocumentType?.DatedByFirstSeen == true ? "first seen " : "filed ")
        + ReportingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public DateOnly ReportingForDate { get; set; }

    /// <summary>
    /// The period the filing covers, or null when EDGAR states none (a registration statement,
    /// a tender offer, some proxies); <see cref="ReportingForDate"/> stores that absence as <see cref="DateOnly.MinValue"/>.
    /// </summary>
    /// <remarks>
    /// Also a generated column (<see cref="StatedPeriodSql"/>), so a query that groups or aggregates by
    /// period uses it: no date part of the stored -infinity converts to an integer.
    /// </remarks>
    public DateOnly? StatedReportingForDate
    {
        get => StatedPeriod(ReportingForDate);
        // EF maps only a property it can set; the value always follows ReportingForDate.
        private set { }
    }

    public static DateOnly? StatedPeriod(DateOnly reportingForDate) =>
        reportingForDate == DateOnly.MinValue ? null : reportingForDate;

    /// <summary><see cref="StatedPeriod"/> in SQL: Npgsql stores <see cref="DateOnly.MinValue"/> as -infinity.</summary>
    public const string StatedPeriodSql = "NULLIF(\"ReportingForDate\", '-infinity'::date)";

    public int LineCount { get; set; }

    /// <summary>
    /// When chunking completed, including deterministic zero-chunk outcomes such as blank text.
    /// Null means the document still needs chunking. Content replacement and explicit chunk resets
    /// clear this marker so the document returns to the pending queue.
    /// </summary>
    public DateTime? ChunkedAt { get; set; }

    /// <summary>
    /// How many chunking attempts for this document have failed. The pending queue stops
    /// selecting it at <see cref="MaxChunkAttempts"/> so a deterministically failing document
    /// cannot occupy a FIFO batch slot every cycle. A parked document (null
    /// <see cref="ChunkedAt"/> at the ceiling) stays queryable rather than being marked
    /// complete; content replacement and explicit chunk resets clear the counter together
    /// with <see cref="ChunkedAt"/> so the returning document gets a fresh budget.
    /// </summary>
    public int ChunkAttempts { get; set; }

    /// <summary>Retry ceiling for <see cref="ChunkAttempts"/>.</summary>
    public const int MaxChunkAttempts = 5;

    /// <summary>
    /// The chunker version this document's chunks were last held against, stamped as they commit or
    /// as the comparison ends. 0 for those chunked before versions were kept. Chunked documents
    /// below <see cref="OtherCutsChunkerVersion"/> have their stored text cut again and compared.
    /// </summary>
    public int ChunkerVersion { get; set; }

    /// <summary>
    /// Current chunker version: tables are cut at their rows. Raise it by two with a change to where
    /// text is cut or how a chunk's text is cleaned, which leaves the number below it for
    /// <see cref="OtherCutsChunkerVersion"/>: every chunked document is then compared again.
    /// </summary>
    public const int CurrentChunkerVersion = 2;

    /// <summary>
    /// Compared with the current chunker: every chunk says what its stretch of the text says, but
    /// the cuts are an earlier chunker's. The document is not read again unless a setting admits
    /// such chunks to be replaced.
    /// </summary>
    public const int OtherCutsChunkerVersion = CurrentChunkerVersion - 1;

    /// <summary>
    /// When comparing or replacing this document's chunks last failed; it then kept the chunks and
    /// the <see cref="ChunkerVersion"/> it had. Null once a comparison has ended.
    /// </summary>
    public DateTime? ChunkReplayFailedAt { get; set; }

    /// <summary>
    /// When a replay replaced this document's chunks, while any of the new ones still lacks its
    /// embedding; null otherwise. The replay counts these documents before it takes more.
    /// </summary>
    public DateTime? ChunkReplayAwaitingEmbeddingAt { get; set; }

    /// <summary>
    /// Version of the HTML-normalization and Markdown-conversion pipeline that produced
    /// <see cref="Content"/>. Existing rows default to 0; the backfill re-fetches their EDGAR
    /// submission and replaces the stored text when this is below
    /// <see cref="NormalizedContentBuilderVersion"/>.
    /// </summary>
    public int NormalizedContentVersion { get; set; }

    /// <summary>
    /// How many times re-normalizing this document has failed. The backfill stops selecting it
    /// at <see cref="MaxNormalizedContentAttempts"/> so one unavailable filing cannot starve the
    /// corpus sweep.
    /// </summary>
    public int NormalizedContentAttempts { get; set; }

    /// <summary>Retry ceiling for <see cref="NormalizedContentAttempts"/>.</summary>
    public const int MaxNormalizedContentAttempts = 5;

    /// <summary>
    /// Current stored-text pipeline version. Bump after a normalization or conversion change
    /// that must be applied to already-ingested EDGAR documents.
    /// </summary>
    public const int NormalizedContentBuilderVersion = 4;

    /// <summary>
    /// The first version any content builder stamps; a document below it never had its text
    /// rebuilt. ESEF text counts as readable from here, independent of the EDGAR version above.
    /// </summary>
    public const int FirstContentBuilderVersion = 1;

    // Inline reports below this generation replay the prose-layout fixes, readable ones included.
    public const int EsefContentBuilderVersion = 6;

    // A report stored with no text below this generation is built again, inline or JSON: from 7 a
    // report past the conversion limit has its text written as its markup is read, from 8 one whose
    // envelope opens with a byte-order mark too, and from 9 a JSON report without notes takes its
    // visual report's text. A report with text is never replayed for it, so this may run ahead of the
    // generation above.
    public const int EsefEmptyContentRecoveryVersion = 9;

    // What a build stamps: the latest ESEF generation, so a report built again is settled for both.
    public static int ContentBuilderVersion(DocumentType documentType) =>
        documentType?.IsEsef() == true
            ? Math.Max(EsefContentBuilderVersion, EsefEmptyContentRecoveryVersion)
            : NormalizedContentBuilderVersion;

    [MaxLength(2000)]
    public string SourceUrl { get; set; }

    /// <summary>
    /// SEC accession number of the source filing (globally unique, e.g.
    /// 0000320193-24-000123). Null for legacy rows and paper-only filings.
    /// Used to link structured financial facts back to their filing.
    /// </summary>
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>
    /// When EDGAR accepted the filing (UTC), read from the submission's SEC-HEADER at ingestion.
    /// Null for filings ingested before capture began and for documents that are not EDGAR filings.
    /// </summary>
    public DateTime? AcceptedAt { get; set; }

    /// <summary>
    /// Comma-joined SEC item numbers reported by this filing, e.g. <c>"2.02,9.01"</c> on an
    /// 8-K. Lets a consumer pick out earnings-release 8-Ks (Item 2.02 "Results of Operations
    /// and Financial Condition") without re-parsing. Null for forms that carry no items and
    /// for legacy rows ingested before capture; the empty string is the backfill's terminal
    /// "checked, nothing found in the feed" marker (consumers treat both as no items, but
    /// only null rows are still pending backfill).
    /// </summary>
    [MaxLength(256)]
    public string Items { get; set; }

    /// <summary>
    /// Tracks whether the filing's raw XBRL envelope has been captured. Defaults to
    /// <see cref="XbrlCaptureStatus.NotChecked"/> so existing rows and freshly-ingested
    /// documents are picked up by the backfill until examined.
    /// </summary>
    public XbrlCaptureStatus XbrlStatus { get; set; } = XbrlCaptureStatus.NotChecked;

    /// <summary>
    /// Which kind of XBRL envelope was captured. Null until <see cref="XbrlStatus"/> is
    /// <see cref="XbrlCaptureStatus.Captured"/>.
    /// </summary>
    public XbrlType? XbrlType { get; set; }

    /// <summary>
    /// The file holding the gzip-compressed raw XBRL envelope. Null when no envelope was
    /// captured (status <see cref="XbrlCaptureStatus.NotChecked"/> or
    /// <see cref="XbrlCaptureStatus.NotPresent"/>). The stored (compressed) size is
    /// <c>XbrlContent.Size</c>; the pre-compression size is <see cref="XbrlUncompressedSize"/>.
    /// </summary>
    public Guid? XbrlContentId { get; set; }
    public virtual File XbrlContent { get; set; }

    /// <summary>Size in bytes of the XBRL envelope before gzip compression. Null when none captured.</summary>
    public long? XbrlUncompressedSize { get; set; }

    /// <summary>
    /// The uncompressed size above which the extractor passes over an envelope, stamping its version all the same.
    /// </summary>
    public const long MaxParseableXbrlBytes = 50 * 1024 * 1024;

    /// <summary>
    /// How many times the backfill has tried (and failed to reach a terminal result) to
    /// capture this document's XBRL. The backfill stops selecting a document once this hits
    /// its retry ceiling, so a permanently-unfetchable filing can't starve the rest of the
    /// queue. Meaningful while <see cref="XbrlStatus"/> is
    /// <see cref="XbrlCaptureStatus.NotChecked"/>, or while the inline document-set recapture
    /// re-reads a captured filing; a finished re-read stamps the ceiling.
    /// </summary>
    public int XbrlCaptureAttempts { get; set; }

    /// <summary>
    /// Retry ceiling for <see cref="XbrlCaptureAttempts"/>: once a
    /// <see cref="XbrlCaptureStatus.NotChecked"/> document has failed to reach a terminal
    /// capture this many times it leaves the backfill working set, so a permanently
    /// unfetchable filing can't starve the rest of the queue.
    /// </summary>
    public const int MaxXbrlCaptureAttempts = 5;

    /// <summary>
    /// Version of the dimensional-fact extractor that last processed this document's
    /// captured XBRL envelope. 0 = never extracted; the extraction sweep selects
    /// <see cref="XbrlCaptureStatus.Captured"/> documents whose version is below the
    /// extractor's current one, so bumping the extractor version reprocesses the corpus
    /// (same pattern as the N-PORT / insider ParserVersion reprocess).
    /// </summary>
    public int XbrlFactsVersion { get; set; }

    /// <summary>Company calendar checkpoint observed when this extraction was attempted.</summary>
    [MaxLength(64)]
    public string XbrlCalendarEvidenceFingerprint { get; set; }

    /// <summary>
    /// How many times the dimensional-fact extraction has failed on this document. The
    /// sweep stops selecting a document at its retry ceiling so one unparseable envelope
    /// can't starve the queue. Only meaningful while <see cref="XbrlFactsVersion"/> is
    /// below the extractor's current version.
    /// </summary>
    public int XbrlFactsAttempts { get; set; }

    /// <summary>
    /// Extractor version whose failures <see cref="XbrlFactsAttempts"/> counts. A version that must
    /// re-read every report gives one an earlier version gave up on a fresh retry budget.
    /// </summary>
    public int XbrlFactsAttemptVersion { get; set; }

    /// <summary>Retry ceiling for <see cref="XbrlFactsAttempts"/>.</summary>
    public const int MaxXbrlFactsAttempts = 5;

    /// <summary>
    /// Version of the trading-arrangement reader that last read this document's captured
    /// envelope. 0 = never read; the reader selects captured 10-Q and 10-K documents below its
    /// current version, so bumping that version re-reads them (the same stamp as
    /// <see cref="XbrlFactsVersion"/>). A report that states no arrangement is stamped too.
    /// </summary>
    public int TradingPlansVersion { get; set; }

    /// <summary>
    /// How many times reading the trading arrangements has failed on this document; the reader
    /// stops selecting it at <see cref="MaxTradingPlansAttempts"/>.
    /// </summary>
    public int TradingPlansAttempts { get; set; }

    /// <summary>Retry ceiling for <see cref="TradingPlansAttempts"/>.</summary>
    public const int MaxTradingPlansAttempts = 5;

    // --- As-filed display HTML (the primary document + its displayable exhibits, stitched) ---
    // Kept SEPARATE from XbrlContent (which the dimensional-fact extractor parses): the as-filed
    // viewer needs the WHOLE filing — an 8-K's cover page PLUS its linked exhibits, e.g. the
    // Exhibit 99.1 press release — so a citation grounded in an exhibit can be pinpointed and the
    // cover page's exhibit links resolve in-page. Building it as its own artifact keeps display
    // enrichment from ever perturbing fact extraction. Only populated for filings that carry a
    // displayable exhibit or a periodic report; null otherwise.

    /// <summary>
    /// The file holding the gzip-compressed stitched as-filed HTML, or null when none was built
    /// (no displayable supported original, or not yet processed). The pre-compression size is
    /// <see cref="AsFiledHtmlUncompressedSize"/>.
    /// </summary>
    public Guid? AsFiledHtmlContentId { get; set; }
    public virtual File AsFiledHtmlContent { get; set; }

    /// <summary>Size in bytes of the stitched as-filed HTML before gzip compression. Null when none built.</summary>
    public long? AsFiledHtmlUncompressedSize { get; set; }

    /// <summary>
    /// The filing's own PDF when its primary document is one (an annual report to security holders,
    /// a paper filing); readers show it as the original. Null for every other filing.
    /// </summary>
    public Guid? AsFiledPdfContentId { get; set; }
    public virtual File AsFiledPdfContent { get; set; }

    /// <summary>
    /// Version of the as-filed HTML stitcher that last processed this document. 0 = never built.
    /// The backfill selects supported SEC documents whose version is below the builder's current one, so
    /// bumping the builder version re-stitches the corpus (same version-stamp redrain as the
    /// XBRL-facts extractor). A filing examined and found to carry no displayable original is
    /// stamped current with a null <see cref="AsFiledHtmlContentId"/> so it isn't re-fetched.
    /// </summary>
    public int AsFiledHtmlVersion { get; set; }

    /// <summary>
    /// How many times building the as-filed HTML (fetch/stitch) has failed for this document.
    /// The backfill stops selecting it at the ceiling so one unbuildable filing can't starve
    /// the queue.
    /// </summary>
    public int AsFiledHtmlAttempts { get; set; }

    /// <summary>Retry ceiling for <see cref="AsFiledHtmlAttempts"/>.</summary>
    public const int MaxAsFiledHtmlAttempts = 5;

    /// <summary>
    /// Current as-filed HTML stitcher version — the single source of truth for "which documents
    /// still need stitching". Lives here (Data) rather than in the worker so both the backfill
    /// work-set query and the backoffice "pending" metric can reference it without depending on
    /// the hosted-service assembly. Bump it after a stitcher change to re-stitch the corpus.
    /// </summary>
    /// <remarks>
    /// Bumped to 2 when the stitcher started downloading the filing's referenced images (8-K deck
    /// slides, logos) into <see cref="Images"/>; the backfill re-processes the corpus to pull
    /// images for filings stitched by the image-less v1 builder.
    /// </remarks>
    public const int AsFiledHtmlBuilderVersion = 2;

    // --- As-reported statement capture (SEC's pre-rendered R-files) ---
    // SEC renders each financial statement of an XBRL filing into an HTML table (R2.htm,
    // R3.htm…) from the filing's own presentation/calculation/label linkbases, and indexes
    // them in FilingSummary.xml. We capture FilingSummary + the "Statements" R-files here as
    // one gzip bundle (the network step), then a separate local parse step turns them into
    // ReportedFinancialStatement rows. Kept apart from XbrlContent (fact extraction) and
    // AsFiledHtmlContent (the human viewer) so presentation capture perturbs neither.

    /// <summary>
    /// Whether the filing's as-reported statement bundle has been captured. Default
    /// <see cref="XbrlCaptureStatus.NotChecked"/> is the backfill target;
    /// <see cref="XbrlCaptureStatus.Captured"/> and <see cref="XbrlCaptureStatus.NotPresent"/>
    /// (no FilingSummary / no XBRL) are terminal.
    /// </summary>
    public XbrlCaptureStatus ReportedStatementsStatus { get; set; } = XbrlCaptureStatus.NotChecked;

    /// <summary>
    /// The file holding the gzip bundle of FilingSummary.xml plus the "Statements" R-files,
    /// or null when none was captured. The pre-compression size is
    /// <see cref="ReportedStatementsUncompressedSize"/>.
    /// </summary>
    public Guid? ReportedStatementsContentId { get; set; }
    public virtual File ReportedStatementsContent { get; set; }

    /// <summary>Size in bytes of the R-file bundle before gzip compression. Null when none captured.</summary>
    public long? ReportedStatementsUncompressedSize { get; set; }

    /// <summary>
    /// How many times capturing the R-file bundle has failed for this document. The backfill
    /// stops selecting it at <see cref="MaxReportedStatementsCaptureAttempts"/> so a
    /// permanently-unfetchable filing can't starve the queue. Only meaningful while
    /// <see cref="ReportedStatementsStatus"/> is <see cref="XbrlCaptureStatus.NotChecked"/>.
    /// </summary>
    public int ReportedStatementsCaptureAttempts { get; set; }

    /// <summary>Retry ceiling for <see cref="ReportedStatementsCaptureAttempts"/>.</summary>
    public const int MaxReportedStatementsCaptureAttempts = 5;

    /// <summary>
    /// Version of the R-file parser that last reconstructed this document's statements from the
    /// captured bundle. 0 = never parsed; the parse sweep selects
    /// <see cref="XbrlCaptureStatus.Captured"/> documents whose version is below
    /// <see cref="ReportedStatementsParserVersion"/>, so bumping the parser re-derives the
    /// corpus offline without re-fetching EDGAR (same redrain as the XBRL-facts extractor).
    /// </summary>
    public int ReportedStatementsParseVersion { get; set; }

    /// <summary>
    /// How many times parsing the captured R-file bundle has failed for this document. The
    /// parse sweep stops selecting it at <see cref="MaxReportedStatementsParseAttempts"/> so
    /// one unparseable bundle can't starve the queue.
    /// </summary>
    public int ReportedStatementsParseAttempts { get; set; }

    /// <summary>
    /// Parser version whose failures <see cref="ReportedStatementsParseAttempts"/> counts.
    /// A version upgrade receives a fresh bounded retry budget.
    /// </summary>
    public int ReportedStatementsParseAttemptVersion { get; set; }

    /// <summary>
    /// Ownership evidence used by the last statement parse attempt. Null means the filing has
    /// never entered combined-filing statement processing.
    /// </summary>
    [MaxLength(320)]
    public string ReportedStatementsOwnershipKey { get; set; }

    /// <summary>Retry ceiling for <see cref="ReportedStatementsParseAttempts"/>.</summary>
    public const int MaxReportedStatementsParseAttempts = 5;

    /// <summary>
    /// Current R-file parser version — the single source of truth for "which captured filings
    /// still need (re)parsing". Lives here (Data) so both the parse work-set query and the
    /// backoffice "pending" metric can reference it without depending on the hosted-service
    /// assembly. Bump after a parser change to re-derive the corpus.
    /// </summary>
    // Version 6: a column footnote's header cell is no period column, so rows match their columns again.
    public const int ReportedStatementsParserVersion = 6;

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
