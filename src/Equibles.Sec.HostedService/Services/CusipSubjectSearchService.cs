using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Asks SEC's full-text search which Schedule 13D and 13G filings name each candidate number, and
/// stores the hits of the reads that are whole. What they say about the number is judged elsewhere.
/// </summary>
[Service]
public class CusipSubjectSearchService(
    IServiceScopeFactory scopeFactory,
    ISecFullTextSearchClient search,
    ErrorReporter errorReporter,
    TimeProvider timeProvider,
    ILogger<CusipSubjectSearchService> logger
)
{
    public const int RequestsPerPass = 300;

    /// <summary>The <see cref="BackfillState"/> row that says when SEC last refused a search.</summary>
    public const string RefusalStateName = "Sec.CusipSubjectSearch.Refused";

    // A filing made more than this after a number's last day is no evidence about it.
    private const int EvidenceDays = 120;

    private const int DaysBetweenReads = 30;
    private const int FailedReadsBeforeStop = 5;

    // SEC stops counting, and paging, here.
    private const int MostHits = 10_000;

    private static readonly TimeSpan RefusalPause = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);

    // SEC indexes the text of filings from this year. A number's fails can begin years after its
    // filings do, so its first settlement day would cut evidence off.
    private static readonly DateOnly From = new(2001, 1, 1);

    private static readonly string[] RootForms =
    [
        "SC 13D",
        "SC 13G",
        "SCHEDULE 13D",
        "SCHEDULE 13G",
    ];

    private long? _lastRequest;

    protected virtual TimeSpan RequestInterval => TimeSpan.FromSeconds(3);

    public async Task Read(CancellationToken cancellationToken)
    {
        if (await RefusedUntil() is { } until)
        {
            logger.LogInformation(
                "CUSIP subject search: SEC refused the last search, waiting until {Until}",
                until
            );
            return;
        }

        var due = await DueNumbers(cancellationToken);
        var pass = new Pass();
        var failedInARow = 0;
        foreach (var cusip in due)
        {
            if (pass.Requests >= RequestsPerPass || failedInARow >= FailedReadsBeforeStop)
                break;
            try
            {
                var filings = await ReadWhole(cusip, pass, cancellationToken);
                if (filings == null)
                    break;
                pass.Read++;
                pass.Hits += filings.Count;
                failedInARow = 0;
            }
            catch (SecSearchRefusedException exception)
            {
                await Refuse(exception);
                pass.Refused = true;
                break;
            }
            catch (SecSearchIncompleteException exception)
            {
                logger.LogWarning(
                    exception,
                    "CUSIP subject search: the answer for {Cusip} is not whole",
                    cusip
                );
                await StoreAttempt(
                    cusip,
                    CusipSubjectReadStatus.Incomplete,
                    exception.StatedTotal,
                    cancellationToken
                );
                pass.Incomplete++;
                failedInARow++;
            }
            catch (Exception exception)
                when (exception is HttpRequestException or IOException or TaskCanceledException
                    && !cancellationToken.IsCancellationRequested
                )
            {
                logger.LogWarning(
                    exception,
                    "CUSIP subject search: the search for {Cusip} failed",
                    cusip
                );
                await StoreAttempt(cusip, CusipSubjectReadStatus.Failed, null, cancellationToken);
                pass.Failed++;
                failedInARow++;
            }
        }

        logger.LogInformation(
            "CUSIP subject search: {Read} numbers read, {Hits} filings stored, {Incomplete} incomplete, {Failed} failed, {Left} left, {Requests} requests, refused {Refused}",
            pass.Read,
            pass.Hits,
            pass.Incomplete,
            pass.Failed,
            due.Count - pass.Read,
            pass.Requests,
            pass.Refused
        );
    }

    private async Task<DateTime?> RefusedUntil()
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var state = await scope
            .ServiceProvider.GetRequiredService<BackfillStateRepository>()
            .GetByName(RefusalStateName);
        var until = state?.LastFullRescanAt + RefusalPause;
        return until > timeProvider.GetUtcNow().UtcDateTime ? until : null;
    }

    // Numbers never asked first, then the longest waiting, so one that keeps failing holds up none.
    private async Task<IReadOnlyList<string>> DueNumbers(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var numbers = await scope
            .ServiceProvider.GetRequiredService<CusipHandoverCandidateRepository>()
            .GetAll()
            .Where(row => row.ClosedOn == null && !row.IsNotCommon)
            .GroupBy(row => row.Cusip)
            .Select(group => new { Cusip = group.Key, Last = group.Max(row => row.LastSettledOn) })
            .ToListAsync(cancellationToken);
        var reads = await scope
            .ServiceProvider.GetRequiredService<CusipSubjectReadRepository>()
            .GetAll()
            .AsNoTracking()
            .ToDictionaryAsync(row => row.Cusip, cancellationToken);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        return numbers
            .Select(number =>
                (number.Cusip, number.Last, Read: reads.GetValueOrDefault(number.Cusip))
            )
            .Where(number => IsDue(number.Read, number.Last, now))
            .OrderBy(number => number.Read?.AttemptedAt ?? DateTime.MinValue)
            .ThenBy(number => number.Cusip, StringComparer.Ordinal)
            .Select(number => number.Cusip)
            .ToList();
    }

    private static bool IsDue(CusipSubjectRead read, DateOnly last, DateTime now)
    {
        if (read == null)
            return true;
        // Once read past the days that count, only a later last day opens a number again.
        if (read.ReadThrough > last.AddDays(EvidenceDays))
            return false;
        return read.Status == CusipSubjectReadStatus.Read
            ? read.ReadAt <= now.AddDays(-DaysBetweenReads)
            : read.AttemptedAt <= now - RetryAfter;
    }

    // Null when the pass has no request left for the next page; nothing is stored then, and the
    // number keeps its place.
    private async Task<IReadOnlyCollection<CusipSubjectFiling>> ReadWhole(
        string cusip,
        Pass pass,
        CancellationToken cancellationToken
    )
    {
        var query = new SecFullTextSearchQuery(
            cusip,
            RootForms,
            From,
            DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime)
        );
        var filings = new Dictionary<string, CusipSubjectFiling>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? total = null;
        while (total == null || seen.Count < total)
        {
            if (pass.Requests >= RequestsPerPass)
                return null;
            await KeepPace(cancellationToken);
            pass.Requests++;
            var page = await search.SearchFilings(query, seen.Count, cancellationToken);
            if (page.Total >= MostHits)
                throw new SecSearchIncompleteException("SEC stops counting here", page.Total);
            if (total != null && page.Total != total)
                throw new SecSearchIncompleteException(
                    "the total changed between pages",
                    page.Total
                );
            total = page.Total;
            if (page.Hits.Count != Math.Min(SecEdgarClient.SearchPageSize, page.Total - seen.Count))
                throw new SecSearchIncompleteException("a page is short", page.Total);
            foreach (var hit in page.Hits)
            {
                // A hit that comes back means another one was skipped.
                if (!seen.Add(hit.Id))
                    throw new SecSearchIncompleteException("a hit is repeated", page.Total);
                filings.TryAdd(
                    hit.AccessionNumber,
                    new CusipSubjectFiling
                    {
                        Cusip = cusip,
                        AccessionNumber = hit.AccessionNumber,
                        FilingDate = hit.FilingDate,
                        Form = hit.Form,
                        Ciks = [.. hit.Ciks],
                    }
                );
            }
        }
        await StoreRead(cusip, query.Through, total.Value, filings, cancellationToken);
        return filings.Values;
    }

    private async Task KeepPace(CancellationToken cancellationToken)
    {
        if (_lastRequest is { } last)
        {
            var wait = RequestInterval - timeProvider.GetElapsedTime(last);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, timeProvider, cancellationToken);
        }
        _lastRequest = timeProvider.GetTimestamp();
    }

    private async Task StoreRead(
        string cusip,
        DateOnly through,
        int total,
        IReadOnlyDictionary<string, CusipSubjectFiling> filings,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<CusipSubjectFilingRepository>();
        var stored = await repository
            .GetAll()
            .Where(row => row.Cusip == cusip)
            .ToDictionaryAsync(row => row.AccessionNumber, cancellationToken);
        repository.Delete(stored.Values.Where(row => !filings.ContainsKey(row.AccessionNumber)));
        repository.AddRange(filings.Values.Where(row => !stored.ContainsKey(row.AccessionNumber)));
        var read = await Attempt(scope, cusip, cancellationToken);
        read.Status = CusipSubjectReadStatus.Read;
        read.StatedTotal = total;
        read.ReadThrough = through;
        read.ReadAt = read.AttemptedAt;
        await repository.SaveChanges();
    }

    private async Task StoreAttempt(
        string cusip,
        CusipSubjectReadStatus status,
        int? total,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var read = await Attempt(scope, cusip, cancellationToken);
        read.Status = status;
        read.StatedTotal = total;
        await scope.ServiceProvider.GetRequiredService<CusipSubjectReadRepository>().SaveChanges();
    }

    private async Task<CusipSubjectRead> Attempt(
        AsyncServiceScope scope,
        string cusip,
        CancellationToken cancellationToken
    )
    {
        var reads = scope.ServiceProvider.GetRequiredService<CusipSubjectReadRepository>();
        var read =
            await reads.GetAll().SingleOrDefaultAsync(row => row.Cusip == cusip, cancellationToken)
            ?? reads.Add(new CusipSubjectRead { Cusip = cusip });
        read.AttemptedAt = timeProvider.GetUtcNow().UtcDateTime;
        return read;
    }

    // Stored, because the worker can restart within the hour.
    private async Task Refuse(SecSearchRefusedException exception)
    {
        logger.LogError(
            "CUSIP subject search: SEC refused with {Status}, no search for an hour: {Answer}",
            exception.StatusCode,
            exception.Answer
        );
        await using var scope = scopeFactory.CreateAsyncScope();
        var states = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var state =
            await states.GetByName(RefusalStateName)
            ?? states.Add(new BackfillState { Name = RefusalStateName });
        state.LastFullRescanAt = timeProvider.GetUtcNow().UtcDateTime;
        await states.SaveChanges();
        await errorReporter.Report(
            ErrorSource.FtdScraper,
            "CusipSubjectSearchService.Read",
            exception,
            exception.Answer
        );
    }

    private sealed class Pass
    {
        public int Requests { get; set; }
        public int Read { get; set; }
        public int Hits { get; set; }
        public int Incomplete { get; set; }
        public int Failed { get; set; }
        public bool Refused { get; set; }
    }
}
