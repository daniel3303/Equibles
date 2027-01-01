using System.Net;
using Equibles.Core.Calendars;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Models;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Fred.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.HostedService.NewYorkFed;

internal sealed class NewYorkFedNowcastImportService(
    IHttpClientFactory clients,
    FredSeriesRepository seriesRepository,
    FredReleaseDateRepository dates,
    IFredForwardFigureWriter writer,
    ILogger<NewYorkFedNowcastImportService> logger,
    TimeProvider clock = null
) : IImporter
{
    internal const string ClientName = "NewYorkFedNowcast";
    internal const string SeriesId = "A191RL1Q225SBEA";
    internal const string SeriesUnits = "Percent Change from Preceding Period";
    private const string SourceKey = "new-york-fed-staff-nowcast";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task Import(CancellationToken cancellationToken)
    {
        var series = await seriesRepository
            .GetBySeriesId(SeriesId)
            .Where(s =>
                s.Source == IndicatorSource.Fred
                && s.FredRelease.ReleaseId == BeaGdpReleaseSchedule.ReleaseId
                && !s.Discontinued
            )
            .Select(s => new
            {
                s.Id,
                ReleaseId = s.FredRelease.Id,
                s.Units,
                s.Frequency,
                s.SeasonalAdjustment,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (series == null)
        {
            logger.LogInformation(
                "The New York Fed nowcast is waiting for the US GDP headline series and release"
            );
            return;
        }

        // FRED imports this BEA series as published, at a seasonally adjusted annual rate.
        // Confirm its stored metadata still describes a quarterly percent change.
        var sameMeasure =
            series.Frequency == "Q"
            && series.Units == SeriesUnits
            && series.SeasonalAdjustment == "SAAR";
        var advanceDates = await dates
            .GetAll()
            .Where(d =>
                d.FredReleaseId == series.ReleaseId
                && d.ReleaseStage == FredReleaseDate.AdvanceStage
                && d.ReferencePeriod != null
            )
            .Select(d => new { d.Date, d.ReferencePeriod })
            .ToListAsync(cancellationToken);
        var advances = advanceDates
            .GroupBy(d => d.ReferencePeriod, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Date, StringComparer.Ordinal);

        using var client = clients.CreateClient(ClientName);
        using var response = await client.GetAsync(
            NewYorkFedNowcastWorkbook.StaffNowcast,
            cancellationToken
        );
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException(
                $"The New York Fed staff nowcast workbook request returned HTTP {(int)response.StatusCode}.",
                null,
                response.StatusCode
            );
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        // XLSX starts with a ZIP local file header. A publisher can serve it as a generic download.
        if (!body.AsSpan().StartsWith("PK\u0003\u0004"u8))
            throw new InvalidDataException("The New York Fed did not return an XLSX archive.");

        var readAt = _clock.GetUtcNow();
        var asOf = UsMarketCalendar.EasternDate(readAt);
        using var workbook = new MemoryStream(body, writable: false);
        var vintages = NewYorkFedNowcastWorkbook.Read(workbook);
        var newest = vintages.Max(v => v.ForecastDate);
        if (newest > asOf)
            throw new InvalidDataException(
                "The New York Fed workbook contains a future forecast date."
            );

        var byQuarter = vintages.ToLookup(
            vintage => BeaGdpReleaseSchedule.ReferencePeriod(vintage.TargetQuarter),
            StringComparer.Ordinal
        );
        var matched = 0;
        foreach (var (quarter, announcement) in advances)
        {
            foreach (var vintage in byQuarter[quarter])
            {
                // Only the current file's most recent weekly vintage can be a live observation.
                // A daily retry has the rest of that week to catch it.
                var retrospective =
                    vintage.ForecastDate != newest || vintage.ForecastDate < asOf.AddDays(-6);
                await writer.Write(
                    new ForwardFigureInput(
                        series.ReleaseId,
                        series.Id,
                        vintage.TargetQuarter,
                        FredReleaseDate.AdvanceStage,
                        ForwardFigureKind.Nowcast,
                        SourceKey,
                        ForwardFigureMeasure.AnnualizedQuarterOverQuarterPercent,
                        vintage.Value,
                        "Percent",
                        sameMeasure,
                        vintage.ForecastDate,
                        readAt,
                        announcement,
                        vintage.EvidenceFingerprint,
                        retrospective
                    ),
                    cancellationToken
                );
                matched++;
            }
        }

        logger.LogInformation(
            "Read {Count} New York Fed staff nowcasts with a stated advance date. No unique advance date for {Quarters}",
            matched,
            byQuarter
                .Where(quarter => !advances.ContainsKey(quarter.Key))
                .Select(quarter => quarter.Key)
                .ToArray()
        );
    }
}
