using Equibles.Data;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredReleaseRepository : BaseRepository<FredRelease>
{
    public FredReleaseRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FredRelease> GetByReleaseId(int releaseId)
    {
        return GetAll().Where(r => r.ReleaseId == releaseId);
    }

    // The US releases of the given importance or above whose stored schedule ends on or before the
    // date. A release that never had a date (FRED fills the FOMC's instead of scheduling them) has
    // no schedule to run out.
    public IQueryable<FredRelease> GetScheduledOnlyTo(
        DateOnly date,
        FredReleaseImportance minimumImportance
    )
    {
        return GetAll()
            .Where(r =>
                r.Source == IndicatorSource.Fred
                && r.CountryCode == "US"
                && r.Importance >= minimumImportance
                && r.ReleaseDates.Any()
                && !r.ReleaseDates.Any(d => d.Date > date)
            );
    }
}
