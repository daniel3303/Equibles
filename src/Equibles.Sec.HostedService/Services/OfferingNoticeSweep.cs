using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Reads offering notices from every EDGAR filer through the daily form index, one lane per
/// dataset. Each lane keeps two persisted day cursors: a forward cursor that follows each new
/// final index day, and a backfill cursor that walks history newest day first down to the lane's
/// earliest day. A day's cursor advances only once every notice listed that day is stored or
/// deliberately skipped, so a throttle or a capped cycle resumes the same day instead of losing it.
/// </summary>
public class OfferingNoticeSweep
{
    // Stored rows commit in batches so a long day survives an interrupted cycle.
    private const int CommitBatchSize = 50;

    private readonly ISecEdgarClient _edgarClient;
    private readonly BackfillStateRepository _states;
    private readonly EquityIssuerRepository _issuers;
    private readonly IReadOnlyList<IOfferingNoticeLane> _lanes;
    private readonly TimeProvider _clock;
    private readonly ILogger<OfferingNoticeSweep> _logger;

    public OfferingNoticeSweep(
        ISecEdgarClient edgarClient,
        BackfillStateRepository states,
        EquityIssuerRepository issuers,
        IEnumerable<IOfferingNoticeLane> lanes,
        TimeProvider clock,
        ILogger<OfferingNoticeSweep> logger
    )
    {
        _edgarClient = edgarClient;
        _states = states;
        _issuers = issuers;
        _lanes = [.. lanes];
        _clock = clock;
        _logger = logger;
    }

    internal static string ForwardStateName(IOfferingNoticeLane lane) =>
        $"OfferingNotices.{lane.Name}.Forward";

    internal static string BackfillStateName(IOfferingNoticeLane lane) =>
        $"OfferingNotices.{lane.Name}.Backfill";

    /// <summary>
    /// Runs every lane's forward pass, then every lane's read of notices another writer stored
    /// unread, then (when <paramref name="backfill"/>) every lane's backfill, within
    /// <paramref name="maxRequests"/> EDGAR requests. Lanes run in registration order, so the first
    /// lane's history fills before the next one's. With
    /// <paramref name="linkHeldIssuers"/>, stored notices of filers the platform has since come to
    /// hold are linked first.
    /// </summary>
    public async Task<OfferingNoticeSweepResult> Run(
        int maxRequests,
        bool backfill,
        bool linkHeldIssuers,
        CancellationToken cancellationToken
    )
    {
        var latestFinalDay = FilingDiscoveryService.LatestFinalIndexDay(
            _clock.GetUtcNow().UtcDateTime
        );
        var heldIssuers = await HeldIssuerCiks.Load(_issuers, cancellationToken);
        var budget = new EdgarRequestBudget(maxRequests);
        var tally = new Tally();

        if (linkHeldIssuers)
        {
            foreach (var lane in _lanes)
                tally.Linked += await lane.LinkHeldIssuers(heldIssuers, cancellationToken);
        }

        var moreWork = false;
        foreach (var lane in _lanes)
        {
            moreWork |= await SweepForward(
                lane,
                latestFinalDay,
                heldIssuers,
                budget,
                tally,
                cancellationToken
            );
        }

        foreach (var lane in _lanes)
            moreWork |= await SweepUnread(lane, heldIssuers, budget, tally, cancellationToken);

        if (backfill)
        {
            foreach (var lane in _lanes)
            {
                moreWork |= await SweepBackfill(
                    lane,
                    heldIssuers,
                    budget,
                    tally,
                    cancellationToken
                );
            }
        }

        return new OfferingNoticeSweepResult(tally.Stored, tally.Linked, moreWork);
    }

    // Returns true when the budget ran out with days still to read.
    private async Task<bool> SweepForward(
        IOfferingNoticeLane lane,
        DateOnly latestFinalDay,
        HeldIssuerCiks heldIssuers,
        EdgarRequestBudget budget,
        Tally tally,
        CancellationToken cancellationToken
    )
    {
        var floor = await LoadOrStartCursors(lane, latestFinalDay);
        for (var day = floor.AddDays(1); day <= latestFinalDay; day = day.AddDays(1))
        {
            var outcome = await ReadDay(lane, day, heldIssuers, budget, tally, cancellationToken);
            if (outcome != DayOutcome.Complete)
                return outcome == DayOutcome.OutOfBudget;

            await MoveCursor(ForwardStateName(lane), day);
        }

        return false;
    }

    // An unread notice stands alone as its own latest notice, so an amended offering counts twice
    // until it is read; these go ahead of history, newest first. Returns true when more may remain.
    private async Task<bool> SweepUnread(
        IOfferingNoticeLane lane,
        HeldIssuerCiks heldIssuers,
        EdgarRequestBudget budget,
        Tally tally,
        CancellationToken cancellationToken
    )
    {
        var capacity = budget.Remaining / lane.RequestsPerNotice;
        if (capacity == 0)
            return false;

        var unread = await lane.UnreadStored(capacity, cancellationToken);
        var batch = new List<string>();
        foreach (var entry in unread)
        {
            budget.TrySpend(lane.RequestsPerNotice);
            if (
                await lane.Stage(entry, heldIssuers, cancellationToken)
                != OfferingNoticeOutcome.Stored
            )
                continue;

            tally.Stored++;
            batch.Add(entry.AccessionNumber);
            if (batch.Count < CommitBatchSize)
                continue;

            if (!await lane.Commit(batch, cancellationToken))
                return true;
            batch.Clear();
        }

        if (batch.Count > 0 && !await lane.Commit(batch, cancellationToken))
            return true;

        return unread.Count == capacity;
    }

    // Returns true when the budget ran out with history still to read.
    private async Task<bool> SweepBackfill(
        IOfferingNoticeLane lane,
        HeldIssuerCiks heldIssuers,
        EdgarRequestBudget budget,
        Tally tally,
        CancellationToken cancellationToken
    )
    {
        var state = await _states.GetByName(BackfillStateName(lane));
        if (state?.Floor == null)
            return false;

        var floor = DateOnly.FromDateTime(state.Floor.Value);
        while (floor > lane.EarliestDay)
        {
            var day = floor.AddDays(-1);
            var outcome = await ReadDay(lane, day, heldIssuers, budget, tally, cancellationToken);
            if (outcome != DayOutcome.Complete)
                return outcome == DayOutcome.OutOfBudget;

            floor = day;
            await MoveCursor(BackfillStateName(lane), day);
        }

        return false;
    }

    // A lane's first cycle starts the forward cursor at the latest final day and hands everything
    // before it to the backfill, so the two never overlap and never leave a gap.
    private async Task<DateOnly> LoadOrStartCursors(
        IOfferingNoticeLane lane,
        DateOnly latestFinalDay
    )
    {
        var forward = await _states.GetByName(ForwardStateName(lane));
        if (forward?.Floor != null)
            return DateOnly.FromDateTime(forward.Floor.Value);

        if (forward == null)
        {
            forward = new BackfillState { Name = ForwardStateName(lane) };
            _states.Add(forward);
        }
        forward.Floor = ToUtcDate(latestFinalDay.AddDays(-1));

        if (await _states.GetByName(BackfillStateName(lane)) == null)
        {
            _states.Add(
                new BackfillState
                {
                    Name = BackfillStateName(lane),
                    Floor = ToUtcDate(latestFinalDay),
                }
            );
        }

        await _states.SaveChanges();
        _logger.LogInformation(
            "{Lane} offering notices: forward cursor starts at {Day:yyyy-MM-dd}; history backfills from there",
            lane.Name,
            latestFinalDay
        );
        return latestFinalDay.AddDays(-1);
    }

    // Lanes clear the change tracker after each commit, so the cursor row is read fresh per move.
    private async Task MoveCursor(string stateName, DateOnly day)
    {
        var state = await _states.GetByName(stateName);
        state.Floor = ToUtcDate(day);
        await _states.SaveChanges();
    }

    private async Task<DayOutcome> ReadDay(
        IOfferingNoticeLane lane,
        DateOnly day,
        HeldIssuerCiks heldIssuers,
        EdgarRequestBudget budget,
        Tally tally,
        CancellationToken cancellationToken
    )
    {
        // EDGAR publishes no daily index on weekends, so they cost no request.
        if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return DayOutcome.Complete;

        if (!budget.TrySpend(1))
            return DayOutcome.OutOfBudget;

        List<EdgarDailyIndexEntry> entries;
        try
        {
            entries = await _edgarClient.GetDailyIndexForForms(
                day,
                [.. lane.EdgarForms],
                cancellationToken
            );
        }
        // Broad by design (timeouts, transport failures, a lasting throttle): the cursor holds.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "{Lane} offering notices: the {Day:yyyy-MM-dd} daily index failed to load; the cursor holds",
                lane.Name,
                day
            );
            return DayOutcome.Transient;
        }

        // The index filter matches form prefixes ("C" also lists CORRESP); keep exact forms, and
        // one row per accession, since a co-issuer filing is listed under every issuer's CIK.
        var notices = entries
            .Where(entry => lane.EdgarForms.Contains(entry.FormType))
            .GroupBy(entry => entry.AccessionNumber, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        if (notices.Count == 0)
            return DayOutcome.Complete;

        var dayAccessions = notices.Select(entry => entry.AccessionNumber).ToList();
        var settled = await lane.FilterSettled(dayAccessions, cancellationToken);

        var outcome = DayOutcome.Complete;
        var batch = new List<string>();
        foreach (var entry in notices.Where(entry => !settled.Contains(entry.AccessionNumber)))
        {
            if (!budget.TrySpend(lane.RequestsPerNotice))
            {
                outcome = DayOutcome.OutOfBudget;
                break;
            }

            var noticeOutcome = await lane.Stage(entry, heldIssuers, cancellationToken);
            if (noticeOutcome == OfferingNoticeOutcome.Transient)
                outcome = DayOutcome.Transient;
            if (noticeOutcome != OfferingNoticeOutcome.Stored)
                continue;

            tally.Stored++;
            batch.Add(entry.AccessionNumber);
            if (batch.Count < CommitBatchSize)
                continue;

            if (!await lane.Commit(batch, cancellationToken))
                return DayOutcome.Transient;
            batch.Clear();
        }

        // The whole day's chains are recomputed, not only this pass's rows, so a notice the issuer
        // feed stored meanwhile still leaves exactly one latest notice per file number.
        if (!await lane.Commit(dayAccessions, cancellationToken))
            return DayOutcome.Transient;

        return outcome;
    }

    private static DateTime ToUtcDate(DateOnly day) =>
        day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private enum DayOutcome
    {
        Complete,
        Transient,
        OutOfBudget,
    }

    private sealed class Tally
    {
        public int Stored { get; set; }
        public int Linked { get; set; }
    }
}
