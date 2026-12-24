using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using QuarterFilersRead = System.Func<
    System.Collections.Generic.IReadOnlyCollection<System.DateOnly>,
    System.Threading.CancellationToken,
    System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyDictionary<
        System.DateOnly,
        Equibles.Holdings.BusinessLogic.Models.QuarterFilers
    >>
>;

namespace Equibles.Holdings.BusinessLogic;

public static class HoldingsComparisonCoverage
{
    /// <summary>
    /// The given holders whose 13F for <paramref name="reportDate"/> withholds its whole book: a
    /// row carried for one of them is withheld, not "not yet filed". Any position counts, where
    /// <see cref="WithheldFilers"/> lists common-share holders only.
    /// </summary>
    public static async Task<HashSet<Guid>> WithheldHolderIds(
        InstitutionalHoldingRepository repository,
        DateOnly reportDate,
        IReadOnlyCollection<Guid> holderIds,
        CancellationToken cancellationToken = default
    ) =>
        holderIds.Count == 0
            ? []
            : (
                await repository
                    .GetWithheldBooks([reportDate], holderIds)
                    .Select(book => book.HolderId)
                    .ToListAsync(cancellationToken)
            ).ToHashSet();

    /// <summary>
    /// The holders of the stock whose 13F for <paramref name="reportDate"/> withholds its whole
    /// book under confidential treatment, largest first, each with the shares it last disclosed
    /// and the quarter they were disclosed for.
    /// </summary>
    public static async Task<IReadOnlyList<HoldingsExcludedFiler>> WithheldFilers(
        InstitutionalHoldingRepository repository,
        EquityIssuer stock,
        DateOnly reportDate,
        IReadOnlyList<StockSplit> splits,
        string listedTicker = null,
        CancellationToken cancellationToken = default
    ) =>
        (
            await WithheldFilersByQuarter(
                repository,
                stock,
                [reportDate],
                splits,
                listedTicker,
                cancellationToken
            )
        ).GetValueOrDefault(reportDate) ?? [];

    /// <summary>
    /// <see cref="WithheldFilers"/> for many quarters at once, keyed by the withheld quarter;
    /// a quarter with none has no entry. It starts from the few withheld books rather than from
    /// every holder of the stock, so a surface that shows a long history can afford it. It needs
    /// no compared predecessor, so the oldest quarter of a history is answered like any other.
    /// A filer's last disclosed quarter is read up to a year back, which covers one that
    /// withholds several quarters running; an older position is no fair stand-in for today's.
    /// </summary>
    public static async Task<
        Dictionary<DateOnly, IReadOnlyList<HoldingsExcludedFiler>>
    > WithheldFilersByQuarter(
        InstitutionalHoldingRepository repository,
        EquityIssuer stock,
        IReadOnlyCollection<DateOnly> reportDates,
        IReadOnlyList<StockSplit> splits,
        string listedTicker = null,
        CancellationToken cancellationToken = default
    )
    {
        // A delisted security leaves the 13F list, so no one holds it at a later quarter end and
        // a position from before the delisting stands in for nothing.
        var delistedOn = await repository.GetDelistedOn(stock, listedTicker, cancellationToken);
        var books = (
            await repository.GetUndisclosedWithheldBooks(reportDates).ToListAsync(cancellationToken)
        )
            .Where(book => delistedOn == null || book.ReportDate <= delistedOn)
            .ToList();
        if (books.Count == 0)
            return [];
        var holderIds = books.Select(book => book.HolderId).Distinct().ToArray();
        var from = books.Min(book => book.ReportDate).AddYears(-1);
        var before = books.Max(book => book.ReportDate);
        var holdings =
            listedTicker == null
                ? repository.Get13FHistoryByStock(stock)
                : repository.Get13FHistoryByListing(stock, listedTicker);
        // This stock's rows only: the withheld books are market-wide, and most never held it.
        // Seek (EquityIssuerId, InstitutionalHolderId, ReportDate) inside the unique key first:
        // grouping straight over the date range made Postgres skip-scan QuarterSlice across every
        // quarter in history (~1,700 probes) even when only 2-4 withheld filers ever held the stock.
        var matched = await holdings
            .Where(h =>
                h.ReportDate >= from
                && h.ReportDate < before
                && holderIds.Contains(h.InstitutionalHolderId)
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
            )
            .OrderBy(h => h.InstitutionalHolderId)
            .ThenBy(h => h.ReportDate)
            .Select(h => new { h.InstitutionalHolderId, h.ReportDate })
            .ToListAsync(cancellationToken);
        if (matched.Count == 0)
            return [];
        var matchedHolderIds = matched
            .Select(row => row.InstitutionalHolderId)
            .Distinct()
            .ToArray();
        var matchedDates = matched.Select(row => row.ReportDate).Distinct().ToArray();
        var positions = await holdings
            .Where(h =>
                matchedDates.Contains(h.ReportDate)
                && matchedHolderIds.Contains(h.InstitutionalHolderId)
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
            )
            .GroupBy(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.ListedTicker,
            })
            .Select(g => new HoldingsPositionShares
            {
                ReportDate = g.Key.ReportDate,
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                ListedTicker = g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
            })
            .ToListAsync(cancellationToken);
        var primaryTicker = UsEquityDirectory.MainLine(stock).Ticker;
        // Only a holder of the stock; one with only options held no shares.
        var held = positions
            .GroupBy(p => (p.InstitutionalHolderId, p.ReportDate))
            .Select(g =>
                (
                    g.Key.InstitutionalHolderId,
                    g.Key.ReportDate,
                    Shares: g.Sum(p =>
                        SplitAdjustment.AdjustShareCount(
                            p.Shares,
                            p.ReportDate,
                            ShareCountSplitScope.ForListedSeries(
                                splits,
                                primaryTicker,
                                p.ListedTicker ?? primaryTicker
                            )
                        )
                    )
                )
            )
            .Where(position => position.Shares > 0)
            .ToLookup(position => position.InstitutionalHolderId);
        var candidates = books
            .Select(book =>
                (
                    book,
                    Last: held[book.HolderId]
                        .Where(position =>
                            position.ReportDate < book.ReportDate
                            && position.ReportDate >= book.ReportDate.AddYears(-1)
                        )
                        .OrderByDescending(position => position.ReportDate)
                        .FirstOrDefault()
                )
            )
            .Where(candidate => candidate.Last.Shares > 0)
            .ToList();
        // A 13F the holder disclosed since then shows no position: it sold, so nothing stands in.
        var soldSince = new HashSet<(Guid HolderId, DateOnly ReportDate)>();
        foreach (
            var gap in candidates
                .Where(candidate =>
                    candidate.Last.ReportDate
                    != HoldingsCorpusCoverage.PreviousQuarterEnd(candidate.book.ReportDate)
                )
                .GroupBy(candidate => (After: candidate.Last.ReportDate, candidate.book.ReportDate))
        )
        {
            var disclosed = await repository
                .GetHolderIdsDisclosing13FBetween(
                    gap.Select(candidate => candidate.book.HolderId).Distinct().ToArray(),
                    gap.Key.After,
                    gap.Key.ReportDate
                )
                .ToListAsync(cancellationToken);
            soldSince.UnionWith(disclosed.Select(holderId => (holderId, gap.Key.ReportDate)));
        }
        return candidates
            .Where(candidate =>
                !soldSince.Contains((candidate.book.HolderId, candidate.book.ReportDate))
            )
            .GroupBy(candidate => candidate.book.ReportDate)
            .ToDictionary(
                group => group.Key,
                group =>
                    (IReadOnlyList<HoldingsExcludedFiler>)
                        group
                            .OrderByDescending(candidate => candidate.Last.Shares)
                            .ThenBy(candidate => candidate.book.HolderId)
                            .Select(candidate => new HoldingsExcludedFiler(
                                candidate.book.HolderId,
                                candidate.book.Name,
                                candidate.Last.Shares
                            )
                            {
                                Cik = candidate.book.Cik,
                                DisclosedFor = candidate.Last.ReportDate,
                            })
                            .ToList()
            );
    }

    public static async Task<Dictionary<DateOnly, HoldingsComparisonStatus>> History(
        InstitutionalHoldingRepository repository,
        EquityIssuer stock,
        IReadOnlyList<DateOnly> dates,
        IReadOnlyList<StockSplit> splits,
        string listedTicker = null,
        DateOnly? combinedReportDate = null,
        CancellationToken cancellationToken = default,
        QuarterFilersRead readFilers = null
    )
    {
        var ordered = dates.Distinct().Order().ToArray();
        if (ordered.Length < 2)
            return [];
        var holdings =
            listedTicker == null
                ? repository.Get13FHistoryByStock(stock)
                : repository.Get13FHistoryByListing(stock, listedTicker);
        // One read carries presence and the shares both like-for-like totals sum, so the change
        // never mixes these live rows with a lagging activity snapshot. The shares are common
        // shares only, as the totals beside the change are; a filer holding only options is
        // still present, with zero shares.
        var positions = await holdings
            .Where(h => ordered.Contains(h.ReportDate))
            .AsActivityLegs()
            .GroupBy(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.ListedTicker,
            })
            .Select(g => new HoldingsPositionShares
            {
                ReportDate = g.Key.ReportDate,
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                ListedTicker = g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
            })
            .ToListAsync(cancellationToken);
        var primaryTicker = UsEquityDirectory.MainLine(stock).Ticker;
        var scopes = positions
            .Select(p => p.ListedTicker ?? primaryTicker)
            .Distinct()
            .ToDictionary(
                series => series,
                series => ShareCountSplitScope.ForListedSeries(splits, primaryTicker, series)
            );
        var shares = positions
            .GroupBy(p => (p.ReportDate, p.InstitutionalHolderId))
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Sum(p =>
                        SplitAdjustment.AdjustShareCount(
                            p.Shares,
                            p.ReportDate,
                            scopes[p.ListedTicker ?? primaryTicker]
                        )
                    )
            );
        var byDate = shares
            .Keys.GroupBy(key => key.ReportDate)
            .ToDictionary(g => g.Key, g => g.Select(key => key.InstitutionalHolderId).ToHashSet());
        var resolved = await CompareQuarters(
            repository,
            ordered,
            byDate,
            cancellationToken,
            readFilers
        );
        var compared = resolved.ToDictionary(
            entry => entry.Key,
            entry =>
                LikeForLike(
                    entry.Value,
                    shares,
                    byDate.GetValueOrDefault(entry.Value.ReportDate) ?? [],
                    byDate.GetValueOrDefault(entry.Value.PreviousReportDate) ?? [],
                    entry.Key == combinedReportDate
                )
        );
        return await WithNames(holdings, ordered, compared, cancellationToken);
    }

    /// <summary>
    /// Compares each quarter with the one before it in <paramref name="ordered"/> (oldest first):
    /// the holders of the stock on either side with no observed 13F on the other side, and the
    /// succession groups compared across a CIK change. Keyed by the later quarter.
    /// </summary>
    /// <param name="readFilers">
    /// <see cref="QuarterFilersReader.Read"/>, to share the quarters' filers between requests; without it they are read
    /// for this call alone.
    /// </param>
    public static async Task<Dictionary<DateOnly, HoldingsComparisonStatus>> CompareQuarters(
        InstitutionalHoldingRepository repository,
        IReadOnlyList<DateOnly> ordered,
        IReadOnlyDictionary<DateOnly, HashSet<Guid>> holdersByDate,
        CancellationToken cancellationToken = default,
        QuarterFilersRead readFilers = null
    )
    {
        var pending = new List<HoldingsComparisonStatus>();
        for (var index = 1; index < ordered.Count; index++)
        {
            var current = ordered[index];
            var previous = ordered[index - 1];
            pending.Add(
                Compare(
                    current,
                    previous,
                    holdersByDate.GetValueOrDefault(current) ?? [],
                    holdersByDate.GetValueOrDefault(previous) ?? []
                )
            );
        }
        return await Resolve(repository, pending, cancellationToken, readFilers);
    }

    // Sums each side over filers with an observed 13F in both quarters. The combined view
    // carries every holder yet to file at its prior position, so those positions sit in both
    // totals instead of being excluded.
    private static HoldingsComparisonStatus LikeForLike(
        HoldingsComparisonStatus status,
        IReadOnlyDictionary<(DateOnly, Guid), long> shares,
        IReadOnlySet<Guid> currentHolders,
        IReadOnlySet<Guid> previousHolders,
        bool combined
    )
    {
        if (!status.ConsecutiveQuarters)
            return status;
        long SharesAt(DateOnly date, Guid holder) => shares.GetValueOrDefault((date, holder));
        var carried = combined ? status.MissingCurrentFilers : new HashSet<Guid>();
        var lapsed = combined ? new HashSet<Guid>() : status.MissingCurrentFilers;
        var current =
            currentHolders
                .Where(id => !status.MissingPreviousFilers.Contains(id))
                .Sum(id => SharesAt(status.ReportDate, id))
            + carried.Sum(id => SharesAt(status.PreviousReportDate, id));
        var previous = previousHolders
            .Where(id => !lapsed.Contains(id))
            .Sum(id => SharesAt(status.PreviousReportDate, id));
        return status with
        {
            MissingCurrentFilers = lapsed,
            ExcludedFilers = status
                .MissingPreviousFilers.Select(id => new HoldingsExcludedFiler(
                    id,
                    null,
                    SharesAt(status.ReportDate, id)
                ))
                .Concat(
                    lapsed.Select(id => new HoldingsExcludedFiler(
                        id,
                        null,
                        SharesAt(status.PreviousReportDate, id)
                    ))
                )
                .ToList(),
            LikeForLike = (current, previous),
        };
    }

    // Names only the filers a note prints.
    private static async Task<Dictionary<DateOnly, HoldingsComparisonStatus>> WithNames(
        IQueryable<InstitutionalHolding> holdings,
        DateOnly[] dates,
        Dictionary<DateOnly, HoldingsComparisonStatus> statuses,
        CancellationToken cancellationToken
    )
    {
        var named = statuses
            .Values.SelectMany(status =>
                status.LargestExcludedFilers.Select(filer => filer.InstitutionalHolderId)
            )
            .Distinct()
            .ToArray();
        if (named.Length == 0)
            return statuses;
        var names = await holdings
            .Where(h => dates.Contains(h.ReportDate) && named.Contains(h.InstitutionalHolderId))
            .Select(h => new
            {
                h.InstitutionalHolderId,
                h.InstitutionalHolder.Name,
                h.InstitutionalHolder.Cik,
            })
            .Distinct()
            .ToDictionaryAsync(h => h.InstitutionalHolderId, cancellationToken);
        return statuses.ToDictionary(
            entry => entry.Key,
            entry =>
                entry.Value with
                {
                    ExcludedFilers = entry
                        .Value.ExcludedFilers.Select(filer =>
                            filer with
                            {
                                Name = names.GetValueOrDefault(filer.InstitutionalHolderId)?.Name,
                                Cik = names.GetValueOrDefault(filer.InstitutionalHolderId)?.Cik,
                            }
                        )
                        .ToList(),
                }
        );
    }

    private sealed class HoldingsPositionShares
    {
        public DateOnly ReportDate { get; init; }
        public Guid InstitutionalHolderId { get; init; }
        public string ListedTicker { get; init; }
        public long Shares { get; init; }
    }

    public static async Task<HoldingsComparisonStatus> Activity(
        InstitutionalHoldingRepository repository,
        IReadOnlyCollection<HolderStockActivity> activity,
        DateOnly current,
        DateOnly previous,
        CancellationToken cancellationToken = default,
        QuarterFilersRead readFilers = null
    )
    {
        var pending = Compare(
            current,
            previous,
            activity
                .Where(row => row.CurrentPositionCount > 0)
                .Select(row => row.InstitutionalHolderId)
                .ToHashSet(),
            activity
                .Where(row => row.PreviousPositionCount > 0)
                .Select(row => row.InstitutionalHolderId)
                .ToHashSet()
        );
        return (await Resolve(repository, [pending], cancellationToken, readFilers))[current];
    }

    private static HoldingsComparisonStatus Compare(
        DateOnly current,
        DateOnly previous,
        HashSet<Guid> currentHolders,
        HashSet<Guid> previousHolders
    ) =>
        new(
            current,
            previous,
            currentHolders.Except(previousHolders).ToHashSet(),
            previousHolders.Except(currentHolders).ToHashSet()
        );

    private static async Task<Dictionary<DateOnly, HoldingsComparisonStatus>> Resolve(
        InstitutionalHoldingRepository repository,
        IReadOnlyList<HoldingsComparisonStatus> pending,
        CancellationToken cancellationToken,
        QuarterFilersRead readFilers
    )
    {
        // Read evidence for every missing side in one command; per-quarter reads amplify
        // the cost of long ownership histories. Same-stock rows already prove filing presence.
        var requested = pending
            .Where(p => p.ConsecutiveQuarters)
            .SelectMany(p =>
                p.MissingPreviousFilers.Select(id => new HoldingsFilingPresence
                    {
                        ReportDate = p.PreviousReportDate,
                        InstitutionalHolderId = id,
                    })
                    .Concat(
                        p.MissingCurrentFilers.Select(id => new HoldingsFilingPresence
                        {
                            ReportDate = p.ReportDate,
                            InstitutionalHolderId = id,
                        })
                    )
            )
            .Distinct()
            .ToList();
        var filingDates = pending
            .Where(p =>
                p.ConsecutiveQuarters
                && (p.MissingPreviousFilers.Count > 0 || p.MissingCurrentFilers.Count > 0)
            )
            .SelectMany(p => new[] { p.PreviousReportDate, p.ReportDate })
            .Distinct()
            .ToArray();
        // One index-only read of the quarters' 13F rollups confirms almost every filer that
        // actually reported (avoiding hundreds of probes into the positions table) and lets
        // live-succession filtering run in memory instead of per-pair anti-joins.
        var filers =
            filingDates.Length == 0
                ? new Dictionary<DateOnly, QuarterFilers>()
                : await (readFilers ?? new QuarterFilersReader(repository).Read)(
                    filingDates,
                    cancellationToken
                );
        bool HasFiledEvidence(HoldingsFilingPresence presence) =>
            filers.TryGetValue(presence.ReportDate, out var quarter)
            && quarter.HasFiledEvidence(presence.InstitutionalHolderId);
        var remaining = requested.Where(p => !HasFiledEvidence(p)).ToList();
        var query = EvidenceQuery(repository, remaining);
        var observed = query == null ? [] : await query.ToListAsync(cancellationToken);
        var byDate = requested
            .Where(HasFiledEvidence)
            .Concat(observed)
            .ToLookup(p => p.ReportDate, p => p.InstitutionalHolderId);
        var resolved = pending
            .Select(p =>
                p with
                {
                    MissingPreviousFilers = p
                        .MissingPreviousFilers.Except(byDate[p.PreviousReportDate])
                        .ToHashSet(),
                    MissingCurrentFilers = p
                        .MissingCurrentFilers.Except(byDate[p.ReportDate])
                        .ToHashSet(),
                }
            )
            .ToList();
        var successions = await Successions(repository, resolved, filers, cancellationToken);
        var confidential = await ConfidentialFilers(repository, resolved, cancellationToken);
        return resolved.ToDictionary(
            p => p.ReportDate,
            p =>
                WithSuccessions(p, successions[p.ReportDate]) with
                {
                    ConfidentialFilers = p
                        .MissingPreviousFilers.Intersect(confidential[p.PreviousReportDate])
                        .Concat(p.MissingCurrentFilers.Intersect(confidential[p.ReportDate]))
                        .ToHashSet(),
                }
        );
    }

    // Which of the filers still missing a side reported that quarter with its whole book withheld.
    private static async Task<ILookup<DateOnly, Guid>> ConfidentialFilers(
        InstitutionalHoldingRepository repository,
        IReadOnlyList<HoldingsComparisonStatus> resolved,
        CancellationToken cancellationToken
    )
    {
        var missing = resolved
            .Where(p => p.ConsecutiveQuarters)
            .SelectMany(p =>
                p.MissingPreviousFilers.Select(id => (Date: p.PreviousReportDate, Holder: id))
                    .Concat(p.MissingCurrentFilers.Select(id => (Date: p.ReportDate, Holder: id)))
            )
            .ToHashSet();
        if (missing.Count == 0)
            return missing.ToLookup(entry => entry.Date, entry => entry.Holder);
        var withheld = await repository
            .GetWithheldBooks(
                missing.Select(entry => entry.Date).Distinct().ToArray(),
                missing.Select(entry => entry.Holder).Distinct().ToArray()
            )
            .ToListAsync(cancellationToken);
        return withheld
            .Where(book => missing.Contains((book.ReportDate, book.HolderId)))
            .ToLookup(book => book.ReportDate, book => book.HolderId);
    }

    // The succession groups whose successors first filed in a compared quarter that still
    // misses a filer; only such a quarter can hold a CIK change. Predecessors that have since
    // filed a 13F for the successor's first quarter are dropped against the quarters' rollups.
    private static async Task<ILookup<DateOnly, HoldingsSuccessionGroup>> Successions(
        InstitutionalHoldingRepository repository,
        IReadOnlyList<HoldingsComparisonStatus> resolved,
        IReadOnlyDictionary<DateOnly, QuarterFilers> filers,
        CancellationToken cancellationToken
    )
    {
        var quarters = resolved
            .Where(p =>
                p.ConsecutiveQuarters
                && (p.MissingPreviousFilers.Count > 0 || p.MissingCurrentFilers.Count > 0)
            )
            .Select(p => p.ReportDate)
            .Distinct()
            .ToArray();
        if (quarters.Length == 0)
            return Array.Empty<HoldingsSuccessionGroup>().ToLookup(group => group.ReportDate);
        var pairs = (
            await repository
                .GetRawSuccessionsFirstReportedOn(quarters)
                .Select(succession => new HoldingsSuccessionPair
                {
                    PredecessorHolderId = succession.PredecessorHolderId,
                    PredecessorName = succession.PredecessorHolder.Name,
                    SuccessorHolderId = succession.SuccessorHolderId,
                    SuccessorName = succession.SuccessorHolder.Name,
                    SuccessorFirstReportDate = succession.SuccessorFirstReportDate,
                    PredecessorGroupValue = succession.PredecessorGroupValue,
                    SuccessorGroupValue = succession.SuccessorGroupValue,
                })
                .ToListAsync(cancellationToken)
        ).Where(pair => !filers[pair.SuccessorFirstReportDate].HasFiled(pair.PredecessorHolderId)).ToList();
        return HoldingsSuccessionGroups.Build(pairs).ToLookup(group => group.ReportDate);
    }

    // A comparable group filed on both sides: its predecessors' last 13F is the previous quarter
    // and its successors' first is this one, so none of them is missing from the comparison.
    private static HoldingsComparisonStatus WithSuccessions(
        HoldingsComparisonStatus status,
        IEnumerable<HoldingsSuccessionGroup> groups
    )
    {
        var relevant = groups
            .Where(group =>
                group.Predecessors.Keys.Any(status.MissingCurrentFilers.Contains)
                || group.Successors.Keys.Any(status.MissingPreviousFilers.Contains)
            )
            .ToList();
        if (relevant.Count == 0)
            return status;
        var comparable = relevant.Where(group => group.Comparable).ToList();
        return status with
        {
            MissingPreviousFilers = status
                .MissingPreviousFilers.Except(comparable.SelectMany(group => group.Successors.Keys))
                .ToHashSet(),
            MissingCurrentFilers = status
                .MissingCurrentFilers.Except(
                    comparable.SelectMany(group => group.Predecessors.Keys)
                )
                .ToHashSet(),
            Successions = relevant,
        };
    }

    internal static IQueryable<HoldingsFilingPresence> EvidenceQuery(
        InstitutionalHoldingRepository repository,
        IReadOnlyList<HoldingsFilingPresence> requested
    )
    {
        IQueryable<HoldingsFilingPresence> query = null;
        foreach (var group in requested.GroupBy(p => p.ReportDate))
        {
            var date = group.Key;
            var holders = group.Select(p => p.InstitutionalHolderId).Distinct().ToArray();
            // A source-verified zero-holdings restatement is a filed 13F too, as the combined view
            // counts it, so its holder exited rather than went unobserved.
            var branch = repository
                .GetFiledHolderIdsAmong(date, holders)
                .Select(id => new HoldingsFilingPresence
                {
                    ReportDate = date,
                    InstitutionalHolderId = id,
                });
            query = query == null ? branch : query.Concat(branch);
        }
        return query;
    }
}
