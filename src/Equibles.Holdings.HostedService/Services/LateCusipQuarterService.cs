using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using IsolationLevel = System.Data.IsolationLevel;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Keeps the list of replaced numbers to watch (<see cref="LateCusipSeries"/>), judges the positions
/// filers still report under each after its change (<see cref="LateCusipRule"/>) and stores the
/// figures. It writes these two tables only; no holding, resolution or gate reads them.
/// </summary>
[Service]
public class LateCusipQuarterService(
    LateCusipSeriesReader reader,
    LateCusipSeriesRepository series,
    CusipHandoverCandidateRepository candidates,
    LateCusipQuarterRepository quarters,
    CusipArchiveReadRepository reads,
    CusipArchiveFilingRepository filings,
    EquityIssuerRepository issuers,
    StockSplitRepository splits,
    LateCusipPassMemory memory,
    ILogger<LateCusipQuarterService> logger,
    TimeProvider timeProvider = null
)
{
    // A widely held number has thousands of filings over the quarter-ends stored.
    private const int IssuersPerChunk = 20;

    /// <summary>
    /// Judges every watched number when the archives were read further, a number, its chain or a split
    /// changed since the last time, and once a day; otherwise does nothing.
    /// </summary>
    public async Task Refresh(CancellationToken cancellationToken)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var readThrough = await reads
            .GetAll()
            .AsNoTracking()
            .ToDictionaryAsync(
                row => (row.Cusip, row.ReportDate),
                row => row.ReadThrough,
                cancellationToken
            );
        DateOnly? newest = readThrough.Count == 0 ? null : readThrough.Values.Max();
        var watched = await reader.Load(only: null, cancellationToken);
        var splitEvents = await LoadSplitEvents(
            watched.Select(issuer => issuer.Id).ToHashSet(),
            cancellationToken
        );
        if (!memory.IsDue(now, readThrough.Count, newest, Digest(watched, splitEvents)))
            return;

        var targets = await reader.FindTargets(watched, cancellationToken);
        var pass = new Pass(
            now.UtcDateTime,
            readThrough,
            splitEvents,
            targets.ToLookup(target => target.IssuerId)
        );
        foreach (var chunk in watched.Chunk(IssuersPerChunk))
            await Judge(chunk, pass, cancellationToken);
        // A closed candidate keeps its rows; one that is offered and no longer covered loses them.
        pass.Deleted += await quarters
            .GetAll()
            .Where(row =>
                !row.Series.IsActive
                && candidates
                    .GetAll()
                    .Any(candidate =>
                        candidate.ClosedOn == null
                        && candidate.EquityIssuerId == row.Series.EquityIssuerId
                        && candidate.Cusip == row.Series.Cusip
                    )
            )
            .ExecuteDeleteAsync(cancellationToken);
        // What another writer changed meanwhile is judged in the next pass, not a day later.
        if (pass.Skipped == 0)
            memory.Record(now, readThrough.Count, newest, Digest(watched, splitEvents));

        int Count(LateCusipChainStatus status) => targets.Count(target => target.Status == status);
        logger.LogInformation(
            "Late CUSIP positions: {Numbers} numbers watched, {Converted} of them aliases; "
                + "{Complete} with a complete chain, {Gap} with a gap, {Disputed} disputed, {Unproven} unproven, "
                + "{Unjudged} aliases without a proof left out; "
                + "{Stopped} stop at a quarter-end not read whole, "
                + "{Quarters} quarter-ends, {Tested} tested, {Breached} breached, {Held} held, "
                + "{Differ} where the readings differ, {Written} rows written, {Deleted} deleted, "
                + "{Changed} numbers changed, {Skipped} issuers left for the next pass",
            targets.Count,
            targets.Count(target => target.IsConverted),
            Count(LateCusipChainStatus.Complete),
            Count(LateCusipChainStatus.Gap),
            Count(LateCusipChainStatus.Disputed),
            Count(LateCusipChainStatus.Unproven),
            await reader.CountUnjudgedAliases(cancellationToken),
            pass.Stopped,
            pass.Quarters,
            pass.Tested,
            pass.Breached,
            pass.Held,
            pass.Differ,
            pass.Written,
            pass.Deleted,
            pass.Changed,
            pass.Skipped
        );
    }

    /// <summary>The split events of an issuer's main line, one for each event, from its stored rows.</summary>
    /// <param name="rows">Every split row of the issuer.</param>
    /// <param name="mainLineId">Its main US line; null when it has none.</param>
    public static List<LateCusipSplitEvent> ReadSplitEvents(
        IReadOnlyCollection<StockSplit> rows,
        Guid? mainLineId
    )
    {
        var events = SplitEvents
            .Group(ShareCountSplitScope.ForListing(rows, mainLineId ?? Guid.Empty))
            .Select(group => new LateCusipSplitEvent(
                group[0].EffectiveDate,
                group.All(row =>
                    SplitEvents.IsSameRatio(
                        row.Numerator,
                        row.Denominator,
                        group[0].Numerator,
                        group[0].Denominator
                    )
                )
                    ? SplitEvents.Ratio(group[0])
                    : null,
                group.Any(row => row.ShareCountEvidence == StockSplitShareCountEvidence.Confirmed)
            ));
        // Nobody can say whether the split of a row without a listing is this line's.
        var unattributed = rows.Where(row =>
                row.EquityListingId == null && row.ShareCountEvidence == null
            )
            .Select(row => new LateCusipSplitEvent(row.EffectiveDate, null, false));
        return events.Concat(unattributed).ToList();
    }

    private static string Digest(
        IEnumerable<LateCusipIssuer> watched,
        IReadOnlyDictionary<Guid, List<LateCusipSplitEvent>> splitEvents
    ) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    string.Join(
                        '\n',
                        watched
                            .Where(issuer => issuer.IsWatched)
                            .Select(issuer =>
                                issuer.Describe()
                                + LateCusipSplitEvent.Digest(splitEvents[issuer.Id])
                            )
                    )
                )
            )
        );

    private async Task Judge(
        IReadOnlyCollection<LateCusipIssuer> chunk,
        Pass pass,
        CancellationToken cancellationToken
    )
    {
        var numbers = chunk
            .SelectMany(issuer => pass.Targets[issuer.Id])
            .Where(target => target.Status == LateCusipChainStatus.Complete)
            .ToList();
        var cusips = numbers.Select(target => target.Number.Cusip).Distinct().ToList();
        var reported = (
            await HeldOutright()
                .Where(row => cusips.Contains(row.Cusip))
                .Select(row => new { row.Cusip, row.ReportDate })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Cusip, row => row.ReportDate, StringComparer.Ordinal);

        var today = DateOnly.FromDateTime(pass.Now);
        var sequences = numbers.ToDictionary(
            target => target,
            target =>
                Follow(
                    target.Number,
                    reported[target.Number.Cusip]
                        .Where(quarter => quarter > target.Number.LastSettledOn)
                        .ToHashSet(),
                    pass.ReadThrough,
                    today
                )
        );
        var judged = numbers.Where(target => sequences[target].Ready.Count > 0).ToList();
        var book = await LoadBook(
            judged.Select(target => target.Number.Cusip).ToHashSet(StringComparer.Ordinal),
            judged
                .SelectMany(target => sequences[target].Ready)
                .Where(quarter => quarter.LiveCusip != null)
                .Select(quarter => (quarter.LiveCusip, quarter.ReportDate))
                .ToHashSet(),
            cancellationToken
        );
        var ids = chunk.SelectMany(issuer => issuer.Series).Select(row => row.Id).ToList();
        var stored = (
            await quarters
                .GetAll()
                .AsNoTracking()
                .Where(row => ids.Contains(row.SeriesId))
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.SeriesId);

        foreach (var issuer in chunk)
        {
            var before = issuer.Describe();
            var staged = new Pass(pass.Now, pass.ReadThrough, pass.SplitEvents, pass.Targets);
            foreach (var target in pass.Targets[issuer.Id])
                Stage(issuer, target, sequences.GetValueOrDefault(target), book, stored, staged);
            Retire(issuer, pass.Targets[issuer.Id], staged);
            if (!staged.HasChanges || await Save(issuer, before, cancellationToken))
                pass.Add(staged);
            else
                pass.Skipped++;
            quarters.ClearChangeTracker();
        }
    }

    // The issuer's writers wait while the rows change, and what was judged must still be what is stored:
    // the archive is read before the lock, because imports wait for it too.
    private async Task<bool> Save(
        LateCusipIssuer issuer,
        string before,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await series.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await issuers.LockIssuersForNoKeyUpdate([issuer.Id], cancellationToken);
        var current = await reader.Load(issuer.Id, cancellationToken);
        if (current is not [var same] || same.Describe() != before)
            return false;
        // Another issuer's row for a number that came over goes first; its own turn ends it.
        var converted = issuer
            .Series.Where(row => row.IsActive && row.IsConverted)
            .Select(row => row.Cusip)
            .ToList();
        if (
            await series
                .GetAll()
                .AnyAsync(
                    row =>
                        row.EquityIssuerId != issuer.Id
                        && row.IsActive
                        && row.IsConverted
                        && converted.Contains(row.Cusip),
                    cancellationToken
                )
        )
            return false;
        await series.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private void Stage(
        LateCusipIssuer issuer,
        LateCusipSeriesReader.Target target,
        Sequence sequence,
        LateCusipBook book,
        ILookup<Guid, LateCusipQuarter> stored,
        Pass pass
    )
    {
        var row = issuer.Series.SingleOrDefault(known => known.Cusip == target.Number.Cusip);
        var isNew = row == null;
        if (isNew)
            issuer.Series.Add(
                row = new LateCusipSeries
                {
                    EquityIssuerId = issuer.Id,
                    Cusip = target.Number.Cusip,
                    CreationTime = pass.Now,
                }
            );
        else
            series.Attach(row);
        row.IsActive = true;
        row.IsConverted = target.IsConverted;
        row.Describe(target.Number, target.Status);

        var events = pass.SplitEvents[issuer.Id];
        var known = stored[row.Id].ToDictionary(quarter => quarter.ReportDate);
        var isDecisionChanged = false;
        if (sequence == null)
            // Nothing is ready while nobody knows which number is alive at a quarter-end.
            row.StopsBefore = FirstElapsed(target.Number.LastSettledOn, pass.Now);
        else
        {
            row.StopsBefore = sequence.StopsBefore;
            row.SplitEvidence = LateCusipSplitEvent.Digest(events);
            pass.Stopped += sequence.LateStopsBefore == null ? 0 : 1;
            var through = sequence.Ready.ToDictionary(
                quarter => quarter.ReportDate,
                quarter => quarter.ReadThrough
            );
            var figures =
                sequence.Ready.Count == 0
                    ? []
                    : new LateCusipRule(target.Number, book, events).Judge(
                        sequence.LateStopsBefore
                    );
            foreach (var quarter in figures)
            {
                pass.Count(quarter);
                known.Remove(quarter.ReportDate, out var existing);
                var decision = Decision(existing);
                var (written, isWritten) = Store(
                    row.Id,
                    existing,
                    quarter,
                    through[quarter.ReportDate],
                    pass.Now
                );
                pass.Written += isWritten ? 1 : 0;
                isDecisionChanged |= Decision(written) != decision;
            }
        }
        quarters.Delete(known.Values);
        pass.Deleted += known.Count;
        isDecisionChanged |= known.Count > 0;

        if (isNew)
            series.Add(row);
        else if (series.IsChanged(row) || isDecisionChanged)
            row.DecisionVersion++;
        else
            return;
        pass.Changed++;
    }

    // Its rows stay: they are what was found while the number was watched.
    private void Retire(
        LateCusipIssuer issuer,
        IEnumerable<LateCusipSeriesReader.Target> targets,
        Pass pass
    )
    {
        var wanted = targets
            .Select(target => target.Number.Cusip)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var row in issuer.Series.Where(row => row.IsActive && !wanted.Contains(row.Cusip)))
        {
            series.Attach(row);
            row.IsActive = false;
            row.IsConverted = false;
            row.DecisionVersion++;
            pass.Changed++;
        }
    }

    // What a decision about a position rests on; the other figures only describe it.
    private static (bool IsHeld, bool NearestIsHeld, decimal? LivePrice)? Decision(
        LateCusipQuarter row
    ) => row == null ? null : (row.IsHeld, row.NearestIsHeld, row.LivePrice);

    private static DateOnly? FirstElapsed(DateOnly lastSettledOn, DateTime now)
    {
        var first = LateCusipCandidate.FirstQuarterAfter(lastSettledOn);
        return first < DateOnly.FromDateTime(now) ? first : null;
    }

    // The late quarter-ends whose reports are all read, up to the first that is not. A later one stays out
    // as well: a hold runs over an untested quarter-end, and an unread one could still be a breach.
    private static Sequence Follow(
        LateCusipCandidate number,
        IReadOnlySet<DateOnly> late,
        IReadOnlyDictionary<(string Cusip, DateOnly? ReportDate), DateOnly> readThrough,
        DateOnly today
    )
    {
        DateOnly? Through(string cusip, DateOnly? quarter) =>
            readThrough.TryGetValue((cusip, quarter), out var day) ? day : null;

        var elapsed = new List<DateOnly>();
        for (
            var quarter = LateCusipCandidate.FirstQuarterAfter(number.LastSettledOn);
            quarter < today;
            quarter = UnrecordedCusipRule.QuarterEndAfter(quarter)
        )
            elapsed.Add(quarter);

        DateOnly? stopsBefore = null;
        var ready = new List<ReadyQuarter>();
        foreach (var quarter in elapsed.Union(late).Order())
        {
            var isLate = late.Contains(quarter);
            // Without a late row there is nothing to price, so its live number need not be read.
            var live = isLate ? ChainedCusip.AliveAt(number.Chain, quarter) : null;
            var through = Through(number.Cusip, null);
            if (live != null)
                through = Earlier(through, Later(Through(live, null), Through(live, quarter)));
            if (!(through >= quarter.AddDays(HolderContinuity.DaysToReport)))
            {
                stopsBefore ??= quarter;
                if (isLate)
                    return new Sequence(ready, stopsBefore, quarter);
            }
            else if (isLate)
                ready.Add(new ReadyQuarter(quarter, live, through.Value));
        }
        return new Sequence(ready, stopsBefore, null);
    }

    // Unread when either is.
    private static DateOnly? Earlier(DateOnly? one, DateOnly? other) =>
        one == null || other == null ? null
        : one < other ? one
        : other;

    private static DateOnly? Later(DateOnly? one, DateOnly? other) =>
        one == null || other > one ? other : one;

    // Original filings alone: an amendment can restate part of a book.
    private IQueryable<Data.Models.CusipArchiveFiling> HeldOutright() =>
        filings
            .GetAll()
            .AsNoTracking()
            .Where(row => !row.IsAmendment && row.PositionsRead && row.Shares > 0);

    // The candidate numbers at every quarter-end, and the numbers in use at the late ones alone.
    private async Task<LateCusipBook> LoadBook(
        IReadOnlySet<string> whole,
        IReadOnlySet<(string Cusip, DateOnly ReportDate)> live,
        CancellationToken cancellationToken
    )
    {
        var liveCusips = live.Select(key => key.Cusip).Distinct().ToList();
        var liveQuarters = live.Select(key => key.ReportDate).Distinct().ToList();
        var rows = await HeldOutright()
            .Where(row =>
                whole.Contains(row.Cusip)
                || (liveCusips.Contains(row.Cusip) && liveQuarters.Contains(row.ReportDate))
            )
            .Select(row => new
            {
                row.Cusip,
                row.ReportDate,
                row.FilerCik,
                row.FilingDate,
                Shares = row.Shares.Value,
                row.FiledValue,
            })
            .ToListAsync(cancellationToken);
        return new LateCusipBook(
            rows.Select(row => new LateCusipFiling(
                row.Cusip,
                row.ReportDate,
                row.FilerCik,
                row.Shares,
                row.FiledValue,
                row.FilingDate >= FiledValueScale.WholeDollarEffectiveDate
            ))
        );
    }

    private async Task<Dictionary<Guid, List<LateCusipSplitEvent>>> LoadSplitEvents(
        IReadOnlySet<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var mainLines = await issuers
            .GetAll()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                MainLineId = (Guid?)UsEquityDirectory.MainLine(issuer).Id,
            })
            .ToListAsync(cancellationToken);
        var rows = (
            await splits
                .GetAll()
                .AsNoTracking()
                .Where(row => issuerIds.Contains(row.EquityIssuerId))
                .Select(row => new StockSplit
                {
                    Id = row.Id,
                    EquityIssuerId = row.EquityIssuerId,
                    EquityListingId = row.EquityListingId,
                    EffectiveDate = row.EffectiveDate,
                    Numerator = row.Numerator,
                    Denominator = row.Denominator,
                    ShareCountEvidence = row.ShareCountEvidence,
                })
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.EquityIssuerId);
        return mainLines.ToDictionary(
            issuer => issuer.Id,
            issuer => ReadSplitEvents(rows[issuer.Id].ToList(), issuer.MainLineId)
        );
    }

    // A row whose figures stay keeps the time they were found, and is not written.
    private (LateCusipQuarter Row, bool IsWritten) Store(
        Guid seriesId,
        LateCusipQuarter known,
        LateCusipFigures figures,
        DateOnly readThrough,
        DateTime now
    )
    {
        var row =
            known
            ?? new LateCusipQuarter
            {
                SeriesId = seriesId,
                ReportDate = figures.ReportDate,
                ComputedAt = now,
            };
        if (known != null)
            quarters.Attach(row);
        Describe(row, figures);
        row.ArchivesReadThrough = readThrough;
        row.RuleVersion = LateCusipRule.Version;
        if (known == null)
            quarters.Add(row);
        else if (quarters.IsChanged(row))
            row.ComputedAt = now;
        else
            return (row, false);
        return (row, true);
    }

    private static void Describe(LateCusipQuarter row, LateCusipFigures figures)
    {
        var (main, nearest) = (figures.Main, figures.Nearest);
        row.LiveCusip = figures.LiveCusip;
        row.IsFirstQuarter = figures.IsFirstQuarter;
        row.LateFilers = figures.LateFilers;
        row.LiveFilers = figures.LiveFilers;
        row.LivePriceFilers = figures.LivePriceFilers;
        row.FilersWithBoth = figures.FilersWithBoth;
        row.LivePrice = Rounded(figures.LivePrice);
        row.UntestedReason = figures.UntestedReason;
        row.PricedRows = main.PricedRows;
        row.StaleRows = main.StaleRows;
        row.FitRows = main.FitRows;
        row.GroupSize = main.GroupSize;
        row.GroupPrice = Rounded(main.GroupPrice);
        row.IsTested = main.IsTested;
        row.IsBreached = main.IsBreached;
        row.IsClean = main.IsClean;
        row.IsHeld = main.IsHeld;
        row.SplitFactor = Rounded(figures.SplitFactor);
        row.UnitsConverted = figures.UnitsConverted;
        row.UnitsUnclear = figures.UnitsUnclear;
        row.NearestPricedRows = nearest.PricedRows;
        row.NearestStaleRows = nearest.StaleRows;
        row.NearestFitRows = nearest.FitRows;
        row.NearestGroupSize = nearest.GroupSize;
        row.NearestGroupPrice = Rounded(nearest.GroupPrice);
        row.NearestIsTested = nearest.IsTested;
        row.NearestIsBreached = nearest.IsBreached;
        row.NearestIsClean = nearest.IsClean;
        row.NearestIsHeld = nearest.IsHeld;
        row.ReadingsDiffer = figures.ReadingsDiffer;
    }

    // As the column keeps it, or every pass would find another value than the stored one.
    private static decimal? Rounded(decimal? value) =>
        value is { } exact
            ? Math.Round(exact, LateCusipQuarter.Decimals, MidpointRounding.AwayFromZero)
            : null;

    /// <param name="ReadThrough">The earlier of the last days its own number and the live one were read through.</param>
    private sealed record ReadyQuarter(DateOnly ReportDate, string LiveCusip, DateOnly ReadThrough);

    /// <param name="StopsBefore">The first elapsed quarter-end that is not ready, with a late row or without.</param>
    /// <param name="LateStopsBefore">The first with a late row that is not, where the judgement stops.</param>
    private sealed record Sequence(
        IReadOnlyList<ReadyQuarter> Ready,
        DateOnly? StopsBefore,
        DateOnly? LateStopsBefore
    );

    private sealed class Pass(
        DateTime now,
        IReadOnlyDictionary<(string Cusip, DateOnly? ReportDate), DateOnly> readThrough,
        IReadOnlyDictionary<Guid, List<LateCusipSplitEvent>> splitEvents,
        ILookup<Guid, LateCusipSeriesReader.Target> targets
    )
    {
        public DateTime Now { get; } = now;
        public IReadOnlyDictionary<
            (string Cusip, DateOnly? ReportDate),
            DateOnly
        > ReadThrough { get; } = readThrough;
        public IReadOnlyDictionary<Guid, List<LateCusipSplitEvent>> SplitEvents { get; } =
            splitEvents;
        public ILookup<Guid, LateCusipSeriesReader.Target> Targets { get; } = targets;

        public int Stopped { get; set; }
        public int Quarters { get; private set; }
        public int Tested { get; private set; }
        public int Breached { get; private set; }
        public int Held { get; private set; }
        public int Differ { get; private set; }
        public int Written { get; set; }
        public int Deleted { get; set; }
        public int Changed { get; set; }
        public int Skipped { get; set; }

        public bool HasChanges => Written + Deleted + Changed > 0;

        public void Count(LateCusipFigures figures)
        {
            Quarters++;
            Tested += figures.Main.IsTested ? 1 : 0;
            Breached += figures.Main.IsBreached ? 1 : 0;
            Held += figures.Main.IsHeld ? 1 : 0;
            Differ += figures.ReadingsDiffer ? 1 : 0;
        }

        public void Add(Pass other)
        {
            Stopped += other.Stopped;
            Quarters += other.Quarters;
            Tested += other.Tested;
            Breached += other.Breached;
            Held += other.Held;
            Differ += other.Differ;
            Written += other.Written;
            Deleted += other.Deleted;
            Changed += other.Changed;
        }
    }
}
