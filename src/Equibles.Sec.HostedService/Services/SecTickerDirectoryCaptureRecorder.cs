using Equibles.CommonStocks.BusinessLogic.IdentityEvidence;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Keeps every read of SEC's ticker directory as an <see cref="IdentityCapture"/>. The dated spans
/// of <see cref="SecTickerDirectoryObservation"/> cannot tell a day the directory was read and said
/// the same from a day it was not read. The file states no security type and no date, so no row
/// qualifies as evidence of a share, and a capture speaks for its own capture time only.
/// </summary>
[Service(ServiceLifetime.Singleton, typeof(ISecTickerDirectoryCaptureSink))]
public class SecTickerDirectoryCaptureRecorder(
    IdentityCaptureRecorder recorder,
    ErrorReporter errorReporter,
    ILogger<SecTickerDirectoryCaptureRecorder> logger
) : ISecTickerDirectoryCaptureSink
{
    public const string FeedKey = "sec-ticker-exchange-directory";

    /// <summary>Bumped whenever the rows kept, or a field of them, change for the same file.</summary>
    public const int ParserVersion = 1;

    public async Task Captured(SecTickerDirectoryCapture capture)
    {
        try
        {
            var recorded = await recorder.Record(Attempt(capture));
            if (recorded.FailureCode == IdentityCaptureFailure.NotStorable)
                await Report(
                    $"The directory read of {recorded.CapturedAt:O} states a row no column can hold and is stored as refused",
                    null
                );
        }
        // No token reaches the store, so a cancellation from it is a failure like any other; let
        // through, it would replace the directory or the caller's own exception.
        catch (Exception ex)
        {
            logger.LogError(ex, "Error recording a capture of the SEC ticker directory");
            await Report(ex.ToSummaryMessage(), ex.ToString());
        }
    }

    // In text: the reporter drops an OperationCanceledException handed to it as an exception.
    private Task Report(string message, string details) =>
        errorReporter.Report(
            ErrorSource.DocumentScraper,
            "SecTickerDirectory.RecordCapture",
            message,
            details
        );

    private static IdentityCaptureAttempt Attempt(SecTickerDirectoryCapture capture)
    {
        var (outcome, failure) = capture switch
        {
            { Abandoned: true, Failure: { } exception } => (
                IdentityCaptureOutcome.Abandoned,
                IdentityCaptureFailure.Of(exception)
            ),
            { Failure: { } exception, Sha256: null } => (
                IdentityCaptureOutcome.DownloadFailed,
                IdentityCaptureFailure.Of(exception)
            ),
            // The only failure after the file is in hand is that it does not parse.
            { Failure: { } exception } => (
                IdentityCaptureOutcome.Refused,
                new IdentityCaptureFailure(
                    IdentityCaptureFailure.InvalidContent,
                    exception.GetType().Name
                )
            ),
            { Rows: null } => (
                IdentityCaptureOutcome.Refused,
                new IdentityCaptureFailure(IdentityCaptureFailure.LayoutChanged)
            ),
            _ => (IdentityCaptureOutcome.Accepted, null),
        };
        return new IdentityCaptureAttempt
        {
            FeedKey = FeedKey,
            SubjectKey = capture.Url.Segments[^1],
            SourceUrl = capture.Url,
            RequestedAt = capture.RequestedAt,
            RequestsSent = capture.RequestsSent,
            LastRequestSentAt = capture.LastRequestSentAt,
            CapturedAt = capture.CompletedAt ?? capture.RequestedAt,
            ParserVersion = ParserVersion,
            Outcome = outcome,
            Failure = failure,
            Sha256 = capture.Sha256,
            HttpLastModified = capture.LastModified,
            HttpETag = capture.ETag,
            RowsRead = capture.RowsRead,
            RowsUnusable = capture.RowsUnusable,
            Statements = (capture.Rows ?? [])
                .Select(row => new IdentityStatement(IdentityEvidenceStanding.SecurityTypeNotStated)
                {
                    Cik = row.Cik,
                    Symbol = row.Ticker,
                    Venue = row.Exchange,
                    Name = row.Name,
                })
                .ToList(),
        };
    }
}
