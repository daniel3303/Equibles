using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Fred.HostedService.Bcrp;

// Imports the Central Reserve Bank of Peru's registered daily series: a series' whole history in one read, then each
// cycle one read of its recent weeks, so a value the bank fills in late replaces the day it first stated without one and
// a corrected value is rewritten. Repeating a read rewrites nothing.
[Service]
public class BcrpSeriesImportService : IImporter
{
    public const string ClientName = "BcrpSeries";

    // The publisher's country, as the ECB's series carry the euro area's.
    public const string CountryCode = "PE";

    // The newest one or two business days are stated without a value until the bank fills them in; a month of re-reads
    // also lets a correction land.
    private const int RevisionWindowDays = 31;

    // A daily series whose newest value is older than its re-read window has stopped.
    private const int DiscontinuedAfterDays = RevisionWindowDays;

    // How a renamed series is told from another one: a week of daily quotes never repeats another series' to the last
    // decimal, and a quarter of the days may differ because the bank corrects the values it first states.
    private const int MinimumMatchingValues = 5;
    private const decimal MinimumMatchingShare = 0.75m;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<BcrpSeriesImportService> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;

    public BcrpSeriesImportService(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpFactory,
        ILogger<BcrpSeriesImportService> logger,
        ErrorReporter errorReporter,
        TimeProvider timeProvider = null
    )
    {
        _scopeFactory = scopeFactory;
        _httpFactory = httpFactory;
        _logger = logger;
        _errorReporter = errorReporter;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var client = _httpFactory.CreateClient(ClientName);
        foreach (var registered in BcrpSeriesSources.Registered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ImportSeries(client, registered, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch BCRP series {SeriesId}, skipping",
                    registered.SeriesId
                );
            }
            // An HttpClient timeout is a TaskCanceledException too; only shutdown may end the cycle,
            // so a series that timed out skips itself, not every series after it.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error importing BCRP series {SeriesId}", registered.SeriesId);
                await _errorReporter.Report(
                    ErrorSource.FredScraper,
                    "BcrpSeriesImport.ImportSeries",
                    ex,
                    $"seriesId: {registered.SeriesId}"
                );
            }
        }
    }

    private async Task ImportSeries(
        HttpClient client,
        BcrpRegisteredSeries registered,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var series = await seriesRepo
            .GetBySeriesId(registered.SeriesId)
            .FirstOrDefaultAsync(cancellationToken);
        if (series == null)
            series = seriesRepo.Add(new FredSeries { SeriesId = registered.SeriesId });
        // The registry owns the description, so an edited title or page reaches the stored row.
        series.Title = registered.Title;
        series.Units = registered.Units;
        series.Frequency = "D";
        series.Category = registered.Category;
        series.CountryCode = CountryCode;
        series.Source = IndicatorSource.Bcrp;
        series.SourceKey = registered.Code;
        series.SourceUrl = registered.PageAddress.ToString();
        series.SeasonalAdjustment = "NSA";

        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var from = series.ObservationEnd is { } end
            ? end.AddDays(-RevisionWindowDays)
            : registered.Since;
        var answered = BcrpSeriesSources.Parse(
            await Get(
                client,
                BcrpSeriesSources.Address(registered.Code, from, today),
                cancellationToken
            ),
            today
        );
        // One code a call, so the answer holds that series alone.
        if (answered is not [var answer])
            throw new InvalidDataException(
                $"The BCRP answered {string.Join(", ", answered.Select(a => $"'{a.Name}'"))} for {registered.Code}."
            );
        var stored = await observationRepo
            .GetBySeries(series, from, DateOnly.MaxValue)
            .ToDictionaryAsync(observation => observation.Date, cancellationToken);
        if (answer.Name != registered.PublisherName)
        {
            if (!RepeatsStoredValues(answer, stored.Values))
                throw new InvalidDataException(
                    $"The BCRP answered '{answer.Name}' for {registered.Code}, registered as '{registered.PublisherName}', and its values do not show the same series."
                );
            _logger.LogWarning(
                "The BCRP renamed series {SeriesId} from '{RegisteredName}' to '{AnsweredName}'; its values match the stored ones, so it is imported",
                registered.SeriesId,
                registered.PublisherName,
                answer.Name
            );
        }
        // A day stated without a value before the series' first value is a day before the series began, never stored.
        var firstValued = answer
            .Points.Where(point => point.Value != null)
            .Select(point => (DateOnly?)point.Date)
            .Append(series.ObservationStart)
            .Min();
        var points = answer
            .Points.Where(point => point.Value != null || point.Date > firstValued)
            .ToList();

        var (added, revised) = await Store(
            observationRepo,
            series,
            stored,
            points,
            from,
            cancellationToken
        );
        series.Discontinued =
            series.ObservationEnd is { } last && last < today.AddDays(-DiscontinuedAfterDays);
        series.LastUpdated = _timeProvider.GetUtcNow().UtcDateTime;
        await seriesRepo.SaveChanges();
        _logger.LogInformation(
            "BCRP series {SeriesId}: {Added} observations added, {Revised} revised from {From}",
            registered.SeriesId,
            added,
            revised,
            from
        );
    }

    // Whether an answer under another name is still the stored series: the bank renames a series without changing its
    // values. Only distinct values count toward the minimum, so a flat stretch shared by two series proves nothing.
    private static bool RepeatsStoredValues(
        BcrpAnsweredSeries answer,
        IEnumerable<FredObservation> stored
    )
    {
        var held = stored
            .Where(observation => observation.Value != null)
            .Select(observation => new IndicatorPoint(observation.Date, observation.Value))
            .ToList();
        var matching = held.Intersect(answer.Points).ToList();
        return matching.Select(point => point.Value).Distinct().Count() >= MinimumMatchingValues
            && matching.Count >= held.Count * MinimumMatchingShare;
    }

    // Applies the points of the window [from, today] and the series' first and last days with a value in the caller's
    // one save, so a stop between saves never leaves a bound naming an emptied day. A day stated without a value is
    // stored without one, as FRED's missing days are, and clears a value stored for it.
    private static async Task<(int Added, int Revised)> Store(
        FredObservationRepository observationRepo,
        FredSeries series,
        IReadOnlyDictionary<DateOnly, FredObservation> stored,
        IReadOnlyList<IndicatorPoint> points,
        DateOnly from,
        CancellationToken cancellationToken
    )
    {
        int added = 0,
            revised = 0;
        var valued = stored
            .Where(day => day.Value.Value != null)
            .Select(day => day.Key)
            .ToHashSet();
        foreach (var point in points)
        {
            if (point.Value != null)
                valued.Add(point.Date);
            else
                valued.Remove(point.Date);
            if (stored.TryGetValue(point.Date, out var observation))
            {
                if (observation.Value == point.Value)
                    continue;
                observation.Value = point.Value;
                revised++;
                continue;
            }
            observationRepo.Add(
                new FredObservation
                {
                    FredSeries = series,
                    FredSeriesId = series.Id,
                    Date = point.Date,
                    Value = point.Value,
                }
            );
            added++;
        }

        // Days before the window are untouched, so a bound outside it stands, and one inside it is read from the window.
        series.ObservationStart =
            series.ObservationStart is { } start && start < from ? start
            : valued.Count > 0 ? valued.Min()
            : null;
        series.ObservationEnd =
            valued.Count > 0 ? valued.Max()
            : series.ObservationEnd is { } end && end < from ? end
            : await observationRepo
                .GetBySeries(series, DateOnly.MinValue, from.AddDays(-1))
                .Where(observation => observation.Value != null)
                .MaxAsync(observation => (DateOnly?)observation.Date, cancellationToken);
        return (added, revised);
    }

    private static async Task<string> Get(
        HttpClient client,
        Uri address,
        CancellationToken cancellationToken
    )
    {
        using var response = await client.GetAsync(address, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
