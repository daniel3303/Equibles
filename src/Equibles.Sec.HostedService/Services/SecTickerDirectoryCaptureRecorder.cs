using Equibles.CommonStocks.BusinessLogic.IdentityEvidence;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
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
            await recorder.Record(Attempt(capture));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error recording a capture of the SEC ticker directory");
            await errorReporter.Report(
                ErrorSource.DocumentScraper,
                "SecTickerDirectory.RecordCapture",
                ex
            );
        }
    }

    private static IdentityCaptureAttempt Attempt(SecTickerDirectoryCapture capture)
    {
        var (outcome, failure) = capture switch
        {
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
            CapturedAt = capture.CompletedAt ?? capture.RequestedAt,
            ParserVersion = ParserVersion,
            Outcome = outcome,
            Failure = failure,
            Sha256 = capture.Sha256,
            HttpLastModified = capture.LastModified,
            HttpETag = capture.ETag,
            RowsRead = capture.RowsRead,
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
