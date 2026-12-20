using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Models;
using Equibles.Integrations.Sec.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Reads the share class title of every stored 13D/13G filing that has none, newest first, and
/// writes only that title and how the read ended. A finite repair: the current writers record a
/// title outcome on every filing they read, and one they could not read is taken up once here.
/// </summary>
[Service]
public partial class Schedule13DGClassTitleReplayService
{
    private const string PrimaryDocument = "primary_doc.xml";

    // One document may fail on its own; a second failure in a row is an outage and ends the pass.
    private const int FailuresInARowThatEndAPass = 2;

    // Waits of 1, 2, 4, 8 and 16 hours: a filing is given up only after failing six separate reads
    // over at least 31 hours, longer than an EDGAR outage or a block of this address lasts.
    internal const int MaxFailedReads = 6;
    private static readonly TimeSpan FirstRetryWait = TimeSpan.FromHours(1);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ISecEdgarClient _edgarClient;
    private readonly Filing13DGXmlParser _parser;
    private readonly Filing13DGTextParser _textParser;
    private readonly BeneficialOwnershipDetailWriter _writer;
    private readonly ILogger<Schedule13DGClassTitleReplayService> _logger;
    private readonly TimeProvider _clock;

    public Schedule13DGClassTitleReplayService(
        EquiblesFinancialDbContext dbContext,
        ISecEdgarClient edgarClient,
        Filing13DGXmlParser parser,
        Filing13DGTextParser textParser,
        BeneficialOwnershipDetailWriter writer,
        ILogger<Schedule13DGClassTitleReplayService> logger,
        TimeProvider clock = null
    )
    {
        _dbContext = dbContext;
        _edgarClient = edgarClient;
        _parser = parser;
        _textParser = textParser;
        _writer = writer;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Reads up to <paramref name="maxFilings"/> filings and returns true when the worker should
    /// continue at once: more are due and EDGAR is answering.
    /// </summary>
    public async Task<bool> ReplayTitles(int maxFilings, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        // A filing with a share count but no title cannot be stored today (the count reader needs
        // the title); if one ever is, it stays unread and visible, as the writer would refuse it.
        var candidates = await _dbContext
            .Set<BeneficialOwnershipFiling>()
            .AsNoTracking()
            .Where(filing =>
                filing.SecuritiesClassTitle == null
                && filing.IssuerSuppliedSharesOutstanding == null
                && (
                    filing.ClassTitleReadStatus == null
                    || (
                        filing.ClassTitleReadStatus == ClassTitleReadStatus.RetryPending
                        && filing.ClassTitleRetryAt <= now
                    )
                )
            )
            // Unread filings first, whatever their date: filings that keep failing can then never
            // end a pass ahead of one that was not tried. Retries follow, longest due first.
            .OrderBy(filing => filing.ClassTitleReadStatus != null)
            .ThenBy(filing => filing.ClassTitleRetryAt)
            .ThenByDescending(filing => filing.FilingDate)
            .ThenByDescending(filing => filing.AccessionNumber)
            .Select(filing => new ClassTitleCandidate(
                filing.AccessionNumber,
                filing.FilingType,
                filing.IsAmendment,
                filing.FilingDate,
                filing.FilerCik ?? filing.IssuerCik,
                filing.ParserVersion != null,
                filing.IsUnreadable && filing.ParserVersion == null,
                filing.ClassTitleFailedReads
            ))
            .Take(maxFilings + 1)
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return false;

        var counts = new Dictionary<ClassTitleReadStatus, int>();
        var failuresInARow = 0;
        foreach (var candidate in candidates.Take(maxFilings))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClassTitleReadStatus status;
            try
            {
                (status, var title) = await Read(candidate, cancellationToken);
                await _writer.WriteClassTitle(
                    candidate.AccessionNumber,
                    status,
                    title,
                    null,
                    candidate.FailedReads,
                    cancellationToken
                );
                failuresInARow = 0;
            }
            catch (Exception exception)
                when (!cancellationToken.IsCancellationRequested
                    && (
                        exception is not OperationCanceledException
                        || exception.InnerException is TimeoutException
                    )
                )
            {
                // The client also cancels on the host's stop, before this token does. Only a
                // request timeout is a failed read; any other cancellation leaves the filing as is.
                var failedReads = candidate.FailedReads + 1;
                status =
                    failedReads < MaxFailedReads
                        ? ClassTitleReadStatus.RetryPending
                        : ClassTitleReadStatus.Abandoned;
                DateTime? retryAt =
                    status == ClassTitleReadStatus.RetryPending
                        ? _clock.GetUtcNow().UtcDateTime + RetryWait(failedReads)
                        : null;
                _logger.LogWarning(
                    exception,
                    "13D/13G class title of {Accession} could not be read ({FailedReads} of {MaxFailedReads}); next read {RetryAt}",
                    candidate.AccessionNumber,
                    failedReads,
                    MaxFailedReads,
                    retryAt
                );
                failuresInARow++;
                await _writer.WriteClassTitle(
                    candidate.AccessionNumber,
                    status,
                    null,
                    retryAt,
                    failedReads,
                    cancellationToken
                );
            }

            counts[status] = counts.GetValueOrDefault(status) + 1;
            if (failuresInARow == FailuresInARowThatEndAPass)
                break;
        }

        _logger.LogInformation(
            "13D/13G class title replay stored {Stated} titles; {NotStated} filings state none, {Refused} were refused, {Retrying} will be retried and {Abandoned} were given up",
            counts.GetValueOrDefault(ClassTitleReadStatus.Stated),
            counts.GetValueOrDefault(ClassTitleReadStatus.NotStated),
            counts.GetValueOrDefault(ClassTitleReadStatus.Refused),
            counts.GetValueOrDefault(ClassTitleReadStatus.RetryPending),
            counts.GetValueOrDefault(ClassTitleReadStatus.Abandoned)
        );
        return candidates.Count > maxFilings && failuresInARow < FailuresInARowThatEndAPass;
    }

    internal static TimeSpan RetryWait(int failedReads) =>
        FirstRetryWait * Math.Pow(2, failedReads - 1);

    // Returns a final outcome; a failure that may pass is thrown.
    private async Task<(ClassTitleReadStatus Status, string Title)> Read(
        ClassTitleCandidate candidate,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(candidate.Cik))
            return (ClassTitleReadStatus.Refused, null);

        var outcome = await ReadDocument(candidate, candidate.IsTextFiling, cancellationToken);
        // An unreadable filing without a text reader version may be of either kind, and its date
        // does not tell, because voluntary XML filings predate the mandate.
        if (outcome.Status == ClassTitleReadStatus.Refused && candidate.IsFormatUnknown)
            outcome = await ReadDocument(candidate, isText: true, cancellationToken);
        return outcome;
    }

    private async Task<(ClassTitleReadStatus Status, string Title)> ReadDocument(
        ClassTitleCandidate candidate,
        bool isText,
        CancellationToken cancellationToken
    )
    {
        byte[] bytes;
        try
        {
            bytes = await _edgarClient.GetDocumentFileBytesBehindOthers(
                candidate.Cik,
                candidate.AccessionNumber,
                isText ? $"{candidate.AccessionNumber}.txt" : PrimaryDocument,
                cancellationToken
            );
        }
        catch (HttpRequestException exception)
            when (!Schedule13DGCoverageService.IsOutage(exception)
                && exception.StatusCode != HttpStatusCode.RequestTimeout
            )
        {
            _logger.LogInformation(
                "EDGAR refused 13D/13G {Accession} ({Status})",
                candidate.AccessionNumber,
                exception.StatusCode
            );
            return (ClassTitleReadStatus.Refused, null);
        }

        // The client answers a 404 with no bytes.
        if (bytes == null || bytes.Length == 0)
            return (ClassTitleReadStatus.Refused, null);

        var content = Schedule13DGCoverageService.DecodeSubmission(bytes);
        // Neither document is ever a bare web page, so this is EDGAR's own notice, not the filing.
        if (WebPage().IsMatch(content))
            throw new InvalidDataException("EDGAR served a web page in place of the filing");

        if (!TryReadTitle(candidate, isText, content, out var title))
            return (ClassTitleReadStatus.Refused, null);
        return string.IsNullOrWhiteSpace(title)
            ? (ClassTitleReadStatus.NotStated, null)
            : (ClassTitleReadStatus.Stated, title);
    }

    private bool TryReadTitle(
        ClassTitleCandidate candidate,
        bool isText,
        string content,
        out string title
    )
    {
        title = null;
        try
        {
            if (!isText)
            {
                title = _parser
                    .ParseFiling(
                        content,
                        candidate.AccessionNumber,
                        candidate.Cik,
                        candidate.FilingDate
                    )
                    .SecuritiesClassTitle;
                return true;
            }

            var parse = _textParser.Parse(
                content,
                candidate.AccessionNumber,
                candidate.FilingDate,
                Schedule13DGCoverageService.TextFormType(
                    candidate.FilingType,
                    candidate.IsAmendment
                )
            );
            title = parse.Filing.SecuritiesClassTitle;
            return !parse.IsRefused;
        }
        catch (Exception exception) when (exception is XmlException or FormatException)
        {
            // Parsing the same bytes again fails the same way.
            _logger.LogWarning(
                exception,
                "13D/13G {Accession} cannot be parsed for its class title",
                candidate.AccessionNumber
            );
            return false;
        }
    }

    [GeneratedRegex(@"\A[\s\uFEFF]*<(?:!DOCTYPE\s+html|html)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WebPage();
}
