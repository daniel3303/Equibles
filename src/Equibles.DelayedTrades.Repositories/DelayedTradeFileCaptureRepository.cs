using Equibles.Data;
using Equibles.DelayedTrades.Data.Models;
using Equibles.Integrations.DelayedTrades;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

    // Distinct session dates intraday polls saw prints of in [fromDate, beforeDate), oldest first.
    // Bounded by FetchedAtUtc >= fromDate - 1d so Postgres stays on the (MarketCode, FetchedAtUtc) index.
    public async Task<IReadOnlyList<DateOnly>> GetSessionsSeenIntraday(
        string marketCode,
        DateOnly fromDate,
        DateOnly beforeDate,
        CancellationToken cancellationToken = default
    )
    {
        var sinceUtc = fromDate.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return await GetByMarket(marketCode)
            .Where(row =>
                row.FetchedAtUtc >= sinceUtc
                && row.Window == DelayedTradeWindow.CurrentSession
                && row.Outcome == DelayedTradeFetchOutcome.Served
                && row.SessionDate != null
                && row.SessionDate >= fromDate
                && row.SessionDate < beforeDate
            )
            .Select(row => row.SessionDate.Value)
            .Distinct()
            .OrderBy(date => date)
            .ToListAsync(cancellationToken);
    }

    // Distinct URLs served in the CurrentSession window since fromDate - 1d, used to recognise fallback-sourced
    // markers without hardcoding a single venue's URL shape.
    public async Task<HashSet<string>> GetCurrentSessionUrls(
        string marketCode,
        DateOnly fromDate,
        CancellationToken cancellationToken = default
    )
    {
        var sinceUtc = fromDate.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var urls = await GetByMarket(marketCode)
            .Where(row =>
                row.FetchedAtUtc >= sinceUtc
                && row.Window == DelayedTradeWindow.CurrentSession
                && row.Outcome == DelayedTradeFetchOutcome.Served
            )
            .Select(row => row.SourceUrl)
            .Distinct()
            .ToListAsync(cancellationToken);
        return urls.ToHashSet(StringComparer.Ordinal);
    }

    // The current-session files a source served with prints of the session, the evidence a stored reading is checked
    // against. A session's files are fetched from a day before it at the earliest, which keeps the read on the
    // market's fetch-time index.
    public async Task<HashSet<(string SourceUrl, string Sha256)>> GetServedSessionFiles(
        string marketCode,
        string sourceKey,
        string locationCode,
        DateOnly sessionDate,
        CancellationToken cancellationToken = default
    )
    {
        var files = await PartCaptures(marketCode, sessionDate)
            .Where(row =>
                row.SourceKey == sourceKey
                && row.LocationCode == locationCode
                && row.Outcome == DelayedTradeFetchOutcome.Served
                && row.Rows > 0
                && row.Sha256 != null
            )
            .Select(row => new { row.SourceUrl, row.Sha256 })
            .Distinct()
            .ToListAsync(cancellationToken);
        return files.Select(file => (file.SourceUrl, file.Sha256)).ToHashSet();
    }

    // Whether the venue served this file of the window with prints of the session: a later answer that the file is
    // missing is then a failed read, never a session in which nothing traded.
    public Task<bool> HasServedFileOfSession(
        string marketCode,
        string sourceUrl,
        DelayedTradeWindow window,
        DateOnly sessionDate,
        CancellationToken cancellationToken = default
    ) =>
        GetByMarket(marketCode)
            .AnyAsync(
                row =>
                    row.SourceUrl == sourceUrl
                    && row.Window == window
                    && row.Outcome == DelayedTradeFetchOutcome.Served
                    && row.SessionDate == sessionDate
                    && row.Rows > 0,
                cancellationToken
            );

    // The parts of one session a venue publishing many parts has already read intraday, by source URL with the
    // hash each was read with (null for a part the venue no longer served, or one given up on after maxAttempts
    // failed reads): the persisted cursor of the incremental read. A session's parts are fetched from a day before
    // it at the earliest, which keeps the read on the market's fetch-time index.
    public async Task<IReadOnlyDictionary<string, string>> GetReadParts(
        string marketCode,
        DateOnly sessionDate,
        int maxAttempts,
        CancellationToken cancellationToken = default
    )
    {
        var rows = await PartCaptures(marketCode, sessionDate)
            .Select(row => new
            {
                row.SourceUrl,
                row.Sha256,
                row.Outcome,
            })
            .ToListAsync(cancellationToken);
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in rows.GroupBy(row => row.SourceUrl, StringComparer.Ordinal))
        {
            var done = part.FirstOrDefault(row =>
                row.Outcome != DelayedTradeFetchOutcome.Unreadable
            );
            if (done != null)
                read[part.Key] = done.Sha256;
            else if (part.Count() >= maxAttempts)
                read[part.Key] = null;
        }
        return read;
    }

    // Whether any of these parts already has a read capture of the session; a failed attempt is not a read.
    public Task<bool> AnyPartRead(
        string marketCode,
        DateOnly sessionDate,
        IReadOnlyCollection<string> sourceUrls,
        CancellationToken cancellationToken = default
    ) =>
        PartCaptures(marketCode, sessionDate)
            .AnyAsync(
                row =>
                    row.Outcome != DelayedTradeFetchOutcome.Unreadable
                    && sourceUrls.Contains(row.SourceUrl),
                cancellationToken
            );

    // Holds the market's part reads for the rest of the caller's transaction, so two workers overlapping during a
    // rollout take turns; null where the store has no transactions.
    public async Task<IDbContextTransaction> LockPartReads(
        string marketCode,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsRelational())
            return null;
        var transaction = await DbContext.Database.BeginTransactionAsync(cancellationToken);
        var key = $"delayed-trade-parts:{marketCode}";
        await DbContext.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))",
            cancellationToken
        );
        return transaction;
    }

    private IQueryable<DelayedTradeFileCapture> PartCaptures(
        string marketCode,
        DateOnly sessionDate
    )
    {
        var from = sessionDate.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return GetByMarket(marketCode)
            .Where(row =>
                row.FetchedAtUtc >= from
                && row.Window == DelayedTradeWindow.CurrentSession
                && row.SessionDate == sessionDate
            );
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
