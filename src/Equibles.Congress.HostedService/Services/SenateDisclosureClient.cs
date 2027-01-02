using System.Globalization;
using Equibles.Congress.Data.Models;
using Equibles.Congress.HostedService.Models;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Newtonsoft.Json;
using static Equibles.Congress.HostedService.Services.DisclosureParsingHelper;

namespace Equibles.Congress.HostedService.Services;

[Service]
public class SenateDisclosureClient : IAsyncDisposable
{
    private static readonly IRateLimiter RateLimiter = new RateLimiter(
        maxRequests: 5,
        timeWindow: TimeSpan.FromSeconds(1)
    );
    private const int MaxRetries = 3;

    private const string BaseUrl = "https://efdsearch.senate.gov";
    private const string SearchDataUrl = BaseUrl + "/search/report/data/";
    private const string PaperReportPath = "/search/view/paper/";
    private const string PtrReportTypeFilter = "[11]"; // Periodic Transaction Report

    private readonly ISenateBrowserSession _session;
    private readonly ILogger<SenateDisclosureClient> _logger;

    public SenateDisclosureClient(
        ISenateBrowserSession session,
        ILogger<SenateDisclosureClient> logger
    )
    {
        _session = session;
        _logger = logger;
    }

    public async Task<DisclosureFetchResult> GetRecentTransactions(
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlySet<string> processedSourceIds,
        CancellationToken ct
    )
    {
        await _session.EnsureAuthenticated(ct);

        var search = await SearchPtrReports(fromDate, toDate, ct);
        var newReports = search
            .Reports.Where(r => !processedSourceIds.Contains(r.SourceId))
            .ToList();
        _logger.LogInformation(
            "Found {Count} Senate PTR reports between {From} and {To} ({New} not yet ingested)",
            search.Reports.Count,
            fromDate,
            toDate,
            newReports.Count
        );

        var result = new DisclosureFetchResult { IsComplete = search.IsComplete };

        foreach (var report in newReports)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (report.PaperReportId != null)
                {
                    result.ProcessedFilings.Add(
                        new ProcessedFiling(
                            report.SourceId,
                            report.DateSubmitted,
                            0,
                            Verdict: CongressionalFilingVerdict.UnreadablePaper
                        )
                    );
                    continue;
                }

                var reportTxns = await FetchAndParseReport(report, ct);
                foreach (var txn in reportTxns)
                {
                    txn.SourceId = report.SourceId;
                    txn.FilingKind = CongressionalFilingKind.SenatePeriodicTransactionReport;
                }
                result.Transactions.AddRange(reportTxns);
                result.ProcessedFilings.Add(
                    new ProcessedFiling(
                        report.SourceId,
                        report.DateSubmitted,
                        reportTxns.Count,
                        Verdict: CongressionalFilingVerdict.Parsed
                    )
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.IsComplete = false;
                // Not recorded as processed — the report retries next cycle.
                _logger.LogWarning(
                    ex,
                    "Failed to parse Senate report for {Member} at {Url}",
                    report.MemberName,
                    report.ReportUrl
                );
            }
        }

        _logger.LogInformation(
            "Parsed {Count} transactions from {ReportCount} new Senate PTR reports",
            result.Transactions.Count,
            newReports.Count
        );
        return result;
    }

    private async Task<SenateReportSearchResult> SearchPtrReports(
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        var reports = new List<SenateReport>();
        var isComplete = true;
        var start = 0;
        int? expectedTotal = null;
        const int pageSize = 100;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var formFields = new Dictionary<string, string>
            {
                ["report_types"] = PtrReportTypeFilter,
                ["filer_types"] = "[]",
                // eFD expects US-format dates; "/" in a custom format is the
                // culture date-separator placeholder, so pin the invariant
                // culture or a de-DE host posts "01.01.2025" (GH-3660).
                ["submitted_start_date"] =
                    $"{from.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)} 00:00:00",
                ["submitted_end_date"] =
                    $"{to.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)} 23:59:59",
                ["first_name"] = "",
                ["last_name"] = "",
                ["senator_state"] = "",
                ["start"] = start.ToString(),
                ["length"] = pageSize.ToString(),
            };

            var json = await FetchWithRetry(SearchDataUrl, formFields, ct);
            var result = JsonConvert.DeserializeObject<SenateSearchResponse>(json);
            if (result == null)
                throw new InvalidDataException("Senate PTR search returned no JSON envelope");

            expectedTotal ??= result.RecordsTotal;
            if (result.RecordsTotal != expectedTotal)
            {
                throw new InvalidDataException(
                    $"Senate PTR search total changed from {expectedTotal} to {result.RecordsTotal} at offset {start}"
                );
            }

            if (result.Data.Count == 0)
            {
                if (start < result.RecordsTotal)
                {
                    throw new InvalidDataException(
                        $"Senate PTR search returned an empty page at {start} of {result.RecordsTotal}"
                    );
                }
                break;
            }

            if (start + result.Data.Count > result.RecordsTotal)
            {
                throw new InvalidDataException(
                    $"Senate PTR search returned {result.Data.Count} rows at {start} for a total of {result.RecordsTotal}"
                );
            }

            foreach (var row in result.Data)
            {
                var report = ParseReportRow(row);
                if (report != null)
                {
                    reports.Add(report);
                }
                else if (!IsIntentionalPaperFiling(row))
                {
                    isComplete = false;
                    _logger.LogWarning("Skipping malformed Senate PTR search row");
                }
            }

            _logger.LogDebug(
                "Senate PTR search: fetched {Start}-{End} of {Total}",
                start,
                start + result.Data.Count,
                result.RecordsTotal
            );

            start += result.Data.Count;
            if (start >= result.RecordsTotal)
                break;
        }

        return new SenateReportSearchResult(reports, isComplete);
    }

    private SenateReport ParseReportRow(List<string> row)
    {
        if (row is not { Count: >= 5 })
            return null;

        var reportUrl = GetReportUrl(row[3]);
        if (reportUrl == null)
            return null;

        // eFD dates are US MM/dd/yyyy — parse culture-pinned, not with the
        // host culture (GH-3659).
        var dateSubmitted = ParseDate(row[4]?.Trim());
        if (dateSubmitted == null)
        {
            _logger.LogDebug("Skipping Senate report with unparseable date: {Date}", row[4]);
            return null;
        }

        if (IsPaperReportUrl(reportUrl))
        {
            // Paper filings are identified from the search row. The viewer stays outside the
            // fetch path even if the row lacks a usable identifier or submission date.
            var path = new Uri(reportUrl).AbsolutePath;
            if (!path.StartsWith(PaperReportPath, StringComparison.OrdinalIgnoreCase))
                return null;

            var id = path[PaperReportPath.Length..].TrimEnd('/');
            return Guid.TryParseExact(id, "D", out _)
                ? new SenateReport(null, reportUrl, dateSubmitted.Value, id)
                : null;
        }

        var firstName = row[0]?.Trim() ?? "";
        var lastName = row[1]?.Trim() ?? "";
        var memberName = NormalizeMemberName($"{firstName} {lastName}");
        return string.IsNullOrEmpty(memberName)
            ? null
            : new SenateReport(memberName, reportUrl, dateSubmitted.Value);
    }

    private static bool IsIntentionalPaperFiling(IReadOnlyList<string> row) =>
        row is { Count: >= 4 } && IsPaperReportUrl(GetReportUrl(row[3]));

    private static bool IsPaperReportUrl(string url) =>
        url?.Contains("/view/paper/", StringComparison.OrdinalIgnoreCase) == true;

    private static string GetReportUrl(string linkHtml)
    {
        var hrefMatch = HrefRegex().Match(linkHtml ?? "");
        if (!hrefMatch.Success)
            return null;

        var path = hrefMatch.Groups[1].Value;
        var reportUrl = path.StartsWith("http") ? path : BaseUrl + path;
        return IsValidDisclosureUrl(reportUrl, BaseUrl) ? reportUrl : null;
    }

    private sealed record SenateReportSearchResult(
        IReadOnlyList<SenateReport> Reports,
        bool IsComplete
    );

    private async Task<List<DisclosureTransaction>> FetchAndParseReport(
        SenateReport report,
        CancellationToken ct
    )
    {
        var html = await FetchWithRetry(report.ReportUrl, ct: ct);
        var parsed = ParseTransactionsFromHtmlWithShape(
            html,
            report.MemberName,
            CongressPosition.Senator,
            report.DateSubmitted,
            _logger
        );
        if (
            !parsed.HasTransactionTable
            || parsed.RecognizedSourceRowCount == 0
            || parsed.RejectedSourceRowCount > 0
        )
        {
            throw new InvalidDataException(
                $"Senate PTR report {report.SourceId} has no recognized transaction rows"
            );
        }

        return parsed.Transactions;
    }

    /// <summary>
    /// Issues a request through the browser session with retry logic. Pass
    /// formFields for POST, or null for GET.
    /// </summary>
    private async Task<string> FetchWithRetry(
        string url,
        Dictionary<string, string> formFields = null,
        CancellationToken ct = default
    )
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await RateLimiter.WaitAsync();

            SenateFetchResult result;
            try
            {
                result = await _session.Fetch(url, formFields, ct);
            }
            catch (SenateBrowserException ex)
            {
                if (attempt >= MaxRetries)
                {
                    _logger.LogError(
                        ex,
                        "Browser fetch failed for {Url} after {Attempts} attempt(s)",
                        url,
                        attempt + 1
                    );
                    throw;
                }
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    "Browser fetch error for {Url}, retrying in {Delay}s (attempt {Attempt}/{MaxRetries}): {Message}",
                    url,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries,
                    ex.Message
                );
                await Task.Delay(delay, ct);
                continue;
            }

            var status = result.Status;
            var body = result.Body;

            var isRetryable = status == 429 || status >= 500;
            if (isRetryable && attempt < MaxRetries)
            {
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    "Senate eFD returned {Status} for {Url}, retrying in {Delay}s (attempt {Attempt}/{MaxRetries})",
                    status,
                    url,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );

                if (status == 429)
                    RateLimiter.PauseFor(delay);

                await Task.Delay(delay, ct);
                continue;
            }

            if (status is < 200 or >= 300)
            {
                _logger.LogError(
                    "Senate eFD returned HTTP {Status} for {Url} after {Attempts} attempt(s)",
                    status,
                    url,
                    attempt + 1
                );
                throw new HttpRequestException(
                    $"Senate eFD returned HTTP {status} for {url} (after {attempt + 1} attempt(s))"
                );
            }

            return body;
        }

        throw new HttpRequestException(
            $"Max retries ({MaxRetries}) exceeded for Senate eFD request: {url}"
        );
    }

    // Thin forwarder so existing reflection-based backoff tests still find the method.
    private static TimeSpan ExponentialBackoff(int attempt) => RetryBackoff.Exponential(attempt);

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _session.DisposeAsync();
    }

    private sealed record SenateReport(
        string MemberName,
        string ReportUrl,
        DateOnly DateSubmitted,
        string PaperReportId = null
    )
    {
        public string SourceId => PaperReportId ?? ExtractReportId(ReportUrl);
    }
}
