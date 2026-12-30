using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.Repositories;

public class EquityMarketRegistrationRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<EquityMarketRegistration>(dbContext)
{
    public Task<EquityMarketRegistration> GetByCode(
        string code,
        CancellationToken cancellationToken = default
    ) => GetAll().SingleOrDefaultAsync(row => row.Code == code, cancellationToken);

    // Atomically updates a market's delayed-trades state without letting overlapping workers regress
    // DelayedTradesSessionDate or DelayedTradesCapturedAt when committing out of order.
    public async Task UpdateDelayedTradesStatus(
        string code,
        DateTime? capturedAt,
        DateOnly? settledDate,
        string lastError,
        DateTime updatedAt,
        CancellationToken cancellationToken = default
    )
    {
        var truncatedError = lastError is { Length: > 1000 } ? lastError[..1000] : lastError;
        if (DbContext.Database.IsRelational())
        {
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE "EquityMarketRegistration"
                SET "DelayedTradesCapturedAt" = CASE
                        WHEN CAST({capturedAt} AS timestamp with time zone) IS NULL THEN "DelayedTradesCapturedAt"
                        WHEN "DelayedTradesCapturedAt" IS NULL THEN CAST({capturedAt} AS timestamp with time zone)
                        ELSE GREATEST("DelayedTradesCapturedAt", CAST({capturedAt} AS timestamp with time zone))
                    END,
                    "DelayedTradesSessionDate" = CASE
                        WHEN CAST({settledDate} AS date) IS NULL THEN "DelayedTradesSessionDate"
                        WHEN "DelayedTradesSessionDate" IS NULL THEN CAST({settledDate} AS date)
                        ELSE GREATEST("DelayedTradesSessionDate", CAST({settledDate} AS date))
                    END,
                    "DelayedTradesLastError" = {truncatedError},
                    "UpdatedAt" = {updatedAt}
                WHERE "Code" = {code}
                """,
                cancellationToken
            );
            return;
        }

        var row = await GetByCode(code, cancellationToken);
        if (row == null)
            return;
        if (
            capturedAt != null
            && (row.DelayedTradesCapturedAt == null || capturedAt > row.DelayedTradesCapturedAt)
        )
            row.DelayedTradesCapturedAt = capturedAt;
        if (
            settledDate != null
            && (row.DelayedTradesSessionDate == null || settledDate > row.DelayedTradesSessionDate)
        )
            row.DelayedTradesSessionDate = settledDate;
        row.DelayedTradesLastError = truncatedError;
        row.UpdatedAt = updatedAt;
        await SaveChanges();
    }

    // Every catalog market gets a row so its passes have somewhere to land before the first one runs.
    public async Task EnsureSeeded(
        IEnumerable<EquityMarket> markets,
        CancellationToken cancellationToken = default
    )
    {
        var existing = await GetAll().Select(row => row.Code).ToListAsync(cancellationToken);
        var missing = markets
            .Select(market => market.Code)
            .Where(code => !existing.Contains(code))
            .ToList();
        if (missing.Count == 0)
            return;
        foreach (var code in missing)
            Add(new EquityMarketRegistration { Code = code, UpdatedAt = DateTime.UtcNow });
        try
        {
            await DbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two workers seeding at once: the loser's rows already exist, nothing is lost.
            DbContext.ChangeTracker.Clear();
        }
    }
}
