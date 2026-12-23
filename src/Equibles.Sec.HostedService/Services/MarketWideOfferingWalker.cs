using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Walks EDGAR's daily form index for one <see cref="MarketWideOfferingLane"/> on two persisted
/// cursors. The live cursor reads each day once its index is final; the backfill cursor reads
/// history newest first down to the lane's first day, a bounded number of notices per cycle. A
/// cursor moves past a day only once every notice that day is read, so an outage repeats the day
/// and an interrupted cycle resumes where it stopped. Stored notices the lane must complete are
/// read between the two.
/// </summary>
[Service]
public class MarketWideOfferingWalker
{
    // Linking scans every unattributed notice, so it runs once a day, not every continuation.
    internal static readonly TimeSpan LinkInterval = TimeSpan.FromDays(1);

    private readonly ISecEdgarClient _edgarClient;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly BackfillStateRepository _stateRepository;
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly ILogger<MarketWideOfferingWalker> _logger;

    public MarketWideOfferingWalker(
        ISecEdgarClient edgarClient,
        EquityIssuerRepository issuerRepository,
        BackfillStateRepository stateRepository,
        EquiblesFinancialDbContext dbContext,
        ILogger<MarketWideOfferingWalker> logger
    )
    {
        _edgarClient = edgarClient;
        _issuerRepository = issuerRepository;
        _stateRepository = stateRepository;
        _dbContext = dbContext;
        _logger = logger;
    }

    internal static string LiveCursorName(MarketWideOfferingLane lane) => $"{lane.Name}.Live";

    internal static string BackfillCursorName(MarketWideOfferingLane lane) =>
        $"{lane.Name}.Backfill";

    /// <summary>
    /// Reads the days the live cursor has not reached, then history under
    /// <paramref name="maxDocuments"/>; a day is never split, so a cycle can overrun the budget by
    /// at most one day's notices.
    /// </summary>
    public async Task<MarketWideOfferingResult> Walk(
        MarketWideOfferingLane lane,
        DateTime utcNow,
        int maxDocuments,
        CancellationToken cancellationToken
    )
    {
        var held = await LoadHeldIssuers(cancellationToken);
        var latestFinal = FilingDiscoveryService.LatestFinalIndexDay(utcNow);

        var live = await LoadCursor(LiveCursorName(lane), cancellationToken);
        var linked = 0;
        if (live.LastFullRescanAt == null || utcNow - live.LastFullRescanAt >= LinkInterval)
        {
            linked = await lane.LinkHeldIssuers(held, cancellationToken);
            live.LastFullRescanAt = utcNow;
            await SaveCursor(live, cancellationToken);
        }

        var documents = 0;
        var stored = 0;

        // A cold start leaves the newest final day to the backfill, which begins there.
        var liveThrough = live.Floor is { } liveFloor
            ? DateOnly.FromDateTime(liveFloor)
            : latestFinal;
        if (live.Floor == null)
        {
            live.Floor = ToUtcMidnight(latestFinal);
            await SaveCursor(live, cancellationToken);
        }

        for (var day = liveThrough.AddDays(1); day <= latestFinal; day = day.AddDays(1))
        {
            var outcome = await WalkDay(lane, day, held, cancellationToken);
            documents += outcome.Documents;
            stored += outcome.Stored;
            if (!outcome.Completed)
                return new MarketWideOfferingResult(documents, stored, linked, false, true);

            live.Floor = ToUtcMidnight(day);
            await SaveCursor(live, cancellationToken);
        }

        // Stored notices an older reader left incomplete stand alone until read, so they go before
        // history, which may not reach their day for weeks.
        var completion = await lane.CompleteStored(maxDocuments - documents, cancellationToken);
        documents += completion.Read;
        if (completion.Stopped)
            return new MarketWideOfferingResult(documents, stored, linked, true, true);
        if (completion.MoreQueued)
        {
            _logger.LogInformation(
                "{Lane}: read {Documents} notices, completed {Completed} stored ones, linked {Linked}; more stored notices queued before history",
                lane.Name,
                documents,
                completion.Read,
                linked
            );
            return new MarketWideOfferingResult(documents, stored, linked, true, false);
        }

        var backfill = await LoadCursor(BackfillCursorName(lane), cancellationToken);
        var next = backfill.Floor is { } backfillFloor
            ? DateOnly.FromDateTime(backfillFloor).AddDays(-1)
            : latestFinal;
        while (next >= lane.HistoryStart && documents < maxDocuments)
        {
            var outcome = await WalkDay(lane, next, held, cancellationToken);
            documents += outcome.Documents;
            stored += outcome.Stored;
            if (!outcome.Completed)
                return new MarketWideOfferingResult(documents, stored, linked, true, true);

            backfill.Floor = ToUtcMidnight(next);
            await SaveCursor(backfill, cancellationToken);
            next = next.AddDays(-1);
        }

        var moreQueued = next >= lane.HistoryStart;
        _logger.LogInformation(
            "{Lane}: read {Documents} notices, stored {Stored}, linked {Linked}; history read back to {Floor:yyyy-MM-dd}{More}",
            lane.Name,
            documents,
            stored,
            linked,
            next.AddDays(1),
            moreQueued ? " (more queued)" : string.Empty
        );
        return new MarketWideOfferingResult(documents, stored, linked, moreQueued, false);
    }

    private sealed record DayOutcome(bool Completed, int Documents, int Stored);

    private async Task<DayOutcome> WalkDay(
        MarketWideOfferingLane lane,
        DateOnly day,
        HeldIssuerCiks held,
        CancellationToken cancellationToken
    )
    {
        List<EdgarDailyIndexEntry> indexRows;
        try
        {
            indexRows = await _edgarClient.GetDailyIndexForForms(
                day,
                lane.IndexPrefixes,
                cancellationToken
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "{Lane} could not read the {Day:yyyy-MM-dd} daily index; stopping",
                lane.Name,
                day
            );
            return new DayOutcome(false, 0, 0);
        }

        // A submission is listed once per filer (a co-issuer, a fund's feeder), under one accession.
        var submissions = indexRows
            .Where(row =>
                !string.IsNullOrEmpty(row.AccessionNumber)
                && lane.Reads(DocumentType.FromDisplayName(row.FormType))
            )
            .GroupBy(row => row.AccessionNumber, StringComparer.OrdinalIgnoreCase)
            .Select(group => (IReadOnlyList<EdgarDailyIndexEntry>)group.ToList())
            .ToList();
        if (submissions.Count == 0)
            return new DayOutcome(true, 0, 0);

        var complete = await lane.CompleteAccessions(
            submissions.Select(rows => rows[0].AccessionNumber).ToList(),
            cancellationToken
        );

        var documents = 0;
        var stored = 0;
        foreach (
            var rows in submissions
                .Where(rows => !complete.Contains(rows[0].AccessionNumber))
                .OrderBy(rows => rows[0].AccessionNumber, StringComparer.Ordinal)
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await lane.Read(rows, held, cancellationToken);
            if (status == OfferingReadStatus.Outage)
            {
                _logger.LogWarning(
                    "{Lane} stopped on {Day:yyyy-MM-dd}: EDGAR is unavailable",
                    lane.Name,
                    day
                );
                return new DayOutcome(false, documents, stored);
            }

            documents++;
            if (status == OfferingReadStatus.Stored)
                stored++;
        }

        return new DayOutcome(true, documents, stored);
    }

    private async Task<HeldIssuerCiks> LoadHeldIssuers(CancellationToken cancellationToken)
    {
        var issuers = await _issuerRepository
            .GetAll()
            .Where(issuer => issuer.Cik != null)
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Cik,
                issuer.SecondaryCiks,
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // The projection reads the SecondaryCiks column directly, so a NULL column arrives as null.
        return HeldIssuerCiks.Build(
            issuers.Select(issuer =>
                (issuer.Id, issuer.Cik, (IEnumerable<string>)issuer.SecondaryCiks ?? [])
            )
        );
    }

    private async Task<BackfillState> LoadCursor(string name, CancellationToken cancellationToken)
    {
        var state = await _stateRepository.GetByName(name);
        if (state != null)
            return state;

        state = new BackfillState { Name = name };
        _stateRepository.Add(state);
        return state;
    }

    // Reads clear the tracker per notice, so the cursor is re-attached before each save.
    private async Task SaveCursor(BackfillState state, CancellationToken cancellationToken)
    {
        var entry = _dbContext.Entry(state);
        if (entry.State == EntityState.Detached)
        {
            var exists = await _stateRepository
                .GetAll()
                .AsNoTracking()
                .AnyAsync(s => s.Name == state.Name, cancellationToken);
            if (exists)
                _dbContext.Update(state);
            else
                _dbContext.Add(state);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private static DateTime ToUtcMidnight(DateOnly day) =>
        day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
