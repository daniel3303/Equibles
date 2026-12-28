using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;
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
                .Where(row =>
                    !taken.ContainsKey(row.Date) && plan.Destination.Waits(LastDay(row))
                )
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
            await ByIds(moved)
                .ExecuteUpdateAsync(
                    set =>
                        set.SetProperty(row => EF.Property<Guid>(row, ListingId), targetListingId),
                    cancellationToken
                );
        }
        List<DatedRow> removed = [.. withdrawn, .. collided];
        if (removed.Count > 0)
        {
            if (beforeWithdrawal != null)
                await beforeWithdrawal([.. removed.Select(row => row.Date)], cancellationToken);
            await ByIds(removed).ExecuteDeleteAsync(cancellationToken);
        }
        return counts;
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
