using System.IO.Compression;
using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Reads the filed 13F submissions of every SEC 13F data set that can cover a stored 13F book and
/// has not been read yet, newest first. It reaches back to the oldest stored book, further than
/// the holdings import's own window, and confirms the filings the import records in between.
/// </summary>
[Service]
public class Form13FSubmissionSyncService
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly HoldingsDataSetClient _dataSets;
    private readonly TsvParser _tsvParser;
    private readonly ILogger<Form13FSubmissionSyncService> _logger;

    public Form13FSubmissionSyncService(
        EquiblesFinancialDbContext dbContext,
        HoldingsDataSetClient dataSets,
        TsvParser tsvParser,
        ILogger<Form13FSubmissionSyncService> logger
    )
    {
        _dbContext = dbContext;
        _dataSets = dataSets;
        _tsvParser = tsvParser;
        _logger = logger;
    }

    /// <summary>
    /// Reads up to <paramref name="maxDataSets"/> unread data sets one at a time, with
    /// <paramref name="pause"/> between downloads, and returns how many were read.
    /// </summary>
    public async Task<int> SyncMissing(
        int maxDataSets,
        TimeSpan pause,
        CancellationToken cancellationToken
    )
    {
        var pending = (await FindUnread(cancellationToken)).Take(maxDataSets).ToList();
        var imported = 0;
        foreach (var (index, fileName) in pending.Index())
        {
            if (index > 0)
                await Task.Delay(pause, cancellationToken);
            try
            {
                using var archive = await _dataSets.DownloadDataSet(fileName, cancellationToken);
                await Import(archive, fileName, cancellationToken);
                imported++;
            }
            catch (HttpRequestException exception)
                when (exception.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogInformation(
                    "Data set {FileName} is not published by the SEC yet; its 13F submissions wait for the next cycle",
                    fileName
                );
            }
            catch (InvalidDataException exception)
            {
                // One unreadable archive must not hold back the others; it is retried next cycle.
                _logger.LogError(
                    exception,
                    "Could not read the 13F submissions of {FileName}; retrying next cycle",
                    fileName
                );
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                // A refusal or an outage meets every archive alike, so the pass asks for no more.
                _logger.LogWarning(
                    exception,
                    "SEC did not serve {FileName}; the unread 13F data sets wait for the next cycle",
                    fileName
                );
                break;
            }
        }

        return imported;
    }

    private async Task<List<string>> FindUnread(CancellationToken cancellationToken)
    {
        var oldestBook = await _dbContext
            .Set<InstitutionalFiling>()
            .Where(filing => filing.FilingType == FilingType.Form13F)
            .MinAsync(filing => (DateOnly?)filing.ReportDate, cancellationToken);
        if (oldestBook == null)
            return [];

        var read = await _dbContext
            .Set<Form13FSubmission>()
            .Where(submission => submission.DataSetFileName != null)
            .Select(submission => submission.DataSetFileName)
            .Distinct()
            .ToListAsync(cancellationToken);
        return HoldingsDataSetClient
            .GetDataSetFileNames(oldestBook.Value.ToDateTime(TimeOnly.MinValue))
            .Except(read)
            .Reverse()
            .ToList();
    }

    /// <summary>
    /// Stores every 13F holdings report the archive lists, in one transaction: the stored rows are
    /// themselves the record that the data set has been read.
    /// </summary>
    public async Task<int> Import(
        ZipArchive archive,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        var submissions = await Form13FSubmissionReader.Read(archive, fileName, _tsvParser);

        var strategy = _dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(
                cancellationToken
            );
            await Form13FSubmissionWriter.Record(_dbContext, submissions, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });

        _logger.LogInformation(
            "Read {Count} filed 13F submissions from {FileName}",
            submissions.Count,
            fileName
        );
        return submissions.Count;
    }
}
