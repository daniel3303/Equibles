using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class FundScoreRepository : BaseRepository<FundScore>
{
    /// <summary>
    /// A score whose window ended longer ago than this is shown and ranked nowhere. Scoring renews
    /// every score within a week, so only one it cannot renew gets this old.
    /// </summary>
    public const int MaxAgeDays = 14;

    public FundScoreRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// The scores a reader may show: of the current version, their window ended within
    /// <see cref="MaxAgeDays"/>. The age is read by the clock, so a score expires although nothing
    /// runs that would delete it.
    /// </summary>
    private IQueryable<FundScore> GetCurrent()
    {
        var oldest = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-MaxAgeDays);
        return GetAll()
            .Where(s =>
                s.CalculationVersion == FundScore.CurrentCalculationVersion && s.WindowEnd >= oldest
            );
    }

    /// <summary>The current scores of every filer for a given window/benchmark.</summary>
    public IQueryable<FundScore> GetCurrent(int windowYears, string benchmarkTicker)
    {
        return GetCurrent()
            .Where(s => s.WindowYears == windowYears && s.BenchmarkTicker == benchmarkTicker);
    }

    /// <summary>The current score for one filer in a given window/benchmark, or null if it has none.</summary>
    public async Task<FundScore> GetByHolder(
        InstitutionalHolder holder,
        int windowYears,
        string benchmarkTicker
    )
    {
        return await GetCurrent(windowYears, benchmarkTicker)
            .FirstOrDefaultAsync(s => s.InstitutionalHolderId == holder.Id);
    }

    /// <summary>
    /// The row for an upsert regardless of calculation version and age. Older versions are updated
    /// in place so the unique (holder, window, benchmark) key never conflicts during a basis rollout.
    /// </summary>
    public async Task<FundScore> GetByHolderForUpdate(
        InstitutionalHolder holder,
        int windowYears,
        string benchmarkTicker
    )
    {
        return await GetAll()
            .FirstOrDefaultAsync(s =>
                s.InstitutionalHolderId == holder.Id
                && s.WindowYears == windowYears
                && s.BenchmarkTicker == benchmarkTicker
            );
    }

    /// <summary>All current scores for one filer, latest window/benchmark variants included.</summary>
    public IQueryable<FundScore> GetByHolder(InstitutionalHolder holder)
    {
        return GetCurrent().Where(s => s.InstitutionalHolderId == holder.Id);
    }

    /// <summary>
    /// Scores for a given window/benchmark ranked by alpha, highest first — the leaderboard
    /// query the institutions ranking sorts on. Caller materialises and pages.
    /// </summary>
    public IQueryable<FundScore> GetRankedByAlpha(int windowYears, string benchmarkTicker)
    {
        return GetCurrent(windowYears, benchmarkTicker).OrderByDescending(s => s.AlphaPercent);
    }

    /// <summary>
    /// The same ranking over every score of the current version whatever its age, for the time
    /// scoring stands still. A reader states when these scores were calculated.
    /// </summary>
    public IQueryable<FundScore> GetLatestRankedByAlpha(int windowYears, string benchmarkTicker)
    {
        return GetAll()
            .Where(s =>
                s.WindowYears == windowYears
                && s.BenchmarkTicker == benchmarkTicker
                && s.CalculationVersion == FundScore.CurrentCalculationVersion
            )
            .OrderByDescending(s => s.AlphaPercent);
    }
}
