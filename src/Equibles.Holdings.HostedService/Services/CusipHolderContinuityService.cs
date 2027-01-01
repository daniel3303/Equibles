using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Compares the holders of each candidate number with those of the numbers after it, once the
/// archives were read for both and hold the reports of every quarter-end compared. It reads stored
/// filings only.
/// </summary>
[Service]
public class CusipHolderContinuityService(
    CusipArchiveEvidenceService archives,
    CusipHandoverCandidateRepository candidates,
    CusipHolderContinuityRepository continuities,
    CusipArchiveReadRepository reads,
    CusipArchiveFilingRepository filings,
    ILogger<CusipHolderContinuityService> logger,
    TimeProvider timeProvider = null
)
{
    public async Task Refresh(DateTime oldestArchive, CancellationToken cancellationToken)
    {
        if (await archives.NewestArchive(oldestArchive, cancellationToken) is not { } imported)
            return;
        var open = await candidates
            .GetAll()
            .AsNoTracking()
            .Where(row => row.ClosedOn == null && !row.IsNotCommon)
            .OrderBy(row => row.Id)
            .ToListAsync(cancellationToken);
        var whole = open.Select(row => row.Cusip).ToHashSet(StringComparer.Ordinal);
        var readThrough = await reads
            .GetAll()
            .AsNoTracking()
            .ToDictionaryAsync(
                row => (row.Cusip, row.ReportDate),
                row => row.ReadThrough,
                cancellationToken
            );
        // A queued replay empties the import's ledger and fills it again oldest first, so the newest
        // archive read here can be later than any it names.
        var newest = readThrough.Values.Append(imported).Max();

        var known = (
            await continuities.GetAll().AsNoTracking().ToListAsync(cancellationToken)
        ).ToLookup(row => row.CandidateId);

        // The day both numbers of a pair were read through; null while either misses a quarter. An
        // unread quarter-end looks like one at which nobody held the number, so none is left out.
        DateOnly? BothReadThrough(
            string cusip,
            string compared,
            IReadOnlyCollection<DateOnly> quarters
        )
        {
            var needed = whole.Contains(compared)
                ? [(compared, null)]
                : quarters.Select<DateOnly, (string, DateOnly?)>(quarter => (compared, quarter));
            DateOnly? through = null;
            foreach (var key in needed.Append((cusip, null)))
            {
                if (!readThrough.TryGetValue(key, out var day))
                    return null;
                through = through == null || day < through ? day : through;
            }
            return through;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var (computed, waiting) = (0, 0);
        foreach (var candidate in open)
        {
            var quarters = UnrecordedCusipRule.ComparedQuarters(
                candidate.QuarterBefore,
                candidate.LastSettledOn,
                candidate.QuarterAfter
            );
            var stored = known[candidate.Id].ToDictionary(row => row.ComparedCusip);
            var isReported = HolderContinuity.IsReported(quarters, newest);
            continuities.Delete(
                stored.Values.Where(row =>
                    !isReported || !candidate.ComparedCusips.Contains(row.ComparedCusip)
                )
            );
            var due = new List<(string Cusip, DateOnly Through)>();
            foreach (var compared in candidate.ComparedCusips)
            {
                var through = BothReadThrough(candidate.Cusip, compared, quarters);
                if (!HolderContinuity.IsReported(quarters, through))
                {
                    waiting++;
                    continue;
                }
                var row = stored.GetValueOrDefault(compared);
                if (row == null ? through >= newest : IsOutdated(row, candidate, quarters, through))
                    due.Add((compared, through.Value));
                else if (row == null)
                    waiting++;
            }
            if (due.Count > 0)
            {
                var held = await LoadHeld(
                    [candidate.Cusip, .. due.Select(pair => pair.Cusip)],
                    cancellationToken
                );
                foreach (var (compared, through) in due)
                {
                    if (stored.TryGetValue(compared, out var row))
                        continuities.Update(row);
                    else
                        row = continuities.Add(
                            new CusipHolderContinuity
                            {
                                CandidateId = candidate.Id,
                                ComparedCusip = compared,
                            }
                        );
                    row.QuarterBefore = candidate.QuarterBefore;
                    row.QuarterAfter = candidate.QuarterAfter;
                    row.ComparedFrom = quarters[0];
                    row.ArchivesReadThrough = through;
                    row.ComputedAt = now;
                    Describe(
                        row,
                        HolderContinuity.Compare(
                            held(candidate.Cusip),
                            held(compared),
                            candidate.QuarterBefore,
                            candidate.QuarterAfter,
                            quarters
                        )
                    );
                }
                computed += due.Count;
            }
            await continuities.SaveChanges();
            continuities.ClearChangeTracker();
        }

        logger.LogInformation(
            "CUSIP holder continuity: {Computed} pairs computed, {Waiting} wait for the archives",
            computed,
            waiting
        );
    }

    // A pair of other quarter-ends, or read further since. It stays as it is while its reads are not
    // whole again.
    private static bool IsOutdated(
        CusipHolderContinuity row,
        CusipHandoverCandidate candidate,
        IReadOnlyList<DateOnly> quarters,
        DateOnly? through
    ) =>
        through > row.ArchivesReadThrough
        || (
            through == row.ArchivesReadThrough
            && (
                row.RuleVersion != HolderContinuity.Version
                || row.QuarterBefore != candidate.QuarterBefore
                || row.QuarterAfter != candidate.QuarterAfter
                || row.ComparedFrom != quarters[0]
            )
        );

    // Original filings alone: an amendment can restate part of a book. A filer that files twice for a
    // quarter holds the sum.
    private async Task<
        Func<string, IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<string, long>>>
    > LoadHeld(IReadOnlyCollection<string> cusips, CancellationToken cancellationToken)
    {
        var rows = await filings
            .GetAll()
            .Where(row =>
                cusips.Contains(row.Cusip)
                && !row.IsAmendment
                && row.PositionsRead
                && row.Shares > 0
            )
            .GroupBy(row => new
            {
                row.Cusip,
                row.ReportDate,
                row.FilerCik,
            })
            .Select(group => new { group.Key, Shares = group.Sum(row => row.Shares.Value) })
            .ToListAsync(cancellationToken);
        var held = rows.ToLookup(row => row.Key.Cusip, StringComparer.Ordinal);
        return cusip =>
            held[cusip]
                .GroupBy(row => row.Key.ReportDate)
                .ToDictionary(
                    quarter => quarter.Key,
                    quarter =>
                        (IReadOnlyDictionary<string, long>)
                            quarter.ToDictionary(
                                row => row.Key.FilerCik,
                                row => row.Shares,
                                StringComparer.Ordinal
                            )
                );
    }

    private static void Describe(CusipHolderContinuity row, HolderContinuity continuity)
    {
        var (nominal, moved) = (continuity.Nominal, continuity.Moved);
        row.Before = nominal.Before;
        row.After = nominal.After;
        row.Common = nominal.Common;
        row.SameCount = nominal.SameCount;
        row.AtRatio = nominal.AtRatio;
        row.Ratio = nominal.Ratio;
        row.Contradicted = nominal.Contradicted;
        row.Shown = nominal.Shown;
        row.ShownForSuccession = nominal.ShownForSuccession;
        row.CancelledShare = nominal.CancelledShare;
        row.MovedOn = continuity.MovedOn;
        row.MovedBefore = moved?.Before;
        row.MovedAfter = moved?.After;
        row.MovedCommon = moved?.Common;
        row.MovedSameCount = moved?.SameCount;
        row.MovedAtRatio = moved?.AtRatio;
        row.MovedRatio = moved?.Ratio;
        row.MovedContradicted = moved?.Contradicted;
        row.MovedShown = moved?.Shown;
        row.MovedShownForSuccession = moved?.ShownForSuccession;
        row.MovedCancelledShare = moved?.CancelledShare;
        row.ReadsMoved = continuity.ReadsMoved;
        row.MostFilersBefore = continuity.MostFilersBefore;
        row.QuartersInUseBefore = continuity.QuartersInUseBefore;
        row.AreHeldTogether = continuity.AreHeldTogether;
        row.MostFilersAtEnd = continuity.MostFilersAtEnd;
        row.IsUsedLate = continuity.IsUsedLate;
        row.LateFilers = continuity.LateFilers;
        row.LateQuarters = continuity.LateQuarters;
        row.OldQuarters = continuity.OldQuarters;
        row.RuleVersion = HolderContinuity.Version;
    }
}
