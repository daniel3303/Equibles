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
    public const string ClientName = EcbDataPortal.ClientName;

    // The euro area, by the code ISO 3166 reserves for it.
    public const string CountryCode = "EZ";

    private const string ExchangeRateKeyPrefix = EuroExchangeRates.Dataflow + ".";
    private const string ExchangeRateSeriesIdPrefix =
        EuroExchangeRates.SeriesIdPrefix + ExchangeRateKeyPrefix;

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
            await EcbDataPortal.Get(client, EcbExchangeRateSources.ListAddress(), cancellationToken)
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
    // history when none is stored, and the days of a stopped rate after the last one stored, which the trailing window
    // never reads. A day stated without a rate is stored too, so a stopped rate whose newest day holds none is read once.
    private async Task<List<(FredSeries Series, DateOnly? From)>> StoreList(
        IReadOnlyList<EcbListedSeries> listed,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var stored = await ExchangeRateSeries(seriesRepo)
            .ToDictionaryAsync(series => series.SeriesId, cancellationToken);
        var lastStoredDays = await LastStoredDays(
            observationRepo,
            stored.Values,
            cancellationToken
        );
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
            series.SourceUrl = EcbDataPortal.DatasetUrl(EuroExchangeRates.Dataflow, rate.Key);
            series.SeasonalAdjustment = "NSA";
            series.Discontinued = rate.LastObservation < newest.AddDays(-DiscontinuedAfterDays);
            if (series.ObservationEnd is not { } end)
                reads.Add((series, null));
            else if (
                series.Discontinued
                && lastStoredDays.GetValueOrDefault(series.Id, end) < rate.LastObservation
            )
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
            await EcbDataPortal.Get(
                client,
                EcbExchangeRateSources.ObservationsAddress(series.SourceKey, from),
                cancellationToken
            )
        );
        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var row = await seriesRepo.Get(series.Id);
        var (added, revised) = await EcbObservationStore.Store(
            observationRepo,
            row,
            answer.GetValueOrDefault(series.SourceKey) ?? [],
            DateTime.UtcNow,
            cancellationToken
        );
        await seriesRepo.SaveChanges();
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
        var stored = await ExchangeRateSeries(seriesRepo)
            .Where(series => series.ObservationEnd != null)
            .ToListAsync(cancellationToken);
        var stillSet = stored.Where(series => !series.Discontinued).ToList();
        if (stillSet.Count == 0)
            return;
        var from = stillSet
            .Min(series => series.ObservationEnd!.Value)
            .AddDays(-RevisionWindowDays);
        // A rate stopped within the window still takes a correction to its last days, a day stored without a rate
        // included, which no catch-up read sees once that day is stored.
        var lastStoredDays = await LastStoredDays(observationRepo, stored, cancellationToken);
        var current = stored
            .Where(series =>
                !series.Discontinued
                || lastStoredDays.GetValueOrDefault(series.Id, series.ObservationEnd!.Value) >= from
            )
            .ToList();
        var answer = EcbExchangeRateSources.ParseObservations(
            await EcbDataPortal.Get(
                client,
                EcbExchangeRateSources.ObservationsAddress(EuroExchangeRates.ListKey, from),
                cancellationToken
            )
        );
        int added = 0,
            revised = 0;
        var now = DateTime.UtcNow;
        foreach (
            var series in current.Where(series =>
                series.SourceKey != null && answer.ContainsKey(series.SourceKey)
            )
        )
        {
            var (seriesAdded, seriesRevised) = await EcbObservationStore.Store(
                observationRepo,
                series,
                answer[series.SourceKey],
                now,
                cancellationToken
            );
            added += seriesAdded;
            revised += seriesRevised;
        }
        await seriesRepo.SaveChanges();
        _logger.LogInformation(
            "ECB rates: {Added} observations added, {Revised} revised across {Count} rates from {From}",
            added,
            revised,
            current.Count,
            from
        );
    }

    // Restricts FX queries strictly to EXR series so non-FX ECB series (FM, EST, YC, IRS) are never read for FX windows
    // or marked discontinued when absent from the EXR currency list.
    private static IQueryable<FredSeries> ExchangeRateSeries(FredSeriesRepository seriesRepo) =>
        seriesRepo
            .GetAll()
            .Where(series =>
                series.Source == IndicatorSource.Ecb
                && (
                    (
                        series.SourceKey != null
                        && series.SourceKey != ""
                        && series.SourceKey.StartsWith(ExchangeRateKeyPrefix)
                    )
                    || (
                        (series.SourceKey == null || series.SourceKey == "")
                        && series.SeriesId.StartsWith(ExchangeRateSeriesIdPrefix)
                    )
                )
            );

    // The last day each series has a row for, with or without a rate.
    private static Task<Dictionary<Guid, DateOnly>> LastStoredDays(
        FredObservationRepository observationRepo,
        IEnumerable<FredSeries> series,
        CancellationToken cancellationToken
    )
    {
        var ids = series.Select(row => row.Id).ToList();
        return observationRepo
            .GetAll()
            .Where(observation => ids.Contains(observation.FredSeriesId))
            .GroupBy(observation => observation.FredSeriesId)
            .Select(days => new
            {
                SeriesId = days.Key,
                Last = days.Max(observation => observation.Date),
            })
            .ToDictionaryAsync(day => day.SeriesId, day => day.Last, cancellationToken);
    }
}
