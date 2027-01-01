using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Calendars;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Contracts;
using Equibles.Finra.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>One of the four tables, read and written by the columns they share.</summary>
/// <param name="dateColumn">The column a row is dated by.</param>
/// <param name="daysCovered">How many days from its date a row covers.</param>
/// <param name="sameFigures">Whether two rows of one date state the same figures.</param>
/// <param name="filedByImport">The rows this pass may take; one another writer owns is left alone.</param>
/// <param name="beforeWithdrawal">Called with the dates of the rows about to be deleted.</param>
internal sealed class EarlySymbolRows<TRow>(
    DbContext dbContext,
    CompanySymbolDataset kind,
    string dataset,
    string dateColumn,
    int daysCovered,
    Expression<Func<RowPair<TRow>, bool>> sameFigures,
    Expression<Func<TRow, bool>> filedByImport = null,
    Func<IReadOnlyCollection<DateOnly>, CancellationToken, Task> beforeWithdrawal = null
) : IEarlySymbolRows
    where TRow : class
{
    // The four tables share these columns by name and no base type.
    private const string Id = nameof(DailyShortVolume.Id);
    private const string ListingId = nameof(DailyShortVolume.EquityListingId);
    private const string ListedTicker = nameof(DailyShortVolume.ListedTicker);

    private readonly Func<RowPair<TRow>, bool> _haveSameFigures = sameFigures.Compile();

    public CompanySymbolDataset Dataset => kind;

    public async Task<List<(Guid EquityListingId, string Ticker)>> WithEarlyRows(
        CancellationToken cancellationToken
    )
    {
        // FundSymbolStartRule.FirstOwnDate, in a form the database can evaluate per start.
        var offset = 1 - daysCovered;
        var rows = FiledByImport(dbContext.Set<TRow>());
        var starts = await dbContext
            .Set<EquityListingFundSymbolStart>()
            .Where(start =>
                start.ConfirmedAt != null
                && rows.Any(row =>
                    EF.Property<Guid>(row, ListingId) == start.EquityListingId
                    && EF.Property<string>(row, ListedTicker) == start.Ticker
                    && EF.Property<DateOnly>(row, dateColumn) < start.StartsOn.AddDays(offset)
                )
            )
            .Select(start => new { start.EquityListingId, start.Ticker })
            .ToListAsync(cancellationToken);
        return starts.ConvertAll(start => (start.EquityListingId, start.Ticker));
    }

    public async Task<EarlySymbolRowCounts> Reconcile(
        FundSymbolRowPlan plan,
        bool write,
        CancellationToken cancellationToken
    )
    {
        var firstOwnDate = FundSymbolStartRule.FirstOwnDate(plan.StartsOn, daysCovered);
        var before = Before(plan.FundListingId, firstOwnDate);
        var early = await Dated(
                FiledByImport(before)
                    .Where(row => EF.Property<string>(row, ListedTicker) == plan.Ticker)
            )
            .ToListAsync(cancellationToken);
        var excluded = await before.CountAsync(cancellationToken) - early.Count;
        if (early.Count == 0)
            return new EarlySymbolRowCounts { Dataset = dataset, Excluded = excluded };

        // The earlier company's own row for a date always stands.
        var taken = plan.TargetListingId is { } target
            ? await Dated(Before(target, firstOwnDate))
                .ToDictionaryAsync(row => row.Date, row => row.Figures, cancellationToken)
            : [];
        DateOnly LastDay(DatedRow row) => row.Date.AddDays(daysCovered - 1);
        var covered = plan.TargetListingId is null
            ? []
            : early
                .Where(row => FundSymbolStartRule.IsCovered(row.Date, plan.EarlierSpans))
                .ToList();
        // A fund start that is not settled on the other side leaves every row; a cover-page start, the
        // rows it would refuse.
        var waiting = plan.Destination.IsUndecided
            ? early
            : covered
                .Where(row => !taken.ContainsKey(row.Date) && plan.Destination.Waits(LastDay(row)))
                .ToList();
        var collided = covered.Where(row => taken.ContainsKey(row.Date)).Except(waiting).ToList();
        var moved = covered
            .Except(waiting)
            .Except(collided)
            .Where(row => !plan.Destination.Refuses(LastDay(row)))
            .ToList();
        var identical = collided.Count(row =>
            _haveSameFigures(new() { Left = row.Figures, Right = taken[row.Date] })
        );
        var withdrawn = early.Except(waiting).Except(collided).Except(moved).ToList();
        var counts = new EarlySymbolRowCounts
        {
            Dataset = dataset,
            Early = early.Count,
            Moved = moved.Count,
            Withdrawn = withdrawn.Count,
            Waiting = waiting.Count,
            IdenticalCollisions = identical,
            ConflictingCollisions = collided.Count - identical,
            Excluded = excluded,
            MovableByHullOnly = plan.TargetListingId is null
                ? 0
                : withdrawn
                    .Except(covered)
                    .Count(row =>
                        !taken.ContainsKey(row.Date)
                        && !plan.Destination.Refuses(LastDay(row))
                        && FundSymbolStartRule.IsWithinHull(row.Date, plan.EarlierSpans)
                    ),
            FirstTakenOn = early.Except(waiting).Min(row => (DateOnly?)row.Date),
        };
        if (!write)
            return counts;

        if (moved.Count > 0)
        {
            if (plan.TargetListingId is not { } targetListingId)
                throw new InvalidOperationException("Rows can move only to a proven listing.");
            await Move(moved, targetListingId, cancellationToken);
        }
        await Remove([.. withdrawn, .. collided], cancellationToken);
        return counts;
    }

    public async Task<List<PlacedSymbolRows>> Place(
        IReadOnlyCollection<CompanySymbolRowPlan> plans,
        bool write,
        CancellationToken cancellationToken
    )
    {
        var planned = plans.ToDictionary(plan => plan.Symbol.Listing.EquityListingId);
        var listingIds = planned.Keys.ToList();
        var taken = plans.All(plan => plan.Destinations.Count == 0)
            ? []
            : await Taken(listingIds)
                .ToDictionaryAsync(
                    row => (row.ListingId, row.ClosedListingId, row.Date),
                    row => row.HasSameFigures,
                    cancellationToken
                );
        var placed =
            new Dictionary<
                (Guid ListingId, CompanySymbolRowOutcome Outcome, Guid? ClosedListingId),
                (DateOnly First, DateOnly Last, int Count)
            >();
        void Add(
            Guid listingId,
            CompanySymbolRowOutcome outcome,
            Guid? closedListingId,
            DateOnly date
        )
        {
            var key = (listingId, outcome, closedListingId);
            placed[key] = placed.TryGetValue(key, out var range)
                ? (
                    date < range.First ? date : range.First,
                    date > range.Last ? date : range.Last,
                    range.Count + 1
                )
                : (date, date, 1);
        }

        var moving = new Dictionary<Guid, List<DatedRow>>();
        var duplicates = new List<DatedRow>();
        var rows = Questioned(FiledByImport(dbContext.Set<TRow>()), listingIds);
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (Planned(planned, row) is not { } plan)
                continue;
            var (closed, unresolved) = CompanySymbolStartRule.Place(
                plan.Symbol,
                DaysOf(row.Date),
                namesNumber: kind == CompanySymbolDataset.FailsToDeliver
            );
            if (closed == null)
            {
                if (unresolved is { } reason)
                    Add(row.ListingId, reason, null, row.Date);
                continue;
            }
            var outcome = Settle(
                row.Date,
                plan.Destinations[closed.ListingId],
                taken.TryGetValue(
                    (row.ListingId, closed.ListingId, row.Date),
                    out var hasSameFigures
                )
                    ? hasSameFigures
                    : null
            );
            var leaves =
                outcome
                is CompanySymbolRowOutcome.Moves
                    or CompanySymbolRowOutcome.IdenticalDuplicate
                    or CompanySymbolRowOutcome.ConflictingDuplicate;
            Add(row.ListingId, outcome, leaves ? closed.ListingId : null, row.Date);
            if (!write || !leaves)
                continue;
            var dated = new DatedRow { Id = row.Id, Date = row.Date };
            if (outcome != CompanySymbolRowOutcome.Moves)
                duplicates.Add(dated);
            else if (moving.TryGetValue(closed.ListingId, out var others))
                others.Add(dated);
            else
                moving[closed.ListingId] = [dated];
        }

        if (filedByImport != null)
        {
            var anotherWriters = Expression.Lambda<Func<TRow, bool>>(
                Expression.Not(filedByImport.Body),
                filedByImport.Parameters
            );
            foreach (
                var row in await Questioned(dbContext.Set<TRow>().Where(anotherWriters), listingIds)
                    .ToListAsync(cancellationToken)
            )
                if (Planned(planned, row) != null)
                    Add(row.ListingId, CompanySymbolRowOutcome.OtherWriter, null, row.Date);
        }

        foreach (var (closedListingId, moved) in moving)
            await Move(moved, closedListingId, cancellationToken);
        await Remove(duplicates, cancellationToken);

        return placed
            .Select(entry => new PlacedSymbolRows(
                entry.Key.ListingId,
                kind,
                entry.Key.Outcome,
                entry.Key.ClosedListingId,
                entry.Value.First,
                entry.Value.Last,
                entry.Value.Count
            ))
            .ToList();
    }

    // A listing that took its ticker over from another name can still have a start under the old one.
    private static CompanySymbolRowPlan Planned(
        IReadOnlyDictionary<Guid, CompanySymbolRowPlan> planned,
        QuestionedRow row
    ) =>
        planned.GetValueOrDefault(row.ListingId) is { } plan
        && plan.Symbol.Listing.ListedTicker == row.Ticker
            ? plan
            : null;

    // Keys and dates only: a listing can have years of rows, and one statement reads every listing's.
    private IQueryable<QuestionedRow> Questioned(IQueryable<TRow> rows, List<Guid> listingIds) =>
        from start in dbContext.Set<EquityListingCompanySymbolStart>()
        where listingIds.Contains(start.EquityListingId)
        from row in rows
        where
            EF.Property<Guid>(row, ListingId) == start.EquityListingId
            && EF.Property<string>(row, ListedTicker) == start.Ticker
            && EF.Property<DateOnly>(row, dateColumn) < start.QuestionedBefore
        select new QuestionedRow
        {
            Id = EF.Property<Guid>(row, Id),
            ListingId = start.EquityListingId,
            Ticker = start.Ticker,
            Date = EF.Property<DateOnly>(row, dateColumn),
        };

    // The dates in question for which a closed listing with the symbol has a row too, and whether the two
    // state the same figures, compared in the database so that none is read.
    private IQueryable<TakenRow> Taken(List<Guid> listingIds)
    {
        var rows = dbContext.Set<TRow>();
        var pairs =
            from start in dbContext.Set<EquityListingCompanySymbolStart>()
            where listingIds.Contains(start.EquityListingId) && start.StartsOn != null
            from closed in dbContext.Set<EquityListing>()
            where
                closed.Ticker == start.Ticker
                && closed.MarketCountryCode == "US"
                && closed.DelistedOn != null
            from own in FiledByImport(rows)
            where
                EF.Property<Guid>(own, ListingId) == start.EquityListingId
                && EF.Property<string>(own, ListedTicker) == start.Ticker
                && EF.Property<DateOnly>(own, dateColumn) < start.QuestionedBefore
            from other in rows
            where
                EF.Property<Guid>(other, ListingId) == closed.Id
                && EF.Property<DateOnly>(other, dateColumn)
                    == EF.Property<DateOnly>(own, dateColumn)
            select new RowPair<TRow>
            {
                LeftListingId = start.EquityListingId,
                RightListingId = closed.Id,
                Date = EF.Property<DateOnly>(own, dateColumn),
                Left = own,
                Right = other,
            };
        var pair = sameFigures.Parameters[0];
        MemberAssignment Bind(string member, Expression value) =>
            Expression.Bind(typeof(TakenRow).GetProperty(member), value);
        return pairs.Select(
            Expression.Lambda<Func<RowPair<TRow>, TakenRow>>(
                Expression.MemberInit(
                    Expression.New(typeof(TakenRow)),
                    Bind(
                        nameof(TakenRow.ListingId),
                        Expression.Property(pair, nameof(RowPair<TRow>.LeftListingId))
                    ),
                    Bind(
                        nameof(TakenRow.ClosedListingId),
                        Expression.Property(pair, nameof(RowPair<TRow>.RightListingId))
                    ),
                    Bind(
                        nameof(TakenRow.Date),
                        Expression.Property(pair, nameof(RowPair<TRow>.Date))
                    ),
                    Bind(nameof(TakenRow.HasSameFigures), sameFigures.Body)
                ),
                pair
            )
        );
    }

    // The order the fund pass settles its rows in: the closed company's own row for the date stands, and
    // a row its listing's starts refuse would only be withdrawn there.
    private CompanySymbolRowOutcome Settle(
        DateOnly date,
        DestinationStarts destination,
        bool? takenWithSameFigures
    )
    {
        if (destination.IsUndecided)
            return CompanySymbolRowOutcome.ClosedListingUndecided;
        if (takenWithSameFigures is { } same)
            return same
                ? CompanySymbolRowOutcome.IdenticalDuplicate
                : CompanySymbolRowOutcome.ConflictingDuplicate;
        var lastDay = date.AddDays(daysCovered - 1);
        if (destination.Waits(lastDay))
            return CompanySymbolRowOutcome.ClosedListingUndecided;
        return destination.Refuses(lastDay)
            ? CompanySymbolRowOutcome.ClosedListingRefuses
            : CompanySymbolRowOutcome.Moves;
    }

    // The archive settles nothing on a closed market, so a row of several days is judged by its trading
    // days alone.
    private List<DateOnly> DaysOf(DateOnly date)
    {
        if (daysCovered == 1)
            return [date];
        var trading = Enumerable
            .Range(0, daysCovered)
            .Select(date.AddDays)
            .Where(UsMarketCalendar.IsTradingDay)
            .ToList();
        return trading.Count > 0 ? trading : [date];
    }

    private Task<int> Move(
        IReadOnlyCollection<DatedRow> rows,
        Guid listingId,
        CancellationToken cancellationToken
    ) =>
        ByIds(rows)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => EF.Property<Guid>(row, ListingId), listingId),
                cancellationToken
            );

    private async Task Remove(
        IReadOnlyCollection<DatedRow> rows,
        CancellationToken cancellationToken
    )
    {
        if (rows.Count == 0)
            return;
        if (beforeWithdrawal != null)
            await beforeWithdrawal([.. rows.Select(row => row.Date)], cancellationToken);
        await ByIds(rows).ExecuteDeleteAsync(cancellationToken);
    }

    private IQueryable<TRow> Before(Guid listingId, DateOnly date) =>
        dbContext
            .Set<TRow>()
            .AsNoTracking()
            .Where(row =>
                EF.Property<Guid>(row, ListingId) == listingId
                && EF.Property<DateOnly>(row, dateColumn) < date
            );

    private IQueryable<TRow> FiledByImport(IQueryable<TRow> rows) =>
        filedByImport == null ? rows : rows.Where(filedByImport);

    private IQueryable<DatedRow> Dated(IQueryable<TRow> rows) =>
        rows.Select(row => new DatedRow
        {
            Id = EF.Property<Guid>(row, Id),
            Date = EF.Property<DateOnly>(row, dateColumn),
            Figures = row,
        });

    private IQueryable<TRow> ByIds(IEnumerable<DatedRow> rows)
    {
        var ids = rows.Select(row => row.Id).ToList();
        return dbContext.Set<TRow>().Where(row => ids.Contains(EF.Property<Guid>(row, Id)));
    }

    private sealed class DatedRow
    {
        public Guid Id { get; init; }
        public DateOnly Date { get; init; }
        public TRow Figures { get; init; }
    }

    private sealed class QuestionedRow
    {
        public Guid Id { get; init; }
        public Guid ListingId { get; init; }
        public string Ticker { get; init; }
        public DateOnly Date { get; init; }
    }

    private sealed class TakenRow
    {
        public Guid ListingId { get; init; }
        public Guid ClosedListingId { get; init; }
        public DateOnly Date { get; init; }
        public bool HasSameFigures { get; init; }
    }
}
