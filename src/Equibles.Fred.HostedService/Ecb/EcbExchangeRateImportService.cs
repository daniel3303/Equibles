using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Fred.HostedService.Ecb;

// Imports every euro reference rate the ECB lists: its full history once, then a trailing window each cycle so a
// corrected rate is rewritten. A rate the ECB stops publishing keeps its history and is marked Discontinued.
[Service]
public class EcbExchangeRateImportService : IImporter
{
    public const string ClientName = "EcbExchangeRates";

    // The euro area, by the code ISO 3166 reserves for it.
    public const string CountryCode = "EZ";

    // Rates are set once a day and seldom corrected; a month of re-reads lets a correction land.
    private const int RevisionWindowDays = 31;

    // Every current rate is set on the same TARGET business days, so a holiday never opens a gap between rates; a rate
    // a week behind the newest one has stopped, and the latest snapshot leaves it out within days.
    private const int DiscontinuedAfterDays = 7;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<EcbExchangeRateImportService> _logger;
    private readonly ErrorReporter _errorReporter;

    public EcbExchangeRateImportService(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpFactory,
        ILogger<EcbExchangeRateImportService> logger,
        ErrorReporter errorReporter
    )
    {
        _scopeFactory = scopeFactory;
        _httpFactory = httpFactory;
        _logger = logger;
        _errorReporter = errorReporter;
    }

    // A failed or refused list read fails the cycle, so the worker retries it and reports a lasting outage once.
    public async Task Import(CancellationToken cancellationToken)
    {
        var client = _httpFactory.CreateClient(ClientName);
        var listed = EcbExchangeRateSources.ParseList(
            await Get(client, EcbExchangeRateSources.ListAddress(), cancellationToken)
        );
        var reads = await StoreList(listed, cancellationToken);

        foreach (var (series, from) in reads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ImportSeries(client, series, from, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch the observations of ECB rate {SeriesId}, skipping",
                    series.SeriesId
                );
            }
            // An HttpClient timeout is a TaskCanceledException too; only shutdown may end the cycle,
            // so a rate that timed out skips itself, not every rate after it.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error importing ECB rate {SeriesId}", series.SeriesId);
                await _errorReporter.Report(
                    ErrorSource.FredScraper,
                    "EcbExchangeRateImport.ImportSeries",
                    ex,
                    $"seriesId: {series.SeriesId}"
                );
            }
        }

        await ImportWindow(client, cancellationToken);
    }

    // Writes each listed rate's description from the ECB's metadata and returns the rates to read on their own: a whole
    // history when none is stored, and the missing last days of a stopped rate, which the trailing window never reads.
    private async Task<List<(FredSeries Series, DateOnly? From)>> StoreList(
        IReadOnlyList<EcbListedSeries> listed,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var stored = await seriesRepo
            .GetAll()
            .Where(series => series.Source == IndicatorSource.Ecb)
            .ToDictionaryAsync(series => series.SeriesId, cancellationToken);
        var newest = listed.Max(series => series.LastObservation);
        var listedIds = new HashSet<string>();
        var reads = new List<(FredSeries Series, DateOnly? From)>();
        foreach (var rate in listed)
        {
            var seriesId = EuroExchangeRates.SeriesId(rate.Currency);
            listedIds.Add(seriesId);
            if (!stored.TryGetValue(seriesId, out var series))
            {
                series = seriesRepo.Add(new FredSeries { SeriesId = seriesId });
                stored[seriesId] = series;
            }
            series.Title = rate.Title;
            series.Units = rate.Units;
            series.Frequency = rate.Frequency;
            series.Category = FredSeriesCategory.ExchangeRates;
            series.CountryCode = CountryCode;
            series.Source = IndicatorSource.Ecb;
            series.SourceKey = rate.Key;
            series.SourceUrl =
                $"https://data.ecb.europa.eu/data/datasets/{EuroExchangeRates.Dataflow}/{rate.Key}";
            series.SeasonalAdjustment = "NSA";
            series.Discontinued = rate.LastObservation < newest.AddDays(-DiscontinuedAfterDays);
            if (series.ObservationEnd is not { } end)
                reads.Add((series, null));
            else if (series.Discontinued && end < rate.LastObservation)
                reads.Add((series, end.AddDays(-RevisionWindowDays)));
        }
        // A rate the ECB no longer lists at all keeps its history, like one it lists but stopped setting.
        foreach (var series in stored.Values.Where(series => !listedIds.Contains(series.SeriesId)))
            series.Discontinued = true;
        await seriesRepo.SaveChanges();
        return reads;
    }

    // From the given day, or back to the rate's first day without one.
    private async Task ImportSeries(
        HttpClient client,
        FredSeries series,
        DateOnly? from,
        CancellationToken cancellationToken
    )
    {
        var answer = EcbExchangeRateSources.ParseObservations(
            await Get(
                client,
                EcbExchangeRateSources.ObservationsAddress(series.SourceKey, from),
                cancellationToken
            )
        );
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var row = await seriesRepo.Get(series.Id);
        var (added, revised, cleared) = await Store(
            observationRepo,
            row,
            answer.GetValueOrDefault(series.SourceKey) ?? [],
            cancellationToken
        );
        await seriesRepo.SaveChanges();
        if (cleared)
        {
            await ReadBounds(observationRepo, row, cancellationToken);
            await seriesRepo.SaveChanges();
        }
        _logger.LogInformation(
            "ECB rate {SeriesId}: {Added} observations stored from {From}, {Revised} revised",
            series.SeriesId,
            added,
            from,
            revised
        );
    }

    // One read of every listed rate from a month before the oldest newest-day among the rates still set.
    private async Task ImportWindow(HttpClient client, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var stored = await seriesRepo
            .GetAll()
            .Where(series => series.Source == IndicatorSource.Ecb && series.ObservationEnd != null)
            .ToListAsync(cancellationToken);
        var stillSet = stored.Where(series => !series.Discontinued).ToList();
        if (stillSet.Count == 0)
            return;
        var from = stillSet
            .Min(series => series.ObservationEnd!.Value)
            .AddDays(-RevisionWindowDays);
        // A rate stopped within the window still takes a correction to its last days, which no catch-up read sees
        // while its stored end is the ECB's.
        var current = stored
            .Where(series => !series.Discontinued || series.ObservationEnd >= from)
            .ToList();
        var answer = EcbExchangeRateSources.ParseObservations(
            await Get(
                client,
                EcbExchangeRateSources.ObservationsAddress(EuroExchangeRates.ListKey, from),
                cancellationToken
            )
        );
        int added = 0,
            revised = 0;
        var clearedSeries = new List<FredSeries>();
        foreach (var series in current)
        {
            if (!answer.TryGetValue(series.SourceKey, out var points))
                continue;
            var (seriesAdded, seriesRevised, cleared) = await Store(
                observationRepo,
                series,
                points,
                cancellationToken
            );
            added += seriesAdded;
            revised += seriesRevised;
            if (cleared)
                clearedSeries.Add(series);
        }
        await seriesRepo.SaveChanges();
        if (clearedSeries.Count > 0)
        {
            foreach (var series in clearedSeries)
                await ReadBounds(observationRepo, series, cancellationToken);
            await seriesRepo.SaveChanges();
        }
        _logger.LogInformation(
            "ECB rates: {Added} observations added, {Revised} revised across {Count} rates from {From}",
            added,
            revised,
            current.Count,
            from
        );
    }

    // Cleared is true when a stored rate was emptied, which can leave the series' first or last day naming it.
    private static async Task<(int Added, int Revised, bool Cleared)> Store(
        FredObservationRepository observationRepo,
        FredSeries series,
        IReadOnlyList<IndicatorPoint> points,
        CancellationToken cancellationToken
    )
    {
        series.LastUpdated = DateTime.UtcNow;
        if (points.Count == 0)
            return (0, 0, false);
        var stored = await observationRepo
            .GetBySeries(series, points.Min(point => point.Date), points.Max(point => point.Date))
            .ToDictionaryAsync(observation => observation.Date, cancellationToken);
        int added = 0,
            revised = 0;
        var cleared = false;
        foreach (var point in points)
        {
            // A day the ECB states without a rate clears a rate stored for it, and is never added on its own.
            if (stored.TryGetValue(point.Date, out var observation))
            {
                if (observation.Value == point.Value)
                    continue;
                cleared |= point.Value == null;
                observation.Value = point.Value;
                revised++;
                continue;
            }
            if (point.Value == null)
                continue;
            observationRepo.Add(
                new FredObservation
                {
                    FredSeriesId = series.Id,
                    Date = point.Date,
                    Value = point.Value,
                }
            );
            added++;
        }
        var valued = points.Where(point => point.Value != null).ToList();
        if (valued.Count == 0)
            return (added, revised, cleared);
        var first = valued.Min(point => point.Date);
        var last = valued.Max(point => point.Date);
        series.ObservationStart =
            series.ObservationStart == null || first < series.ObservationStart
                ? first
                : series.ObservationStart;
        series.ObservationEnd =
            series.ObservationEnd == null || last > series.ObservationEnd
                ? last
                : series.ObservationEnd;
        return (added, revised, cleared);
    }

    // The first and last days that still hold a rate, read once the cleared rows are saved.
    private static async Task ReadBounds(
        FredObservationRepository observationRepo,
        FredSeries series,
        CancellationToken cancellationToken
    )
    {
        var valued = observationRepo
            .GetBySeries(series)
            .Where(observation => observation.Value != null);
        series.ObservationStart = await valued.MinAsync(
            observation => (DateOnly?)observation.Date,
            cancellationToken
        );
        series.ObservationEnd = await valued.MaxAsync(
            observation => (DateOnly?)observation.Date,
            cancellationToken
        );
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
