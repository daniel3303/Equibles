using Equibles.Integrations.Sec.Models;
using Equibles.Integrations.Sec.Models.Responses;

namespace Equibles.Integrations.Sec.Contracts;

public interface ISecEdgarClient
{
    Task<List<CompanyInfo>> GetActiveCompanies();

    /// <summary>
    /// The registrants SEC's ticker directory lists only with a blank exchange, each with those
    /// tickers. <see cref="GetActiveCompanies"/> leaves them out; a caller admits one only on other
    /// evidence of an exchange listing.
    /// </summary>
    Task<List<CompanyInfo>> GetUnlistedTickerRegistrants();

    /// <summary>
    /// Fetches SEC's fund-class ticker directory (company_tickers_mf.json): one row per registered
    /// fund share class with its series id and trading symbol. The authoritative ticker source for
    /// mutual funds and ETFs, whose NPORT-P filings carry no trading symbol of their own.
    /// </summary>
    Task<List<FundClassTicker>> GetFundClassTickers();
    Task<string> GetEntityType(string cik);
    Task<CompanyMetadata> GetCompanyMetadata(string cik);

    /// <summary>
    /// Returns SEC-reported former names from the requested registrant's submissions payload.
    /// Rejects a missing or conflicting payload CIK; dates retain SEC's original spelling.
    /// </summary>
    Task<List<CompanyFormerName>> GetFormerCompanyNames(
        string cik,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// A company's filings, optionally only those whose EDGAR form string equals
    /// <paramref name="edgarForm"/> exactly (e.g. <c>"10-K"</c>, <c>"SC TO-T/A"</c>).
    /// </summary>
    Task<List<FilingData>> GetCompanyFilings(
        string cik,
        string edgarForm = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null
    );
    Task<string> GetDocumentContent(
        string accessionNumber,
        string cik,
        CancellationToken cancellationToken = default
    );
    Task<string> GetDocumentContent(FilingData filing);

    /// <summary>
    /// <see cref="GetDocumentContent(string, string, CancellationToken)"/> for a replay of stored
    /// filings: sent only while no other SEC request of this process is waiting for its turn, and a
    /// passing failure is tried once more, at most 30 seconds later. A 403 or 429 is never tried
    /// again; it pauses every SEC request as usual and throws <see cref="SecRefusedException"/>.
    /// </summary>
    Task<string> GetDocumentContentForReplay(
        string accessionNumber,
        string cik,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches SEC's pre-parsed, standardized XBRL facts for a company
    /// (Company Facts API). Returns null when the company has no XBRL facts
    /// (404) or the payload cannot be parsed.
    /// </summary>
    Task<CompanyFactsResponse> GetCompanyFacts(string cik);

    /// <summary>
    /// Fetches a single artifact (e.g. an attached PDF) inside a filing by filename,
    /// using the per-file URL pattern /Archives/edgar/data/{cik}/{accession-no-dashes}/{filename}.
    /// </summary>
    Task<byte[]> GetDocumentFileBytes(
        string cik,
        string accessionNumber,
        string filename,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="GetDocumentFileBytes"/> for a backfill: each request is sent only while no other
    /// SEC request of this process is waiting for its turn.
    /// </summary>
    Task<byte[]> GetDocumentFileBytesBehindOthers(
        string cik,
        string accessionNumber,
        string filename,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Downloads a file from sec.gov with rate limiting, retries, and 429 handling.
    /// Use this for any SEC download (FTD files, 13F data sets, etc.).
    /// </summary>
    Task<Stream> DownloadStream(string url);

    /// <summary>
    /// Downloads <paramref name="count"/> bytes of a sec.gov file from <paramref name="offset"/>
    /// with the same rate limiting and retries, and returns them with the file's total length, so
    /// a caller can read a few entries of a large archive without downloading all of it. Throws
    /// when SEC answers without honouring the range.
    /// </summary>
    Task<SecByteRange> DownloadRange(
        string url,
        long offset,
        int count,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches SEC EDGAR's daily form index for a single calendar day — every
    /// submission accepted that day, by any filer. Returns an empty list for
    /// non-publishing days (weekends/holidays → 404), so callers can sweep a
    /// date range without special-casing.
    /// </summary>
    Task<List<EdgarDailyIndexEntry>> GetDailyIndex(
        DateOnly date,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Like <see cref="GetDailyIndex"/> but keeps every submission whose form
    /// type starts with any of <paramref name="formPrefixes"/> (e.g.
    /// "SCHEDULE 13D", "SCHEDULE 13G"), letting non-13F sweeps reuse the same
    /// fetch, throttle handling and parsing.
    /// </summary>
    Task<List<EdgarDailyIndexEntry>> GetDailyIndexForForms(
        DateOnly date,
        IReadOnlyCollection<string> formPrefixes,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Lists the artifact file names inside a single filing via its
    /// <c>index.json</c>. Used to locate <c>primary_doc.xml</c> and the
    /// information-table XML of a 13F-HR submission.
    /// </summary>
    Task<List<string>> GetFilingArtifactNames(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches a filing's index page (<c>{accession}-index.htm</c>), the one EDGAR file that states
    /// each document's type (EX-21, EX-10.1, ...) beside its file name. Null when EDGAR publishes
    /// no index page for the filing.
    /// </summary>
    Task<string> GetFilingIndexPage(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Whether EDGAR still publishes the filing's directory. Only a 404 answers false; any
    /// other failure throws, so an unreachable directory never reads as a removed filing.
    /// </summary>
    Task<bool> FilingExists(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Fetches one page of EDGAR's "Latest Filings" ATOM feed — the real-time
    /// stream of accepted submissions across all filers. The feed is a rolling
    /// window of the most recent entries only, so callers that must not miss a
    /// filing have to reconcile against the daily index; this is the
    /// low-latency discovery layer, never the source of truth.
    /// </summary>
    Task<List<EdgarRecentFilingEntry>> GetRecentFilings(
        int start = 0,
        int count = 100,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the most recent <c>reportDate</c> for a given form type from the
    /// SEC submissions feed's <c>filings.recent</c> section. Uses the cached
    /// submissions payload when available (zero extra SEC requests after
    /// <see cref="GetCompanyMetadata"/>). Only examines recent filings — no
    /// archive fetching. Returns null when no filing of the given type exists.
    /// </summary>
    Task<DateOnly?> GetMostRecentReportDate(string cik, string edgarForm);
}
