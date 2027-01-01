using Equibles.Data;
using Equibles.Fred.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Repositories;

internal sealed class FredForwardFigureRepository(EquiblesFinancialDbContext dbContext)
{
    internal IQueryable<FredForwardFigure> GetBefore(
        IReadOnlyCollection<Guid> releaseIds,
        IReadOnlyCollection<DateOnly> periods,
        IReadOnlyCollection<DateOnly> announcementDates,
        DateOnly latestDate
    ) =>
        dbContext
            .Set<FredForwardFigure>()
            .AsNoTracking()
            .Where(f =>
                releaseIds.Contains(f.FredReleaseId)
                && !f.Retrospective
                && f.PublishedOn < latestDate
                && (
                    periods.Contains(f.TargetPeriod)
                    || announcementDates.Contains(f.AnnouncementDate)
                )
            );

    internal IQueryable<string> GetSeriesReleaseCountry(Guid releaseId, Guid seriesId) =>
        dbContext
            .Set<FredSeries>()
            .Where(s => s.Id == seriesId && s.FredReleaseId == releaseId)
            .Select(s => s.FredRelease.CountryCode);

    internal Task Append(FredForwardFigure figure, CancellationToken cancellationToken)
    {
        dbContext.Set<FredForwardFigure>().Add(figure);
        return dbContext.SaveChangesAsync(cancellationToken);
    }
}
