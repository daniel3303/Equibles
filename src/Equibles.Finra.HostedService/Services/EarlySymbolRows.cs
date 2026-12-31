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
    Func<TRow, TRow, bool> sameFigures,
    Expression<Func<TRow, bool>> filedByImport = null,
    Func<IReadOnlyCollection<DateOnly>, CancellationToken, Task> beforeWithdrawal = null
) : IEarlySymbolRows
    where TRow : class
{
    // The four tables share these columns by name and no base type.
    private const string Id = nameof(DailyShortVolume.Id);
    private const string ListingId = nameof(DailyShortVolume.EquityListingId);
    private const string ListedTicker = nameof(DailyShortVolume.ListedTicker);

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
        var identical = collided.Count(row => sameFigures(row.Figures, taken[row.Date]));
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
        CompanySymbolRowPlan plan,
        bool write,
        CancellationToken cancellationToken
    )
    {
        var ticker = plan.Symbol.Listing.ListedTicker;
        var questioned = Before(
                plan.Symbol.Listing.EquityListingId,
                plan.Symbol.QuestionedBefore ?? DateOnly.MaxValue
            )
            .Where(row => EF.Property<string>(row, ListedTicker) == ticker);
        var rows = await Dated(FiledByImport(questioned)).ToListAsync(cancellationToken);
        var closedIds = plan.Destinations.Keys.ToList();
        var taken =
            closedIds.Count == 0
                ? []
                : (
                    await dbContext
                        .Set<TRow>()
                        .AsNoTracking()
                        .Where(row => closedIds.Contains(EF.Property<Guid>(row, ListingId)))
                        .Select(row => new
                        {
                            ListingId = EF.Property<Guid>(row, ListingId),
                            Date = EF.Property<DateOnly>(row, dateColumn),
                            Figures = row,
                        })
                        .ToListAsync(cancellationToken)
                ).ToDictionary(row => (row.ListingId, row.Date), row => row.Figures);

        var placed =
            new List<(DatedRow Row, Guid? ClosedListingId, CompanySymbolRowOutcome Outcome)>();
        foreach (var row in rows)
        {
            var (closedListingId, unresolved) = CompanySymbolStartRule.Place(
                plan.Symbol,
                DaysOf(row.Date)
            );
            if (closedListingId is { } closed)
            {
                var outcome = Settle(
                    row,
                    plan.Destinations[closed],
                    taken.GetValueOrDefault((closed, row.Date))
                );
                placed.Add((row, Leaves(outcome) ? closed : null, outcome));
            }
            else if (unresolved is { } reason)
            {
                placed.Add((row, null, reason));
            }
        }

        if (write)
        {
            foreach (
                var group in placed
                    .Where(row => row.Outcome == CompanySymbolRowOutcome.Moves)
                    .GroupBy(row => row.ClosedListingId)
            )
                if (group.Key is { } targetListingId)
                    await Move(
                        [.. group.Select(row => row.Row)],
                        targetListingId,
                        cancellationToken
                    );
            await Remove(
                [
                    .. placed
                        .Where(row =>
                            row.Outcome
                                is CompanySymbolRowOutcome.IdenticalDuplicate
                                    or CompanySymbolRowOutcome.ConflictingDuplicate
                        )
                        .Select(row => row.Row),
                ],
                cancellationToken
            );
        }

        var outcomes = placed
            .GroupBy(row => (row.Outcome, row.ClosedListingId))
            .Select(group => new PlacedSymbolRows(
                kind,
                group.Key.Outcome,
                group.Key.ClosedListingId,
                [.. group.Select(row => row.Row.Date).Order()]
            ))
            .ToList();
        var others = await OtherWriters(questioned, rows, cancellationToken);
        if (others.Count > 0)
            outcomes.Add(new(kind, CompanySymbolRowOutcome.OtherWriter, null, others));
        return outcomes;
    }

    private static bool Leaves(CompanySymbolRowOutcome outcome) =>
        outcome
            is CompanySymbolRowOutcome.Moves
                or CompanySymbolRowOutcome.IdenticalDuplicate
                or CompanySymbolRowOutcome.ConflictingDuplicate;

    // The order the fund pass settles its rows in: the closed company's own row for the date stands, and
    // a row its listing's starts refuse would only be withdrawn there.
    private CompanySymbolRowOutcome Settle(DatedRow row, DestinationStarts destination, TRow taken)
    {
        if (destination.IsUndecided)
            return CompanySymbolRowOutcome.ClosedListingUndecided;
        if (taken != null)
            return sameFigures(row.Figures, taken)
                ? CompanySymbolRowOutcome.IdenticalDuplicate
                : CompanySymbolRowOutcome.ConflictingDuplicate;
        var lastDay = row.Date.AddDays(daysCovered - 1);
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

    private async Task<List<DateOnly>> OtherWriters(
        IQueryable<TRow> questioned,
        IReadOnlyCollection<DatedRow> imported,
        CancellationToken cancellationToken
    )
    {
        if (filedByImport == null)
            return [];
        var filed = imported.Select(row => row.Date).ToHashSet();
        var all = await questioned
            .Select(row => EF.Property<DateOnly>(row, dateColumn))
            .OrderBy(date => date)
            .ToListAsync(cancellationToken);
        return all.Where(date => !filed.Contains(date)).ToList();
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
}
