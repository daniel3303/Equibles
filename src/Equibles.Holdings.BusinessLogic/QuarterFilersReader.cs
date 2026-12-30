using System.Globalization;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Reads which filers have a 13F in a quarter. The answer is the same for every stock, so each quarter is read once
/// and shared for as long as the change log vouches that no 13F has been written since; where it cannot vouch, every
/// call reads the filings.
/// </summary>
[Service]
public class QuarterFilersReader(
    InstitutionalHoldingRepository holdingRepository,
    HolderListChangeRepository changeRepository = null,
    IMemoryCache memoryCache = null
)
{
    public async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> Read(
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken = default
    )
    {
        var dates = reportDates.Distinct().ToArray();
        if (dates.Length == 0)
            return new Dictionary<DateOnly, QuarterFilers>();
        var revisions = await ReadRevisions(dates, cancellationToken);
        var filers = Shared(dates, revisions);
        var read = await ReadMissing(dates, filers, cancellationToken);
        // A 13F that commits between the two statements can be in the rows but not in the revision. Under that revision
        // a reader of the older positions would find the filing without them and call the position sold.
        if (read.Count > 0 && revisions != null)
        {
            var after = await ReadRevisions(read.Keys.ToArray(), cancellationToken);
            if (after != null)
            {
                foreach (var (date, quarter) in read)
                {
                    if (
                        revisions.TryGetValue(date, out var beforeRevision)
                        && after.TryGetValue(date, out var afterRevision)
                        && beforeRevision == afterRevision
                    )
                        ChangeGatedMemo.Set(memoryCache, Key(date), beforeRevision, quarter);
                }
            }
        }
        return filers;
    }

    /// <summary>
    /// The same read inside a snapshot, with the digests its owner has already read in it.
    /// </summary>
    internal async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> ReadInSnapshot(
        IReadOnlyDictionary<string, long> digests,
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        var dates = reportDates.Distinct().ToArray();
        if (dates.Length == 0)
            return new Dictionary<DateOnly, QuarterFilers>();
        var revisions = Revisions(digests, dates);
        var filers = Shared(dates, revisions);
        var read = await ReadMissing(dates, filers, cancellationToken);
        if (revisions != null)
            Share(read, revisions);
        return filers;
    }

    private async Task<Dictionary<DateOnly, string>> ReadRevisions(
        DateOnly[] dates,
        CancellationToken cancellationToken
    )
    {
        if (changeRepository == null || memoryCache == null || KeepNothingRead.Active)
            return null;
        var keys = new string[dates.Length + 2];
        keys[0] = HolderListChangeKeys.Filings;
        keys[1] = HolderListChangeKeys.FilingsTruncated;
        for (var i = 0; i < dates.Length; i++)
            keys[i + 2] = HolderListChangeKeys.QuarterFilings(dates[i]);
        return Revisions(await changeRepository.GetDigests(keys, cancellationToken), dates);
    }

    // Prefer per-quarter keys gated by the distinct QuarterFilersChange_ trigger generation so
    // writes to a newer quarter keep older quarters cached; fall back to the legacy global
    // institutional_filings key whenever those triggers are absent, disabled or not in digests.
    private Dictionary<DateOnly, string> Revisions(
        IReadOnlyDictionary<string, long> digests,
        DateOnly[] dates
    )
    {
        if (digests == null || memoryCache == null || KeepNothingRead.Active)
            return null;
        var positionTriggers = ChangeGatedMemo.TriggerGeneration(digests);
        if (positionTriggers == null)
            return null;
        var quarterTriggers = ChangeGatedMemo.TriggerGeneration(
            digests,
            HolderListChangeKeys.QuarterFilersTriggerGeneration
        );
        var revisions = new Dictionary<DateOnly, string>(dates.Length);
        foreach (var date in dates)
        {
            var revision = RevisionFor(digests, positionTriggers, quarterTriggers, date);
            if (revision != null)
                revisions[date] = revision;
        }
        return revisions.Count == 0 ? null : revisions;
    }

    private static string RevisionFor(
        IReadOnlyDictionary<string, long> digests,
        string positionTriggers,
        string quarterTriggers,
        DateOnly date
    )
    {
        if (quarterTriggers != null)
        {
            var perQuarter = ChangeGatedMemo.Digest(
                digests,
                HolderListChangeKeys.QuarterFilings(date),
                HolderListChangeKeys.FilingsTruncated
            );
            if (perQuarter != null)
                return positionTriggers + "/" + quarterTriggers + "/" + perQuarter;
        }

        var globalFilings = ChangeGatedMemo.Digest(digests, HolderListChangeKeys.Filings);
        return globalFilings == null ? null : positionTriggers + "/" + globalFilings;
    }

    private Dictionary<DateOnly, QuarterFilers> Shared(
        DateOnly[] reportDates,
        Dictionary<DateOnly, string> revisions
    )
    {
        var filers = new Dictionary<DateOnly, QuarterFilers>();
        if (revisions == null)
            return filers;
        foreach (var date in reportDates)
        {
            if (
                revisions.TryGetValue(date, out var revision)
                && ChangeGatedMemo.TryGet(
                    memoryCache,
                    Key(date),
                    revision,
                    out QuarterFilers shared
                )
            )
                filers[date] = shared;
        }
        return filers;
    }

    // Reads the quarters not in filers yet, adds them to it and returns them.
    private async Task<Dictionary<DateOnly, QuarterFilers>> ReadMissing(
        DateOnly[] reportDates,
        Dictionary<DateOnly, QuarterFilers> filers,
        CancellationToken cancellationToken
    )
    {
        var missing = reportDates.Where(date => !filers.ContainsKey(date)).ToArray();
        if (missing.Length == 0)
            return [];
        var evidence = (
            await holdingRepository.Get13FFilingEvidence(missing).ToListAsync(cancellationToken)
        ).ToLookup(row => row.ReportDate);
        var read = missing.ToDictionary(date => date, date => new QuarterFilers(evidence[date]));
        foreach (var (date, quarter) in read)
            filers[date] = quarter;
        return read;
    }

    // Every quarter is shared under its own key; memory stays bounded by the stored 13F quarter dates and
    // ChangeGatedMemo's expiry.
    private void Share(
        Dictionary<DateOnly, QuarterFilers> read,
        Dictionary<DateOnly, string> revisions
    )
    {
        foreach (var (date, quarter) in read)
        {
            if (revisions.TryGetValue(date, out var revision))
                ChangeGatedMemo.Set(memoryCache, Key(date), revision, quarter);
        }
    }

    private static string Key(DateOnly date) =>
        "holdings:quarter-filers:" + date.ToString("O", CultureInfo.InvariantCulture);
}
