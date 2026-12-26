using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Judges the positions filers still report under a candidate number after its change
/// (<see cref="LateCusipRule"/>) and stores the figures. It reads stored filings and splits and writes
/// its own table only; no holding, resolution or gate reads it.
/// </summary>
[Service]
public class LateCusipQuarterService(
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
    private const int CandidatesPerChunk = 20;

    /// <summary>
    /// Judges every covered candidate when the archives were read further since the last time, and once
    /// a day; otherwise does nothing.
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
        if (!memory.IsDue(now, readThrough.Count, newest))
            return;

        var covered = (
            await candidates
                .GetAll()
                .AsNoTracking()
                // An older writer can downgrade the candidate without clearing its stored chain.
                .Where(row =>
                    row.ClosedOn == null
                    && !row.IsNotCommon
                    && row.NextCusip != null
                    && row.RuleVersion == UnrecordedCusipRule.Version
                )
                .OrderBy(row => row.Id)
                .Select(row => new
                {
                    row.Id,
                    row.EquityIssuerId,
                    row.Cusip,
                    row.LastSettledOn,
                    row.QuarterBefore,
                    row.QuarterAfter,
                    row.ChainCusips,
                    row.ChainStartsOn,
                })
                .ToListAsync(cancellationToken)
        )
            .Select(row => new Covered(
                row.Id,
                row.EquityIssuerId,
                new LateCusipCandidate(
                    row.Cusip,
                    row.LastSettledOn,
                    row.QuarterBefore,
                    row.QuarterAfter,
                    ChainedCusip.Read(row.ChainCusips, row.ChainStartsOn)
                )
            ))
            // Without a dated chain the live number at each quarter-end is unknown.
            .Where(row => row.Candidate.Chain.Count > 0)
            .ToList();
        var coveredIds = covered.Select(row => row.Id).ToList();
        var tally = new Tally
        {
            Deleted = await quarters
                .GetAll()
                .Where(row =>
                    row.Candidate.ClosedOn == null && !coveredIds.Contains(row.CandidateId)
                )
                .ExecuteDeleteAsync(cancellationToken),
        };
        foreach (var chunk in covered.Chunk(CandidatesPerChunk))
            await Judge(chunk, readThrough, now.UtcDateTime, tally, cancellationToken);
        memory.Record(now, readThrough.Count, newest);

        logger.LogInformation(
            "Late CUSIP positions: {Candidates} candidates covered, {Stopped} stop at a quarter-end not read whole, "
                + "{Quarters} quarter-ends, {Tested} tested, {Breached} breached, {Held} held, "
                + "{Differ} where the readings differ, {Written} rows written, {Deleted} deleted",
            covered.Count,
            tally.Stopped,
            tally.Quarters,
            tally.Tested,
            tally.Breached,
            tally.Held,
            tally.Differ,
            tally.Written,
            tally.Deleted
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

    private async Task Judge(
        IReadOnlyCollection<Covered> chunk,
        IReadOnlyDictionary<(string Cusip, DateOnly? ReportDate), DateOnly> readThrough,
        DateTime now,
        Tally tally,
        CancellationToken cancellationToken
    )
    {
        var cusips = chunk.Select(row => row.Candidate.Cusip).Distinct().ToList();
        var reported = (
            await HeldOutright()
                .Where(row => cusips.Contains(row.Cusip))
                .Select(row => new { row.Cusip, row.ReportDate })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Cusip, row => row.ReportDate, StringComparer.Ordinal);

        var sequences = new Dictionary<Guid, Sequence>();
        foreach (var row in chunk)
        {
            var sequence = Follow(
                row.Candidate,
                reported[row.Candidate.Cusip]
                    .Where(quarter => quarter > row.Candidate.LastSettledOn)
                    .Order(),
                readThrough
            );
            sequences[row.Id] = sequence;
            if (sequence.StopsBefore != null)
                tally.Stopped++;
        }
        var judged = chunk.Where(row => sequences[row.Id].Ready.Count > 0).ToList();
        var book = await LoadBook(
            judged.Select(row => row.Candidate.Cusip).ToHashSet(StringComparer.Ordinal),
            judged
                .SelectMany(row => sequences[row.Id].Ready)
                .Where(quarter => quarter.LiveCusip != null)
                .Select(quarter => (quarter.LiveCusip, quarter.ReportDate))
                .ToHashSet(),
            cancellationToken
        );
        var splitEvents = await LoadSplitEvents(
            judged.Select(row => row.IssuerId).ToHashSet(),
            cancellationToken
        );

        var ids = chunk.Select(row => row.Id).ToList();
        var stored = await quarters
            .GetAll()
            .AsNoTracking()
            .Where(row => ids.Contains(row.CandidateId))
            .ToDictionaryAsync(row => (row.CandidateId, row.ReportDate), cancellationToken);
        foreach (var row in judged)
        {
            var sequence = sequences[row.Id];
            var figures = new LateCusipRule(row.Candidate, book, splitEvents[row.IssuerId]).Judge(
                sequence.StopsBefore
            );
            var through = sequence.Ready.ToDictionary(
                quarter => quarter.ReportDate,
                quarter => quarter.ReadThrough
            );
            foreach (var quarter in figures)
            {
                tally.Count(quarter);
                stored.Remove((row.Id, quarter.ReportDate), out var known);
                if (Store(row.Id, known, quarter, through[quarter.ReportDate], now))
                    tally.Written++;
            }
        }
        quarters.Delete(stored.Values);
        tally.Deleted += stored.Count;
        await quarters.SaveChanges();
        quarters.ClearChangeTracker();
    }

    // The late quarter-ends whose reports are all read for both numbers, up to the first that is not. A
    // later one stays out as well: a hold runs over an untested quarter-end, and an unread one could
    // still be a breach.
    private static Sequence Follow(
        LateCusipCandidate candidate,
        IEnumerable<DateOnly> late,
        IReadOnlyDictionary<(string Cusip, DateOnly? ReportDate), DateOnly> readThrough
    )
    {
        DateOnly? Through(string cusip, DateOnly? quarter) =>
            readThrough.TryGetValue((cusip, quarter), out var day) ? day : null;

        var ready = new List<ReadyQuarter>();
        foreach (var quarter in late)
        {
            var live = ChainedCusip.AliveAt(candidate.Chain, quarter);
            var through = Through(candidate.Cusip, null);
            if (live != null)
                through = Earlier(through, Later(Through(live, null), Through(live, quarter)));
            if (!(through >= quarter.AddDays(HolderContinuity.DaysToReport)))
                return new Sequence(ready, quarter);
            ready.Add(new ReadyQuarter(quarter, live, through.Value));
        }
        return new Sequence(ready, null);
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

    // Returns whether anything is written: a row whose figures stay keeps the time they were found.
    private bool Store(
        Guid candidateId,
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
                CandidateId = candidateId,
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
            return false;
        return true;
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

    private sealed record Covered(Guid Id, Guid IssuerId, LateCusipCandidate Candidate);

    /// <param name="ReadThrough">The earlier of the last days its own number and the live one were read through.</param>
    private sealed record ReadyQuarter(DateOnly ReportDate, string LiveCusip, DateOnly ReadThrough);

    private sealed record Sequence(IReadOnlyList<ReadyQuarter> Ready, DateOnly? StopsBefore);

    private sealed class Tally
    {
        public int Stopped { get; set; }
        public int Quarters { get; private set; }
        public int Tested { get; private set; }
        public int Breached { get; private set; }
        public int Held { get; private set; }
        public int Differ { get; private set; }
        public int Written { get; set; }
        public int Deleted { get; set; }

        public void Count(LateCusipFigures figures)
        {
            Quarters++;
            Tested += figures.Main.IsTested ? 1 : 0;
            Breached += figures.Main.IsBreached ? 1 : 0;
            Held += figures.Main.IsHeld ? 1 : 0;
            Differ += figures.ReadingsDiffer ? 1 : 0;
        }
    }
}
