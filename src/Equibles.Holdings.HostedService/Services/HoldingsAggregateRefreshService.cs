using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.Core.AutoWiring;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Recomputes the per-quarter AUM and sector-allocation snapshots that power
/// /holdings/stats and /holdings/trends.
///
/// The live multi-distinct GROUP BY on InstitutionalHoldings cannot finish
/// inside the 30s Npgsql command timeout at production scale (~5-15M rows per
/// quarter * ~100 quarters). This service filters by a single ReportDate
/// first, so the ReportDate-leading quarter-slice index narrows the scan to
/// one quarter's slice and the multi-distinct only ever sees that slice.
///
/// Entry points:
/// <list type="bullet">
///   <item><c>RebuildQuarterAsync</c> — single quarter, bounded work; called
///     by the drain worker for each quarter whose <c>DirtyAt</c> cooldown has
///     elapsed.</item>
///   <item><c>RebuildRecentAsync</c> — top-N most recent quarters; called by
///     the daily safety-net worker. Bounded cost regardless of how many
///     historical quarters the table holds.</item>
///   <item><c>RebuildAllAsync</c> — enumerates every distinct ReportDate;
///     called by the one-time first-boot backfill. Each quarter is wrapped in
///     its own try/catch so a single bad quarter (e.g. a unique-key collision
///     from a parallel consumer rebuild) doesn't abort the whole pass.</item>
/// </list>
///
/// Writes go through FlexLabs <c>UpsertRange</c> (single <c>INSERT … ON
/// CONFLICT</c>) and <c>ExecuteDeleteAsync</c> (single <c>DELETE</c>) so the
/// consumer and the safety-net worker can rebuild the same ReportDate
/// concurrently without a TOCTOU race between "load existing → mutate → save".
/// </summary>
[Service]
public class HoldingsAggregateRefreshService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HoldingsAggregateRefreshService> _logger;

    public HoldingsAggregateRefreshService(
        IServiceScopeFactory scopeFactory,
        ILogger<HoldingsAggregateRefreshService> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public virtual Task RebuildQuarterAsync(
        DateOnly reportDate,
        CancellationToken cancellationToken
    ) => RebuildQuarterAsync(reportDate, commandTimeout: null, cancellationToken);

    public virtual async Task RebuildQuarterAsync(
        DateOnly reportDate,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await RebuildQuarterInScope(
            scope.ServiceProvider,
            reportDate,
            commandTimeout,
            cancellationToken
        );
    }

    public Task RebuildAllAsync(CancellationToken cancellationToken) =>
        RebuildAllAsync(commandTimeout: null, cancellationToken);

    public async Task RebuildAllAsync(TimeSpan? commandTimeout, CancellationToken cancellationToken)
    {
        var reportDates = await LoadReportDates(
            query => query.OrderBy(d => d),
            commandTimeout,
            cancellationToken
        );
        await RebuildReportDates(reportDates, commandTimeout, cancellationToken);
    }

    public Task RebuildRecentAsync(int quarters, CancellationToken cancellationToken) =>
        RebuildRecentAsync(quarters, commandTimeout: null, cancellationToken);

    public async Task RebuildRecentAsync(
        int quarters,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        if (quarters <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quarters),
                "Must rebuild at least one quarter."
            );
        }

        // Take the N most recent ReportDate values. Bounded cost regardless of
        // how many historical quarters exist — historical snapshots only refresh
        // when the consumer marks them dirty (or via the first-boot backfill).
        var reportDates = await LoadReportDates(
            query => query.OrderByDescending(d => d).Take(quarters),
            commandTimeout,
            cancellationToken
        );
        await RebuildReportDates(reportDates, commandTimeout, cancellationToken);
    }

    private async Task<List<DateOnly>> LoadReportDates(
        Func<IQueryable<DateOnly>, IQueryable<DateOnly>> orderAndLimit,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        if (commandTimeout is not null)
        {
            dbContext.Database.SetCommandTimeout(commandTimeout.Value);
        }

        // 13F quarter ends only: Schedule 13D/G rows carry per-day event dates,
        // so without the filter the "N most recent report dates" the daily
        // safety net rebuilds are the last N business days of 13D/G activity —
        // not the recent 13F quarters it exists to protect.
        var distinctDates = InstitutionalHoldingReportDateQueries.Get13FReportDates(dbContext);
        return await orderAndLimit(distinctDates).ToListAsync(cancellationToken);
    }

    private async Task RebuildReportDates(
        List<DateOnly> reportDates,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        _logger.LogInformation(
            "Rebuilding holdings aggregate snapshots for {Count} quarter(s)",
            reportDates.Count
        );

        var failed = 0;
        foreach (var reportDate in reportDates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                await RebuildQuarterInScope(
                    scope.ServiceProvider,
                    reportDate,
                    commandTimeout,
                    cancellationToken
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Defence in depth on top of the race-free upsert path. If one
                // quarter throws (transient DB failure, schema drift, etc.),
                // log and keep going — the rest of the snapshot table is still
                // worth refreshing this cycle.
                failed++;
                _logger.LogError(
                    ex,
                    "Failed to rebuild holdings aggregate snapshot for {ReportDate}; continuing with remaining quarters",
                    reportDate
                );
            }
        }

        if (failed > 0)
        {
            _logger.LogWarning(
                "Holdings aggregate snapshot rebuild finished with {Failed}/{Total} quarter(s) failed",
                failed,
                reportDates.Count
            );
        }
    }

    private async Task RebuildQuarterInScope(
        IServiceProvider services,
        DateOnly reportDate,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var dbContext = services.GetRequiredService<EquiblesFinancialDbContext>();
        if (commandTimeout is not null)
        {
            dbContext.Database.SetCommandTimeout(commandTimeout.Value);
        }

        async Task PublishSnapshotGeneration()
        {
            await UpsertSectorSnapshots(dbContext, reportDate, cancellationToken);
            await UpsertStockActivitySnapshots(dbContext, reportDate, cancellationToken);
            await UpsertHolderSnapshots(dbContext, reportDate, cancellationToken);
            await BeforeCombinedLaneRefresh(reportDate, cancellationToken);
            await RefreshCombinedLane(dbContext, reportDate, cancellationToken);

            // AumQuarterlySnapshot also carries the drain's renewable DirtyAt lease.
            // Write it last so the transaction does not lock that row while the
            // expensive aggregate families are still being rebuilt; otherwise the
            // separate renewal connection blocks behind this transaction and a valid
            // long rebuild inevitably outlives its lease.
            await UpsertAumSnapshot(dbContext, reportDate, cancellationToken);
            await StampHolderIntelligence(dbContext, reportDate, cancellationToken);
        }

        if (!dbContext.Database.IsRelational())
        {
            await PublishSnapshotGeneration();
            return;
        }

        // Activity rows and the holder-union denominator are one published generation.
        // Without this transaction, readers can observe the new combined activity between
        // statements while HolderQuarterlySnapshot still represents the prior rebuild.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        await PublishSnapshotGeneration();
        await transaction.CommitAsync(cancellationToken);
    }

    // Test seam for observing the generation between the holder and combined calculations. The
    // relational transaction must keep every write invisible until the latter finishes and the
    // whole generation commits.
    protected virtual Task BeforeCombinedLaneRefresh(
        DateOnly reportDate,
        CancellationToken cancellationToken
    ) => Task.CompletedTask;

    // Maintains the open filing window's combined-lane snapshot
    // (StockQuarterlyActivityCombined). While the newest quarter's 45-day window is
    // open its market-wide view must carry non-filers forward at their prior-quarter
    // positions; the live combined aggregation costs ~30s+ (GROUP BY over two quarters
    // plus correlated NOT-EXISTS probes), so it runs HERE — once per dirty-quarter
    // drain — and consumers read the materialised rows. Rebuilt when either side of
    // the comparison changes (the open quarter's own rebuild, or the prior quarter's —
    // the carry-forward reads prior-quarter rows, so an amendment there shifts the
    // combined view too). When the window is closed the lane is retired outright: the
    // plain snapshot is authoritative and a stale carry-forward row must never
    // survive into the closed quarter (the daily safety net rebuilds the newest
    // quarters, giving retirement a reliable trigger).
    private async Task RefreshCombinedLane(
        EquiblesFinancialDbContext dbContext,
        DateOnly rebuiltReportDate,
        CancellationToken cancellationToken
    )
    {
        var dates = InstitutionalHoldingReportDateQueries.Get13FReportDates(dbContext);
        var latest = await dates.OrderByDescending(d => d).FirstOrDefaultAsync(cancellationToken);
        if (latest == default)
        {
            return;
        }

        if (!CombinedQuarterHelper.IsFilingWindowOpen(latest))
        {
            await dbContext
                .Set<StockQuarterlyActivityCombined>()
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext
                .Set<StockQuarterlyListingActivity>()
                .Where(row => row.IsCombined)
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext
                .Set<StockQuarterlyRankingActivity>()
                .Where(row => row.IsCombined)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        var previous = await dates
            .Where(date => date < latest)
            .OrderByDescending(d => d)
            .FirstOrDefaultAsync(cancellationToken);
        if (previous == default)
        {
            // First quarter on record: there is nothing to carry forward, so the
            // combined view degenerates to the plain snapshot — leave the lane empty
            // and let consumers fall back.
            await dbContext
                .Set<StockQuarterlyActivityCombined>()
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext
                .Set<StockQuarterlyListingActivity>()
                .Where(row => row.IsCombined)
                .ExecuteDeleteAsync(cancellationToken);
            await dbContext
                .Set<StockQuarterlyRankingActivity>()
                .Where(row => row.IsCombined)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        // Only the two quarters feeding the comparison affect the combined rows; a
        // historical quarter's rebuild (backfill, old amendment) must not re-run the
        // expensive lane.
        if (rebuiltReportDate != latest && rebuiltReportDate != previous)
        {
            return;
        }

        // The repository owns the combined query shapes (and raises this scope's
        // command timeout when composing them); constructed directly over the scoped
        // context — not resolved from DI, so test harnesses that stub the scope with
        // only a DbContext keep working — it reuses the exact semantics the live lane
        // serves, so materialised and live figures can never drift apart.
        var repository = new InstitutionalHoldingRepository(dbContext);
        var activity = await repository
            .GetQuarterlyActivityCombined(latest, previous)
            .ToListAsync(cancellationToken);
        var churn = (
            await repository
                .GetQuarterlyNewSoldOutPositionsCombined(latest, previous)
                .ToListAsync(cancellationToken)
        ).ToDictionary(c => c.CommonStockId);

        var computedAt = DateTime.UtcNow;
        var listingRows = await repository.GetLiveListingShareActivity(
            latest,
            previous,
            combined: true,
            activity.Select(row => row.CommonStockId).ToArray(),
            cancellationToken
        );
        foreach (var listing in listingRows)
            listing.ComputedAt = computedAt;
        var listingTotalsByStock = listingRows
            .GroupBy(row => row.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group => new
                {
                    CurrentShares = group.Sum(row => row.CurrentShares),
                    PreviousShares = group.Sum(row => row.PreviousShares),
                    UnmatchedCurrentShares = group.Sum(row => row.UnmatchedCurrentShares),
                    UnmatchedPreviousShares = group.Sum(row => row.UnmatchedPreviousShares),
                }
            );
        var rows = activity
            .Select(a =>
            {
                if (!listingTotalsByStock.TryGetValue(a.CommonStockId, out var listingTotals))
                {
                    throw new InvalidOperationException(
                        $"Combined holdings activity for stock {a.CommonStockId} has no listing-share rows."
                    );
                }
                churn.TryGetValue(a.CommonStockId, out var c);
                return new StockQuarterlyActivityCombined
                {
                    EquityIssuerId = a.CommonStockId,
                    ReportDate = latest,
                    PreviousReportDate = previous,
                    CurrentShares = listingTotals.CurrentShares,
                    PreviousShares = listingTotals.PreviousShares,
                    CurrentValue = a.CurrentValue,
                    PreviousValue = a.PreviousValue,
                    // Shares on the listing rows' restated basis, as the totals.
                    UnmatchedCurrentShares = listingTotals.UnmatchedCurrentShares,
                    UnmatchedPreviousShares = listingTotals.UnmatchedPreviousShares,
                    UnmatchedCurrentValue = a.UnmatchedCurrentValue,
                    UnmatchedPreviousValue = a.UnmatchedPreviousValue,
                    CurrentFilerCount = a.CurrentFilerCount,
                    PreviousFilerCount = a.PreviousFilerCount,
                    NewFilerCount = c?.NewFilerCount ?? 0,
                    SoldOutFilerCount = c?.SoldOutFilerCount ?? 0,
                    ComputedAt = computedAt,
                };
            })
            .ToList();

        if (rows.Count > 0)
        {
            await dbContext
                .Set<StockQuarterlyActivityCombined>()
                .UpsertRange(rows)
                .On(a => new { a.EquityIssuerId, a.ReportDate })
                .WhenMatched(
                    (_, incoming) =>
                        new StockQuarterlyActivityCombined
                        {
                            PreviousReportDate = incoming.PreviousReportDate,
                            CurrentShares = incoming.CurrentShares,
                            PreviousShares = incoming.PreviousShares,
                            CurrentValue = incoming.CurrentValue,
                            PreviousValue = incoming.PreviousValue,
                            UnmatchedCurrentShares = incoming.UnmatchedCurrentShares,
                            UnmatchedPreviousShares = incoming.UnmatchedPreviousShares,
                            UnmatchedCurrentValue = incoming.UnmatchedCurrentValue,
                            UnmatchedPreviousValue = incoming.UnmatchedPreviousValue,
                            CurrentFilerCount = incoming.CurrentFilerCount,
                            PreviousFilerCount = incoming.PreviousFilerCount,
                            NewFilerCount = incoming.NewFilerCount,
                            SoldOutFilerCount = incoming.SoldOutFilerCount,
                            ComputedAt = incoming.ComputedAt,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Rows for stocks no longer in the combined view, and any stale rows from a
        // PREVIOUS window's quarter (a new quarter opened before the old lane was
        // retired): one delete covers both.
        var currentStockIds = rows.Select(r => r.EquityIssuerId).ToList();
        await dbContext
            .Set<StockQuarterlyActivityCombined>()
            .Where(s => s.ReportDate != latest || !currentStockIds.Contains(s.EquityIssuerId))
            .ExecuteDeleteAsync(cancellationToken);

        await dbContext
            .Set<StockQuarterlyListingActivity>()
            .Where(row => row.IsCombined && row.ReportDate != latest)
            .ExecuteDeleteAsync(cancellationToken);
        await ReplaceListingActivitySnapshots(
            dbContext,
            latest,
            isCombined: true,
            listingRows,
            cancellationToken
        );

        await dbContext
            .Set<StockQuarterlyRankingActivity>()
            .Where(row => row.IsCombined && row.ReportDate != latest)
            .ExecuteDeleteAsync(cancellationToken);
        await ReplaceRankingActivitySnapshots(
            dbContext,
            latest,
            previous,
            isCombined: true,
            rows.Select(row => (row.ToActivity(), row.ToChurn())).ToList(),
            listingRows,
            computedAt,
            cancellationToken
        );
    }

    // Per-(holder, quarter) AUM aggregates for the institutions browse ranking
    // and per-holder snapshot lookups. Form 13F rows only — Schedule 13D/G rows
    // share the holdings table but carry event dates and single positions, and
    // would otherwise corrupt the per-holder totals. The same quarter-bounded
    // shape as the other steps: the ReportDate-leading covering index narrows
    // the scan to one quarter's slice before the per-holder GROUP BY runs.
    private static async Task UpsertHolderSnapshots(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var aggregates = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h => h.ReportDate == reportDate && h.FilingType == FilingType.Form13F)
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g => new
            {
                InstitutionalHolderId = g.Key,
                FilingDate = g.Max(h => h.FilingDate),
                Aum = g.Sum(h => h.Value),
                PositionCount = g.Count(),
                StockCount = g.Select(h => h.EquityIssuerId).Distinct().Count(),
            })
            .ToListAsync(cancellationToken);

        var computedAt = DateTime.UtcNow;
        var snapshots = aggregates
            .Select(a => new HolderQuarterlySnapshot
            {
                InstitutionalHolderId = a.InstitutionalHolderId,
                ReportDate = reportDate,
                FilingDate = a.FilingDate,
                Aum = a.Aum,
                PositionCount = a.PositionCount,
                StockCount = a.StockCount,
                ComputedAt = computedAt,
            })
            .ToList();

        var positiveHolderIds = snapshots.Select(s => s.InstitutionalHolderId).ToList();
        var emptyFilings = await dbContext
            .Set<InstitutionalFiling>()
            .Zero13FRestatements()
            .Where(f =>
                f.ReportDate == reportDate && !positiveHolderIds.Contains(f.InstitutionalHolderId)
            )
            .GroupBy(f => f.InstitutionalHolderId)
            .Select(g => new { HolderId = g.Key, FilingDate = g.Max(f => f.FilingDate) })
            .ToListAsync(cancellationToken);
        snapshots.AddRange(
            emptyFilings.Select(f => new HolderQuarterlySnapshot
            {
                InstitutionalHolderId = f.HolderId,
                ReportDate = reportDate,
                FilingDate = f.FilingDate,
                ComputedAt = computedAt,
            })
        );

        if (snapshots.Count > 0)
        {
            // Single INSERT … ON CONFLICT (InstitutionalHolderId, ReportDate)
            // DO UPDATE … for the whole batch. Race-free against a parallel
            // rebuild of the same quarter.
            await dbContext
                .Set<HolderQuarterlySnapshot>()
                .UpsertRange(snapshots)
                .On(s => new { s.InstitutionalHolderId, s.ReportDate })
                .WhenMatched(
                    (_, incoming) =>
                        new HolderQuarterlySnapshot
                        {
                            FilingDate = incoming.FilingDate,
                            Aum = incoming.Aum,
                            PositionCount = incoming.PositionCount,
                            StockCount = incoming.StockCount,
                            ComputedAt = incoming.ComputedAt,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Holders with no remaining 13F rows for this quarter (amendment wiped
        // the filing, or the rows were 13D/G all along) — drop their stale rows
        // so the ranking can't surface a phantom filer. When `snapshots` is
        // empty this collapses to "delete every holder row for this quarter".
        var currentHolderIds = snapshots.Select(s => s.InstitutionalHolderId).ToList();
        await dbContext
            .Set<HolderQuarterlySnapshot>()
            .Where(s =>
                s.ReportDate == reportDate && !currentHolderIds.Contains(s.InstitutionalHolderId)
            )
            .ExecuteDeleteAsync(cancellationToken);
    }

    // The holder-intelligence drain recomputes a quarter whose holdings changed, and the quarter
    // after it, whose trades compare against it. A fresh stamp also defeats a rebuild in flight.
    private static async Task StampHolderIntelligence(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var now = DateTime.UtcNow;
        var states = new[] { reportDate, reportDate.AddDays(1).AddMonths(3).AddDays(-1) }
            .Where(quarter => HolderTenureCalculator.QuarterIndex(quarter) != null)
            .Select(quarter => new HolderIntelligenceQuarterState
            {
                ReportDate = quarter,
                DirtyAt = now,
            })
            .ToList();
        if (states.Count == 0)
            return;
        await dbContext
            .Set<HolderIntelligenceQuarterState>()
            .UpsertRange(states)
            .On(state => state.ReportDate)
            .WhenMatched(
                (_, incoming) => new HolderIntelligenceQuarterState { DirtyAt = incoming.DirtyAt }
            )
            .RunAsync(cancellationToken);
    }

    private static async Task UpsertAumSnapshot(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        // Filtering by ReportDate first narrows the scan via the ReportDate-leading
        // quarter-slice index, so the multi-distinct aggregate only
        // touches one quarter's slice. GroupBy on the same column then folds
        // to a single output row. Form 13F only: a 13G/A whose event date lands
        // exactly on a 13F quarter end (the common annual-amendment case)
        // stores a Schedule row alongside the same holder+stock's 13F row, and
        // without the filter that overlapping stake double counts into the
        // market-wide totals.
        var aggregate = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h => h.ReportDate == reportDate && h.FilingType == FilingType.Form13F)
            .GroupBy(h => h.ReportDate)
            .Select(g => new
            {
                TotalValue = g.Sum(h => h.Value),
                FilerCount = g.Select(h => h.InstitutionalHolderId).Distinct().Count(),
                PositionCount = g.Count(),
                StockCount = g.Select(h => h.EquityIssuerId).Distinct().Count(),
                FilingCount = g.Select(h => h.AccessionNumber).Distinct().Count(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        var emptyFilings = await dbContext
            .Set<InstitutionalFiling>()
            .Zero13FRestatements()
            .Where(f =>
                f.ReportDate == reportDate
                && !dbContext
                    .Set<InstitutionalHolding>()
                    .Any(h =>
                        h.ReportDate == reportDate
                        && h.FilingType == FilingType.Form13F
                        && h.InstitutionalHolderId == f.InstitutionalHolderId
                    )
            )
            .Select(f => f.InstitutionalHolderId)
            .Distinct()
            .CountAsync(cancellationToken);

        if (aggregate is null && emptyFilings == 0)
        {
            // Quarter exists only in the snapshot table now (e.g. all holdings
            // for it were deleted). Drop the stale row so /stats and /trends
            // don't keep reporting phantom AUM for a now-empty quarter.
            await dbContext
                .Set<AumQuarterlySnapshot>()
                .Where(s => s.ReportDate == reportDate)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        var snapshot = new AumQuarterlySnapshot
        {
            ReportDate = reportDate,
            TotalValue = aggregate?.TotalValue ?? 0,
            FilerCount = (aggregate?.FilerCount ?? 0) + emptyFilings,
            PositionCount = aggregate?.PositionCount ?? 0,
            StockCount = aggregate?.StockCount ?? 0,
            FilingCount = (aggregate?.FilingCount ?? 0) + emptyFilings,
            ComputedAt = DateTime.UtcNow,
        };

        // Single INSERT … ON CONFLICT (ReportDate) DO UPDATE …
        // Race-free against a parallel rebuild for the same quarter.
        await dbContext
            .Set<AumQuarterlySnapshot>()
            .UpsertRange(snapshot)
            .On(s => s.ReportDate)
            .WhenMatched(
                (_, incoming) =>
                    new AumQuarterlySnapshot
                    {
                        TotalValue = incoming.TotalValue,
                        FilerCount = incoming.FilerCount,
                        PositionCount = incoming.PositionCount,
                        StockCount = incoming.StockCount,
                        FilingCount = incoming.FilingCount,
                        ComputedAt = incoming.ComputedAt,
                    }
            )
            .RunAsync(cancellationToken);
    }

    private static async Task UpsertSectorSnapshots(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        // Same quarter-bounded shape: filter holdings first, then join the
        // stock/industry/sector taxonomy. The aggregate produces one row per
        // (ReportDate, SectorId). Form 13F only — see UpsertAumSnapshot for the
        // quarter-end 13G/A double-count this filter prevents.
        var rows = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h => h.ReportDate == reportDate && h.FilingType == FilingType.Form13F)
            .Join(
                dbContext.Set<EquityIssuer>(),
                h => h.EquityIssuerId,
                s => s.Id,
                (h, s) => new { h.Value, s.IndustryId }
            )
            .Join(
                dbContext.Set<Industry>(),
                x => x.IndustryId,
                i => i.Id,
                (x, i) => new { x.Value, i.SectorId }
            )
            .Where(x => x.SectorId != null)
            .GroupBy(x => x.SectorId!.Value)
            .Select(g => new { SectorId = g.Key, TotalValue = g.Sum(x => x.Value) })
            .Join(
                dbContext.Set<Sector>(),
                a => a.SectorId,
                s => s.Id,
                (a, s) =>
                    new
                    {
                        a.SectorId,
                        SectorName = s.Name,
                        a.TotalValue,
                    }
            )
            .ToListAsync(cancellationToken);

        var computedAt = DateTime.UtcNow;
        var snapshots = rows.Select(r => new SectorQuarterlySnapshot
            {
                ReportDate = reportDate,
                SectorId = r.SectorId,
                SectorName = r.SectorName,
                TotalValue = r.TotalValue,
                ComputedAt = computedAt,
            })
            .ToList();

        if (snapshots.Count > 0)
        {
            // Single INSERT … ON CONFLICT (ReportDate, SectorId) DO UPDATE …
            // for the whole batch. Race-free against a parallel rebuild.
            await dbContext
                .Set<SectorQuarterlySnapshot>()
                .UpsertRange(snapshots)
                .On(s => new { s.ReportDate, s.SectorId })
                .WhenMatched(
                    (_, incoming) =>
                        new SectorQuarterlySnapshot
                        {
                            SectorName = incoming.SectorName,
                            TotalValue = incoming.TotalValue,
                            ComputedAt = incoming.ComputedAt,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Sectors that no longer have positions for this quarter — drop them
        // so /trends doesn't render a chart line for an empty allocation. A
        // single DELETE … WHERE … NOT IN (…) removes the race window that the
        // previous load-then-delete had. When `snapshots` is empty (the
        // quarter has no remaining sector exposure), this collapses to
        // "delete every sector row for this quarter".
        var currentSectorIds = snapshots.Select(s => s.SectorId).ToList();
        await dbContext
            .Set<SectorQuarterlySnapshot>()
            .Where(s => s.ReportDate == reportDate && !currentSectorIds.Contains(s.SectorId))
            .ExecuteDeleteAsync(cancellationToken);
    }

    // Per-stock cross-sectional activity for the conviction heat map: current vs
    // prior-quarter shares/value/filer counts plus the new/sold-out filer counts.
    // Mirrors InstitutionalHoldingRepository.GetQuarterlyActivity and
    // GetQuarterlyNewSoldOutPositions exactly — the same numbers the heat map used
    // to derive live (a two-quarter scan + ~millions of correlated NOT-EXISTS
    // probes), here computed once per dirty quarter and read back per row.
    private static async Task UpsertStockActivitySnapshots(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        // A date without Form 13F positions (a Schedule 13D/G event date a stub dirtied) is not
        // a quarter: carrying the prior quarter's listings forward would publish a sold-out row
        // for every one of them, so the date's activity rows are removed instead.
        var is13FReportDate = await HoldingsRollupRefresher.Is13FReportDate(
            dbContext,
            reportDate,
            cancellationToken
        );
        if (!is13FReportDate)
        {
            await dbContext
                .Set<StockQuarterlyActivity>()
                .Where(s => s.ReportDate == reportDate)
                .ExecuteDeleteAsync(cancellationToken);
            await ReplaceListingActivitySnapshots(
                dbContext,
                reportDate,
                isCombined: false,
                [],
                cancellationToken
            );
            await dbContext
                .Set<StockQuarterlyRankingActivity>()
                .Where(row => row.ReportDate == reportDate && !row.IsCombined)
                .ExecuteDeleteAsync(cancellationToken);
            return;
        }

        // The prior quarter on record. default(DateOnly) when this is the
        // earliest — no holding row carries that date, so every "previous"
        // predicate below is simply false and, with no filer of that quarter,
        // no position counts as new.
        // Form 13F only: Schedule 13D/G rows carry event-driven report dates
        // clustered around quarter-ends, and would otherwise resolve the prior
        // quarter to a sparse non-quarter date where almost no stock has a
        // holding, collapsing every PreviousFilerCount to zero.
        var previousReportDate = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h => h.ReportDate < reportDate && h.FilingType == FilingType.Form13F)
            .Select(h => h.ReportDate)
            .OrderByDescending(d => d)
            .FirstOrDefaultAsync(cancellationToken);
        var hasPrevious = previousReportDate != default;
        // Positions of filers without a 13F for the other quarter are kept apart, so the buy and
        // sell movers compare like for like (see StockQuarterlyActivity.UnmatchedCurrentShares
        // and Compared13FHolderIds, which also pairs the two sides of a comparable CIK move).
        var comparedCurrent = dbContext.Compared13FHolderIds(reportDate, previousReportDate);
        var comparedPrevious = dbContext.Compared13FHolderIds(previousReportDate, reportDate);

        var activity = await dbContext
            .Set<InstitutionalHolding>()
            .TagWithCallSite()
            .Where(h =>
                (h.ReportDate == reportDate || h.ReportDate == previousReportDate)
                && h.FilingType == FilingType.Form13F
                && h.Issuer.Presentation.Listing.Active
            )
            .AsActivityLegs()
            .GroupBy(h => h.EquityIssuerId)
            .Select(g => new
            {
                CommonStockId = g.Key,
                CurrentShares = g.Sum(h => h.ReportDate == reportDate ? h.Shares : 0L),
                PreviousShares = g.Sum(h => h.ReportDate == previousReportDate ? h.Shares : 0L),
                CurrentValue = g.Sum(h => h.ReportDate == reportDate ? h.Value : 0L),
                PreviousValue = g.Sum(h => h.ReportDate == previousReportDate ? h.Value : 0L),
                UnmatchedCurrentShares = g.Sum(h =>
                    h.ReportDate == reportDate && !comparedCurrent.Contains(h.InstitutionalHolderId)
                        ? h.Shares
                        : 0L
                ),
                UnmatchedPreviousShares = g.Sum(h =>
                    h.ReportDate == previousReportDate
                    && !comparedPrevious.Contains(h.InstitutionalHolderId)
                        ? h.Shares
                        : 0L
                ),
                UnmatchedCurrentValue = g.Sum(h =>
                    h.ReportDate == reportDate && !comparedCurrent.Contains(h.InstitutionalHolderId)
                        ? h.Value
                        : 0L
                ),
                UnmatchedPreviousValue = g.Sum(h =>
                    h.ReportDate == previousReportDate
                    && !comparedPrevious.Contains(h.InstitutionalHolderId)
                        ? h.Value
                        : 0L
                ),
                CurrentFilerCount = g.Where(h => h.ReportDate == reportDate)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
                PreviousFilerCount = g.Where(h => h.ReportDate == previousReportDate)
                    .Select(h => h.InstitutionalHolderId)
                    .Distinct()
                    .Count(),
            })
            .ToListAsync(cancellationToken);

        var listingActivity = await dbContext
            .Set<InstitutionalHolding>()
            .TagWithCallSite()
            .Where(h =>
                (h.ReportDate == reportDate || h.ReportDate == previousReportDate)
                && h.FilingType == FilingType.Form13F
            )
            .AsActivityLegs()
            .Join(
                dbContext.Set<EquityIssuer>(),
                holding => holding.EquityIssuerId,
                stock => stock.Id,
                (holding, stock) => new { Holding = holding, Stock = stock }
            )
            .Where(row => row.Stock.Presentation.Listing.Active)
            .GroupBy(row => new
            {
                row.Holding.EquityIssuerId,
                PriceSeriesTicker = row.Holding.ListedTicker
                    ?? row.Stock.Presentation.Listing.Ticker,
            })
            .Select(group => new
            {
                group.Key.EquityIssuerId,
                group.Key.PriceSeriesTicker,
                CurrentShares = group.Sum(row =>
                    row.Holding.ReportDate == reportDate ? row.Holding.Shares : 0L
                ),
                PreviousShares = group.Sum(row =>
                    row.Holding.ReportDate == previousReportDate ? row.Holding.Shares : 0L
                ),
                UnmatchedCurrentShares = group.Sum(row =>
                    row.Holding.ReportDate == reportDate
                    && !comparedCurrent.Contains(row.Holding.InstitutionalHolderId)
                        ? row.Holding.Shares
                        : 0L
                ),
                UnmatchedPreviousShares = group.Sum(row =>
                    row.Holding.ReportDate == previousReportDate
                    && !comparedPrevious.Contains(row.Holding.InstitutionalHolderId)
                        ? row.Holding.Shares
                        : 0L
                ),
            })
            .ToListAsync(cancellationToken);

        var churn = (
            await BuildChurnQuery(dbContext, reportDate, previousReportDate)
                .ToListAsync(cancellationToken)
        ).ToDictionary(c => c.CommonStockId);
        var concentrationByListing = (
            await LoadListingConcentration(dbContext, reportDate, cancellationToken)
        ).ToDictionary(row => (row.EquityIssuerId, row.PriceSeriesTicker));

        var computedAt = DateTime.UtcNow;
        var rows = activity
            .Select(a =>
            {
                churn.TryGetValue(a.CommonStockId, out var c);
                return new StockQuarterlyActivity
                {
                    EquityIssuerId = a.CommonStockId,
                    ReportDate = reportDate,
                    PreviousReportDate = hasPrevious ? previousReportDate : null,
                    CurrentShares = a.CurrentShares,
                    PreviousShares = a.PreviousShares,
                    CurrentValue = a.CurrentValue,
                    PreviousValue = a.PreviousValue,
                    UnmatchedCurrentShares = a.UnmatchedCurrentShares,
                    UnmatchedPreviousShares = a.UnmatchedPreviousShares,
                    UnmatchedCurrentValue = a.UnmatchedCurrentValue,
                    UnmatchedPreviousValue = a.UnmatchedPreviousValue,
                    CurrentFilerCount = a.CurrentFilerCount,
                    PreviousFilerCount = a.PreviousFilerCount,
                    NewFilerCount = c?.NewFilerCount ?? 0,
                    SoldOutFilerCount = c?.SoldOutFilerCount ?? 0,
                    ComputedAt = computedAt,
                };
            })
            .ToList();

        if (rows.Count > 0)
        {
            await dbContext
                .Set<StockQuarterlyActivity>()
                .UpsertRange(rows)
                .On(a => new { a.EquityIssuerId, a.ReportDate })
                .WhenMatched(
                    (_, incoming) =>
                        new StockQuarterlyActivity
                        {
                            PreviousReportDate = incoming.PreviousReportDate,
                            CurrentShares = incoming.CurrentShares,
                            PreviousShares = incoming.PreviousShares,
                            CurrentValue = incoming.CurrentValue,
                            PreviousValue = incoming.PreviousValue,
                            UnmatchedCurrentShares = incoming.UnmatchedCurrentShares,
                            UnmatchedPreviousShares = incoming.UnmatchedPreviousShares,
                            UnmatchedCurrentValue = incoming.UnmatchedCurrentValue,
                            UnmatchedPreviousValue = incoming.UnmatchedPreviousValue,
                            CurrentFilerCount = incoming.CurrentFilerCount,
                            PreviousFilerCount = incoming.PreviousFilerCount,
                            NewFilerCount = incoming.NewFilerCount,
                            SoldOutFilerCount = incoming.SoldOutFilerCount,
                            ComputedAt = incoming.ComputedAt,
                        }
                )
                .RunAsync(cancellationToken);
        }

        // Stocks with no exposure in either quarter — drop their stale rows for
        // this quarter so the heat map can't render a phantom point.
        var currentStockIds = rows.Select(r => r.EquityIssuerId).ToList();
        await dbContext
            .Set<StockQuarterlyActivity>()
            .Where(s => s.ReportDate == reportDate && !currentStockIds.Contains(s.EquityIssuerId))
            .ExecuteDeleteAsync(cancellationToken);

        var listingRows = listingActivity
            .Select(row =>
            {
                // A listing with only prior-quarter rows is sold out this quarter: zeros,
                // never nulls, so readers do not fall back to the live aggregate for it.
                concentrationByListing.TryGetValue(
                    (row.EquityIssuerId, row.PriceSeriesTicker),
                    out var concentration
                );
                return new StockQuarterlyListingActivity
                {
                    EquityIssuerId = row.EquityIssuerId,
                    ReportDate = reportDate,
                    IsCombined = false,
                    PriceSeriesTicker = row.PriceSeriesTicker,
                    CurrentShares = row.CurrentShares,
                    PreviousShares = row.PreviousShares,
                    UnmatchedCurrentShares = row.UnmatchedCurrentShares,
                    UnmatchedPreviousShares = row.UnmatchedPreviousShares,
                    CurrentValue = concentration?.TotalValue ?? 0L,
                    CurrentFilerCount = concentration?.HolderCount ?? 0,
                    HolderValueSquaredSum = concentration?.ValueSquaredSum ?? 0d,
                    TopOneValue = concentration?.TopOneValue ?? 0L,
                    TopFiveValue = concentration?.TopFiveValue ?? 0L,
                    TopTenValue = concentration?.TopTenValue ?? 0L,
                    ComputedAt = computedAt,
                };
            })
            .ToList();
        await ReplaceListingActivitySnapshots(
            dbContext,
            reportDate,
            isCombined: false,
            listingRows,
            cancellationToken
        );
        await ReplaceRankingActivitySnapshots(
            dbContext,
            reportDate,
            hasPrevious ? previousReportDate : null,
            isCombined: false,
            rows.Select(row => (row.ToActivity(), row.ToChurn())).ToList(),
            listingRows,
            computedAt,
            cancellationToken
        );
    }

    // The market-wide rankings' rows (StockQuarterlyRankingActivity): the issuer row itself for an
    // issuer without an exchange-traded product, else one row per product and one for its other
    // lines. Shares come from the listing rows, already on one split basis, so a security's rows
    // always sum to the listings they name.
    private static async Task ReplaceRankingActivitySnapshots(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        DateOnly? previousReportDate,
        bool isCombined,
        List<(MarketWideStockActivity Activity, MarketWideStockChurn Churn)> issuers,
        List<StockQuarterlyListingActivity> listings,
        DateTime computedAt,
        CancellationToken cancellationToken
    )
    {
        var productsByIssuer = (
            await dbContext.LoadProductActivity(
                reportDate,
                previousReportDate ?? default,
                isCombined,
                cancellationToken
            )
        ).ToLookup(row => row.EquityIssuerId);
        var listingsByIssuer = listings.ToLookup(row => row.EquityIssuerId);

        var rows = new List<StockQuarterlyRankingActivity>();
        foreach (var (activity, churn) in issuers)
        {
            var products = productsByIssuer[activity.CommonStockId].ToList();
            if (products.Count == 0)
            {
                rows.Add(
                    new StockQuarterlyRankingActivity
                    {
                        EquityIssuerId = activity.CommonStockId,
                        CurrentShares = activity.CurrentShares,
                        PreviousShares = activity.PreviousShares,
                        CurrentValue = activity.CurrentValue,
                        PreviousValue = activity.PreviousValue,
                        UnmatchedCurrentShares = activity.UnmatchedCurrentShares,
                        UnmatchedPreviousShares = activity.UnmatchedPreviousShares,
                        UnmatchedCurrentValue = activity.UnmatchedCurrentValue,
                        UnmatchedPreviousValue = activity.UnmatchedPreviousValue,
                        CurrentFilerCount = activity.CurrentFilerCount,
                        PreviousFilerCount = activity.PreviousFilerCount,
                        NewFilerCount = churn.NewFilerCount,
                        SoldOutFilerCount = churn.SoldOutFilerCount,
                    }
                );
                continue;
            }

            var productTickers = products
                .Where(product => product.EquityListingId != null)
                .Select(product => product.ProductTicker)
                .ToHashSet(StringComparer.Ordinal);
            var sharesBySecurity = listingsByIssuer[activity.CommonStockId]
                .ToLookup(listing =>
                    productTickers.Contains(listing.PriceSeriesTicker)
                        ? listing.PriceSeriesTicker
                        : null
                );
            rows.AddRange(
                products.Select(product =>
                {
                    var listingShares = sharesBySecurity[product.ProductTicker].ToList();
                    var currentShares = listingShares.Sum(listing => listing.CurrentShares);
                    var previousShares = listingShares.Sum(listing => listing.PreviousShares);
                    var unmatchedCurrentShares = listingShares.Sum(listing =>
                        listing.UnmatchedCurrentShares
                    );
                    var unmatchedPreviousShares = listingShares.Sum(listing =>
                        listing.UnmatchedPreviousShares
                    );
                    // A listing row is one symbol's. Where another security held the symbol at the
                    // previous quarter end, the filed shares are the later one's and the rest,
                    // carried positions included, are the earlier one's.
                    if (product.IsPredecessor)
                    {
                        var successor = products.SingleOrDefault(other =>
                            !other.IsPredecessor && other.ProductTicker == product.ProductTicker
                        );
                        currentShares -= successor?.FiledShares ?? 0;
                        unmatchedCurrentShares -= successor?.UnmatchedFiledShares ?? 0;
                    }
                    else if (
                        products.Any(other =>
                            other.IsPredecessor && other.ProductTicker == product.ProductTicker
                        )
                    )
                    {
                        (currentShares, previousShares) = (product.FiledShares, 0);
                        (unmatchedCurrentShares, unmatchedPreviousShares) = (
                            product.UnmatchedFiledShares,
                            0
                        );
                    }
                    return new StockQuarterlyRankingActivity
                    {
                        EquityIssuerId = product.EquityIssuerId,
                        EquityListingId = product.EquityListingId,
                        ProductTicker = product.ProductTicker,
                        CurrentShares = currentShares,
                        PreviousShares = previousShares,
                        CurrentValue = product.CurrentValue,
                        PreviousValue = product.PreviousValue,
                        UnmatchedCurrentShares = unmatchedCurrentShares,
                        UnmatchedPreviousShares = unmatchedPreviousShares,
                        UnmatchedCurrentValue = product.UnmatchedCurrentValue,
                        UnmatchedPreviousValue = product.UnmatchedPreviousValue,
                        CurrentFilerCount = product.CurrentFilerCount,
                        PreviousFilerCount = product.PreviousFilerCount,
                        NewFilerCount = product.NewFilerCount,
                        SoldOutFilerCount = product.SoldOutFilerCount,
                    };
                })
            );
        }
        foreach (var row in rows)
        {
            row.ReportDate = reportDate;
            row.PreviousReportDate = previousReportDate;
            row.IsCombined = isCombined;
            row.ComputedAt = computedAt;
        }

        await dbContext
            .Set<StockQuarterlyRankingActivity>()
            .Where(row => row.ReportDate == reportDate && row.IsCombined == isCombined)
            .ExecuteDeleteAsync(cancellationToken);
        if (rows.Count == 0)
            return;

        // An upsert, since another worker may have rebuilt the quarter after the delete.
        await dbContext
            .Set<StockQuarterlyRankingActivity>()
            .UpsertRange(rows)
            .On(row => new
            {
                row.EquityIssuerId,
                row.ReportDate,
                row.IsCombined,
                row.EquityListingId,
            })
            .WhenMatched(
                (_, incoming) =>
                    new StockQuarterlyRankingActivity
                    {
                        ProductTicker = incoming.ProductTicker,
                        PreviousReportDate = incoming.PreviousReportDate,
                        CurrentShares = incoming.CurrentShares,
                        PreviousShares = incoming.PreviousShares,
                        CurrentValue = incoming.CurrentValue,
                        PreviousValue = incoming.PreviousValue,
                        UnmatchedCurrentShares = incoming.UnmatchedCurrentShares,
                        UnmatchedPreviousShares = incoming.UnmatchedPreviousShares,
                        UnmatchedCurrentValue = incoming.UnmatchedCurrentValue,
                        UnmatchedPreviousValue = incoming.UnmatchedPreviousValue,
                        CurrentFilerCount = incoming.CurrentFilerCount,
                        PreviousFilerCount = incoming.PreviousFilerCount,
                        NewFilerCount = incoming.NewFilerCount,
                        SoldOutFilerCount = incoming.SoldOutFilerCount,
                        ComputedAt = incoming.ComputedAt,
                    }
            )
            .RunAsync(cancellationToken);
    }

    private static async Task ReplaceListingActivitySnapshots(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        bool isCombined,
        List<StockQuarterlyListingActivity> rows,
        CancellationToken cancellationToken
    )
    {
        await dbContext
            .Set<StockQuarterlyListingActivity>()
            .Where(row => row.ReportDate == reportDate && row.IsCombined == isCombined)
            .ExecuteDeleteAsync(cancellationToken);

        if (rows.Count == 0)
            return;

        await dbContext
            .Set<StockQuarterlyListingActivity>()
            .UpsertRange(rows)
            .On(row => new
            {
                row.EquityIssuerId,
                row.ReportDate,
                row.IsCombined,
                row.PriceSeriesTicker,
            })
            .WhenMatched(
                (_, incoming) =>
                    new StockQuarterlyListingActivity
                    {
                        CurrentShares = incoming.CurrentShares,
                        PreviousShares = incoming.PreviousShares,
                        UnmatchedCurrentShares = incoming.UnmatchedCurrentShares,
                        UnmatchedPreviousShares = incoming.UnmatchedPreviousShares,
                        CurrentValue = incoming.CurrentValue,
                        CurrentFilerCount = incoming.CurrentFilerCount,
                        HolderValueSquaredSum = incoming.HolderValueSquaredSum,
                        TopOneValue = incoming.TopOneValue,
                        TopFiveValue = incoming.TopFiveValue,
                        TopTenValue = incoming.TopTenValue,
                        ComputedAt = incoming.ComputedAt,
                    }
            )
            .RunAsync(cancellationToken);
    }

    // Per-listing concentration numerators for the quarter: each filer's common-share value (the
    // rule of HoldingActivityLegQueries.AsActivityLegs, restated in both branches) summed over its
    // rows in that exact listing, then counted, totalled, squared and ranked, the figures the
    // exact-listing request reads need without grouping the holdings corpus. Npgsql ranks in
    // SQL over the same joins as the listing-shares query; other providers rank in memory.
    internal static async Task<List<ListingConcentrationRow>> LoadListingConcentration(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        if (dbContext.Database.IsNpgsql())
        {
            return await dbContext
                .Database.SqlQuery<ListingConcentrationRow>(
                    $"""
                    WITH filer_values AS (
                        SELECT i."EquityIssuerId",
                               COALESCE(i."ListedTicker", e1."Ticker") AS "PriceSeriesTicker",
                               i."InstitutionalHolderId",
                               sum(CASE WHEN i."ShareType" = {(int)ShareType.Shares}
                                             AND i."OptionType" IS NULL
                                        THEN i."Value" ELSE 0 END) AS "Value"
                        FROM "InstitutionalHolding" AS i
                        INNER JOIN "EquityIssuer" AS e ON i."EquityIssuerId" = e."Id"
                        LEFT JOIN "EquityIssuerPresentation" AS e0 ON e."Id" = e0."EquityIssuerId"
                        LEFT JOIN "EquityListing" AS e1 ON e0."EquityListingId" = e1."Id"
                        WHERE i."ReportDate" = {reportDate}
                          AND i."FilingType" = {(int)FilingType.Form13F}
                          AND e1."Active"
                        GROUP BY i."EquityIssuerId", COALESCE(i."ListedTicker", e1."Ticker"), i."InstitutionalHolderId"
                    ), ranked AS (
                        SELECT *, row_number() OVER (
                            PARTITION BY "EquityIssuerId", "PriceSeriesTicker" ORDER BY "Value" DESC
                        ) AS "Rank"
                        FROM filer_values
                    )
                    SELECT "EquityIssuerId",
                           "PriceSeriesTicker",
                           count(*)::int AS "HolderCount",
                           sum("Value")::bigint AS "TotalValue",
                           sum("Value"::float8 * "Value"::float8) AS "ValueSquaredSum",
                           COALESCE(sum("Value") FILTER (WHERE "Rank" <= 1), 0)::bigint AS "TopOneValue",
                           COALESCE(sum("Value") FILTER (WHERE "Rank" <= 5), 0)::bigint AS "TopFiveValue",
                           COALESCE(sum("Value") FILTER (WHERE "Rank" <= 10), 0)::bigint AS "TopTenValue"
                    FROM ranked
                    GROUP BY "EquityIssuerId", "PriceSeriesTicker"
                    """
                )
                .ToListAsync(cancellationToken);
        }

        var filerValues = await dbContext
            .Set<InstitutionalHolding>()
            .Where(h =>
                h.ReportDate == reportDate
                && h.FilingType == FilingType.Form13F
                && h.Issuer.Presentation.Listing.Active
            )
            .Select(h => new
            {
                h.EquityIssuerId,
                PriceSeriesTicker = h.ListedTicker ?? h.Issuer.Presentation.Listing.Ticker,
                h.InstitutionalHolderId,
                Value = h.ShareType == ShareType.Shares && h.OptionType == null ? h.Value : 0L,
            })
            .ToListAsync(cancellationToken);
        return filerValues
            .GroupBy(row => new
            {
                row.EquityIssuerId,
                row.PriceSeriesTicker,
                row.InstitutionalHolderId,
            })
            .Select(group => new
            {
                group.Key.EquityIssuerId,
                group.Key.PriceSeriesTicker,
                Value = group.Sum(row => row.Value),
            })
            .GroupBy(filer => new { filer.EquityIssuerId, filer.PriceSeriesTicker })
            .Select(group =>
            {
                var ordered = group.Select(filer => filer.Value).OrderByDescending(v => v).ToList();
                return new ListingConcentrationRow
                {
                    EquityIssuerId = group.Key.EquityIssuerId,
                    PriceSeriesTicker = group.Key.PriceSeriesTicker,
                    HolderCount = ordered.Count,
                    TotalValue = ordered.Sum(),
                    ValueSquaredSum = ordered.Sum(v => (double)v * v),
                    TopOneValue = ordered.Take(1).Sum(),
                    TopFiveValue = ordered.Take(5).Sum(),
                    TopTenValue = ordered.Take(10).Sum(),
                };
            })
            .ToList();
    }

    // Per-stock churn: the same numbers GetQuarterlyNewSoldOutPositions defines ("new" =
    // holder holds the stock this quarter but not last; "sold-out" = the reverse), computed
    // as two grouped passes instead of that method's correlated NOT-EXISTS probes. The inner
    // grouping collapses the two-quarter slice to one row per (stock, holder) with presence
    // flags; the outer grouping counts the flag combinations per stock. The probe-based shape
    // re-seeked the index once per scanned row — millions of lookups, ~35s per rebuild at
    // prod scale — while this shape is one index-only scan plus two hash aggregates (~8x
    // faster), and a rebuild runs on every dirty-quarter drain. Internal so the translation
    // test can pin that the chained-GroupBy shape stays translatable on the Npgsql provider.
    // A missing position proves an entry or exit only when its filer reported a 13F for the
    // other quarter, so only filers of both quarters count: a first-time filer's book is no buy
    // and a confidential quarter is no sale.
    internal static IQueryable<MarketWideStockChurn> BuildChurnQuery(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        DateOnly previousReportDate
    )
    {
        var filedCurrent = dbContext.Filed13FHolderIds(reportDate);
        var filedPrevious = dbContext.Filed13FHolderIds(previousReportDate);
        return dbContext
            .Set<InstitutionalHolding>()
            .TagWithCallSite()
            // Each row needs its filer in the other quarter's set. Written as one OR per side so
            // Postgres keeps the ReportDate index scan and probes each set as a hashed subplan;
            // a bare IN is pulled up into a join whose estimates explode.
            .Where(h =>
                (h.ReportDate == reportDate || h.ReportDate == previousReportDate)
                && h.FilingType == FilingType.Form13F
                && h.Issuer.Presentation.Listing.Active
                && (h.ReportDate == reportDate || filedCurrent.Contains(h.InstitutionalHolderId))
                && (
                    h.ReportDate == previousReportDate
                    || filedPrevious.Contains(h.InstitutionalHolderId)
                )
            )
            .GroupBy(h => new { h.EquityIssuerId, h.InstitutionalHolderId })
            .Select(g => new
            {
                g.Key.EquityIssuerId,
                HasCurrent = g.Max(h => h.ReportDate == reportDate ? 1 : 0),
                HasPrevious = g.Max(h => h.ReportDate == previousReportDate ? 1 : 0),
            })
            .GroupBy(p => p.EquityIssuerId)
            .Select(g => new MarketWideStockChurn
            {
                CommonStockId = g.Key,
                NewFilerCount = g.Count(p => p.HasCurrent == 1 && p.HasPrevious == 0),
                SoldOutFilerCount = g.Count(p => p.HasPrevious == 1 && p.HasCurrent == 0),
            });
    }
}

// Ad hoc row of LoadListingConcentration. Public and unsealed because the lazy-loading proxy
// convention validates every type a SqlQuery materialises.
public class ListingConcentrationRow
{
    public Guid EquityIssuerId { get; set; }
    public string PriceSeriesTicker { get; set; }
    public int HolderCount { get; set; }
    public long TotalValue { get; set; }
    public double ValueSquaredSum { get; set; }
    public long TopOneValue { get; set; }
    public long TopFiveValue { get; set; }
    public long TopTenValue { get; set; }
}
