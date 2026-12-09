using Equibles.Data;
using Equibles.DelayedTrades.Data.Models;
using Equibles.Integrations.DelayedTrades;
using Microsoft.EntityFrameworkCore;

namespace Equibles.DelayedTrades.Repositories;

public class DelayedTradeFileCaptureRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<DelayedTradeFileCapture>(dbContext)
{
    public IQueryable<DelayedTradeFileCapture> GetByMarket(string marketCode) =>
        GetAll().Where(row => row.MarketCode == marketCode);

    // Whether an intraday poll saw prints of the session: the evidence that a session existed and the venue's
    // previous-session file has simply not flipped to it yet.
    public Task<bool> HasSessionCapture(
        string marketCode,
        DateOnly sessionDate,
        CancellationToken cancellationToken = default
    ) =>
        GetByMarket(marketCode)
            .AnyAsync(
                row =>
                    row.Window == DelayedTradeWindow.CurrentSession
                    && row.Outcome == DelayedTradeFetchOutcome.Served
                    && row.SessionDate == sessionDate,
                cancellationToken
            );

    // The parts of one session a venue publishing many parts has already read intraday, by source URL with the
    // hash each was read with (null for a part the venue no longer served): the persisted cursor of the
    // incremental read. A session's parts are fetched from a day before it at the earliest, which keeps the read
    // on the market's fetch-time index.
    public async Task<IReadOnlyDictionary<string, string>> GetReadParts(
        string marketCode,
        DateOnly sessionDate,
        CancellationToken cancellationToken = default
    )
    {
        var from = sessionDate.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rows = await GetByMarket(marketCode)
            .Where(row =>
                row.FetchedAtUtc >= from
                && row.Window == DelayedTradeWindow.CurrentSession
                && row.SessionDate == sessionDate
            )
            .Select(row => new { row.SourceUrl, row.Sha256 })
            .ToListAsync(cancellationToken);
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
            read[row.SourceUrl] = row.Sha256;
        return read;
    }

    // Whether a settle already read the session whole and found not one row: a day the venue filed without a trade.
    public Task<bool> HasEmptySessionRead(
        string marketCode,
        DateOnly sessionDate,
        CancellationToken cancellationToken = default
    ) =>
        GetByMarket(marketCode)
            .AnyAsync(
                row =>
                    row.Window == DelayedTradeWindow.PreviousSession
                    && row.Outcome == DelayedTradeFetchOutcome.Served
                    && row.SessionDate == sessionDate
                    && row.Rows == 0,
                cancellationToken
            );

    public Task<int?> GetRowsOfFile(
        string marketCode,
        string sha256,
        CancellationToken cancellationToken = default
    ) =>
        GetByMarket(marketCode)
            .Where(row => row.Sha256 == sha256 && row.Rows > 0)
            .OrderByDescending(row => row.FetchedAtUtc)
            .Select(row => (int?)row.Rows)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<int> PruneBefore(
        DateTime cutoffUtc,
        CancellationToken cancellationToken = default
    )
    {
        var stale = GetAll().Where(row => row.FetchedAtUtc < cutoffUtc);
        if (DbContext.Database.IsRelational())
            return await stale.ExecuteDeleteAsync(cancellationToken);
        var rows = await stale.ToListAsync(cancellationToken);
        Delete(rows);
        await DbContext.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }
}
