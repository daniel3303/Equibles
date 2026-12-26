using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.HostedService.Ecb;

// Imports the ECB's curated euro-area policy rates, €STR, AAA government spot yield curve and 27 EU member-state
// 10-year convergence bond yields. Each dataflow (FM, EST, YC, IRS) runs in isolation: a full history on first import,
// then an overlapping daily or monthly window so late prints and revisions land without touching other dataflows.
[Service]
public class EcbInterestRateImportService : IImporter
{
    public const string ClientName = EcbDataPortal.ClientName;

    private const int DailyRevisionWindowDays = 31;
    private const int MonthlyRevisionWindowMonths = 6;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<EcbInterestRateImportService> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly TimeProvider _timeProvider;

    public EcbInterestRateImportService(
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpFactory,
        ILogger<EcbInterestRateImportService> logger,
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
        var failures = new List<(string Dataflow, Exception Exception)>();
        foreach (var dataflow in EcbInterestRateSources.Dataflows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ImportDataflow(client, dataflow, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch ECB {Dataflow} interest rates, skipping",
                    dataflow.Dataflow
                );
                failures.Add((dataflow.Dataflow, ex));
            }
            // An HttpClient timeout is a TaskCanceledException too; only shutdown may end the cycle,
            // so one timed-out or malformed dataflow never blocks the remaining dataflows.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(
                    ex,
                    "Error importing ECB {Dataflow} interest rates",
                    dataflow.Dataflow
                );
                failures.Add((dataflow.Dataflow, ex));
            }
        }

        // When every dataflow fails, surface a faulted cycle so BaseScraperWorker backs off instead of recording a
        // fresh completion and reports once the streak reaches ErrorReportThreshold.
        if (failures.Count == EcbInterestRateSources.Dataflows.Count)
        {
            throw new AggregateException(
                "All ECB interest-rate dataflows failed.",
                failures.Select(failure => failure.Exception)
            );
        }

        foreach (
            var (failedDataflow, ex) in failures.Where(failure =>
                failure.Exception is not HttpRequestException
            )
        )
        {
            await _errorReporter.Report(
                ErrorSource.FredScraper,
                "EcbInterestRateImport.ImportDataflow",
                ex,
                $"dataflow: {failedDataflow}"
            );
        }
    }

    private async Task ImportDataflow(
        HttpClient client,
        EcbInterestRateDataflow dataflow,
        CancellationToken cancellationToken
    )
    {
        var seriesIds = dataflow.Series.Select(series => series.SeriesId).ToList();
        Dictionary<string, FredSeries> storedById;
        using (var scope = _scopeFactory.CreateScope())
        {
            var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
            storedById = await seriesRepo
                .GetAll()
                .Where(series => seriesIds.Contains(series.SeriesId))
                .ToDictionaryAsync(series => series.SeriesId, cancellationToken);
        }

        var withHistory = dataflow
            .Series.Where(series =>
                storedById.TryGetValue(series.SeriesId, out var stored)
                && stored.ObservationEnd != null
            )
            .ToList();
        var withoutHistory = dataflow
            .Series.Where(series =>
                !storedById.TryGetValue(series.SeriesId, out var stored)
                || stored.ObservationEnd == null
            )
            .ToList();

        if (withHistory.Count == 0)
        {
            var answer = EcbInterestRateSources.ParseObservations(
                dataflow,
                await EcbDataPortal.Get(
                    client,
                    EcbInterestRateSources.ObservationsAddress(dataflow, from: null),
                    cancellationToken
                )
            );
            await StoreAnswer(dataflow, dataflow.Series, answer, from: null, cancellationToken);
            return;
        }

        foreach (var missing in withoutHistory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var backfill = EcbInterestRateSources.ParseObservations(
                dataflow,
                await EcbDataPortal.Get(
                    client,
                    EcbInterestRateSources.ObservationsAddress(dataflow, missing, from: null),
                    cancellationToken
                )
            );
            await StoreAnswer(dataflow, [missing], backfill, from: null, cancellationToken);
        }

        var oldestEnd = withHistory.Min(series =>
            storedById[series.SeriesId].ObservationEnd!.Value
        );
        var from = WindowStart(dataflow, oldestEnd);
        var windowAnswer = EcbInterestRateSources.ParseObservations(
            dataflow,
            await EcbDataPortal.Get(
                client,
                EcbInterestRateSources.ObservationsAddress(dataflow, from),
                cancellationToken
            )
        );
        // Write only series that already held full history; a missing series whose full backfill answered empty must
        // stay uninitialized so the next cycle retries its full history rather than truncating it to the window.
        await StoreAnswer(dataflow, withHistory, windowAnswer, from, cancellationToken);
    }

    private async Task StoreAnswer(
        EcbInterestRateDataflow dataflow,
        IReadOnlyList<EcbRegisteredInterestRate> targetSeries,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorPoint>> answer,
        DateOnly? from,
        CancellationToken cancellationToken
    )
    {
        var matchedSeries = targetSeries
            .Where(series => answer.ContainsKey(series.SourceKey))
            .ToList();
        if (matchedSeries.Count == 0)
            return;

        using var scope = _scopeFactory.CreateScope();
        var seriesRepo = scope.ServiceProvider.GetRequiredService<FredSeriesRepository>();
        var observationRepo = scope.ServiceProvider.GetRequiredService<FredObservationRepository>();
        var seriesIds = matchedSeries.Select(series => series.SeriesId).ToList();
        var storedById = await seriesRepo
            .GetAll()
            .Where(series => seriesIds.Contains(series.SeriesId))
            .ToDictionaryAsync(series => series.SeriesId, cancellationToken);

        int added = 0,
            revised = 0;
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var registered in matchedSeries)
        {
            // Missing series in a partial response stay untouched and active; never apply FX discontinuation rules.
            var points = answer[registered.SourceKey];
            if (!storedById.TryGetValue(registered.SeriesId, out var series))
            {
                series = seriesRepo.Add(new FredSeries { SeriesId = registered.SeriesId });
                storedById[registered.SeriesId] = series;
            }

            series.Title = registered.Title;
            series.Category = FredSeriesCategory.InterestRates;
            series.CountryCode = registered.CountryCode;
            series.Source = IndicatorSource.Ecb;
            series.SourceKey = registered.SourceKey;
            series.SourceUrl = registered.SourceUrl;
            series.Frequency = registered.StoredFrequency;
            series.Units = EcbInterestRateSources.Units;
            series.SeasonalAdjustment = EcbInterestRateSources.SeasonalAdjustment;
            series.Discontinued = false;

            var (seriesAdded, seriesRevised) = await EcbObservationStore.Store(
                observationRepo,
                series,
                points,
                now,
                cancellationToken
            );
            added += seriesAdded;
            revised += seriesRevised;
        }

        await seriesRepo.SaveChanges();
        _logger.LogInformation(
            "ECB {Dataflow} interest rates: {Added} observations added, {Revised} revised across {Count} series from {From}",
            dataflow.Dataflow,
            added,
            revised,
            matchedSeries.Count,
            from
        );
    }

    private static DateOnly WindowStart(EcbInterestRateDataflow dataflow, DateOnly oldestEnd) =>
        dataflow.MonthlyPeriods
            ? new DateOnly(oldestEnd.Year, oldestEnd.Month, 1).AddMonths(
                -MonthlyRevisionWindowMonths
            )
            : oldestEnd.AddDays(-DailyRevisionWindowDays);
}
