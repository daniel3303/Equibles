using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Microsoft.Extensions.Logging;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// Fetches the schedules US agencies publish themselves. A publisher that cannot be read, or
/// changed shape, fails alone: its releases are named as unread and the others go on.
/// </summary>
[Service]
public class UsReleaseScheduleReader
{
    public const string ClientName = "UsReleaseSchedules";

    private readonly IEnumerable<IUsReleaseSchedule> _agencies;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<UsReleaseScheduleReader> _logger;
    private readonly ErrorReporter _errorReporter;

    public UsReleaseScheduleReader(
        IEnumerable<IUsReleaseSchedule> agencies,
        IHttpClientFactory httpFactory,
        ILogger<UsReleaseScheduleReader> logger,
        ErrorReporter errorReporter
    )
    {
        _agencies = agencies;
        _httpFactory = httpFactory;
        _logger = logger;
        _errorReporter = errorReporter;
    }

    public async Task<UsReleaseSchedules> Read(
        DateOnly today,
        CancellationToken cancellationToken,
        bool includeGdp = true
    )
    {
        using var client = _httpFactory.CreateClient(ClientName);
        var stated = new Dictionary<int, ReleaseScheduleStatement>();
        var unread = new HashSet<int>();
        foreach (var agency in _agencies)
        {
            var reading = await Attempt(
                agency.Publisher,
                async () =>
                    agency.Parse(await client.GetStringAsync(agency.Address, cancellationToken)),
                cancellationToken
            );
            if (reading is null)
            {
                unread.UnionWith(agency.ReleaseIds);
                continue;
            }
            foreach (var (releaseId, statement) in reading.Releases)
                stated[releaseId] = statement;
            _logger.LogInformation(
                "Read the {Publisher}'s schedule of {Releases} releases; {Skipped} other titles map to none of ours",
                agency.Publisher,
                reading.Releases.Count,
                reading.SkippedTitles
            );
        }
        var budgetOffice = await ReadBudgetOffice(client, today, stated, cancellationToken);
        var gdp = includeGdp
            ? await Attempt(
                "Bureau of Economic Analysis (GDP estimate stages)",
                async () =>
                    BeaGdpReleaseSchedule.Parse(
                        await client.GetStringAsync(
                            BeaGdpReleaseSchedule.Address,
                            cancellationToken
                        )
                    ),
                cancellationToken
            )
            : null;
        return new(stated, unread, budgetOffice, gdp);
    }

    private async Task<Dictionary<int, ReleaseScheduleStatement>> ReadBudgetOffice(
        HttpClient client,
        DateOnly today,
        Dictionary<int, ReleaseScheduleStatement> agencies,
        CancellationToken cancellationToken
    )
    {
        const string publisher = "Office of Management and Budget";
        var stated = new Dictionary<int, ReleaseScheduleStatement>();
        var files = await Attempt(
            publisher,
            async () =>
                BudgetOfficeSchedule.FindFiles(
                    await client.GetStringAsync(BudgetOfficeSchedule.IndexPage, cancellationToken),
                    today.Year
                ),
            cancellationToken
        );
        foreach (var (year, address) in files ?? [])
        {
            var releases = await Attempt(
                publisher,
                async () =>
                    ReadBudgetOfficeFile(
                        await client.GetByteArrayAsync(address, cancellationToken),
                        year,
                        agencies
                    ),
                cancellationToken
            );
            if (releases is null)
                continue;
            foreach (var (releaseId, statement) in releases)
                stated[releaseId] = stated.TryGetValue(releaseId, out var earlier)
                    ? ReleaseScheduleMerge.Merge([earlier, statement])
                    : statement;
            _logger.LogInformation(
                "Read the {Publisher}'s {Year} schedule of {Releases} releases",
                publisher,
                year,
                releases.Count
            );
        }
        return stated;
    }

    // Null when the file is not to be used. Expected once an agency moves a date the yearly file
    // still holds, or turns its own page to the next year, so it is logged rather than reported as
    // a fault.
    private IReadOnlyDictionary<int, ReleaseScheduleStatement> ReadBudgetOfficeFile(
        byte[] pdf,
        int year,
        IReadOnlyDictionary<int, ReleaseScheduleStatement> agencies
    )
    {
        try
        {
            return BudgetOfficeSchedule.Read(pdf, year, agencies);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogWarning(
                "The budget office's {Year} schedule is not used this cycle: {Reason}",
                year,
                exception.Message
            );
            return null;
        }
    }

    // Null when the publisher could not be read this cycle.
    private async Task<T> Attempt<T>(
        string publisher,
        Func<Task<T>> read,
        CancellationToken cancellationToken
    )
        where T : class
    {
        try
        {
            return await read();
        }
        // A refusal or a moved address does not pass by itself, so it falls through to the report.
        catch (HttpRequestException exception)
            when (exception.StatusCode
                    is null
                        or HttpStatusCode.TooManyRequests
                        or >= HttpStatusCode.InternalServerError
            )
        {
            _logger.LogWarning(
                exception,
                "Failed to fetch the {Publisher}'s release schedule, skipping it this cycle",
                publisher
            );
        }
        // An HttpClient timeout is a TaskCanceledException too; only shutdown may end the cycle.
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogError(
                exception,
                "Error reading the {Publisher}'s release schedule",
                publisher
            );
            await _errorReporter.Report(
                ErrorSource.FredScraper,
                "UsReleaseScheduleReader.Read",
                exception,
                $"publisher: {publisher}"
            );
        }
        return null;
    }
}
