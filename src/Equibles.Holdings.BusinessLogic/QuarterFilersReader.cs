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
/// Reads which filers have a 13F in a quarter. The answer is the same for every stock, so a quarter is read once and
/// shared for as long as the change log vouches that no 13F has been written since; where it cannot vouch, every call
/// reads the filings.
/// </summary>
[Service]
public class QuarterFilersReader(
    InstitutionalHoldingRepository holdingRepository,
    HolderListChangeRepository changeRepository = null,
    IMemoryCache memoryCache = null,
    TimeProvider timeProvider = null
)
{
    /// <summary>
    /// How far back a quarter is shared, which bounds the memory: the longest holder mix with the quarter it compares
    /// first. Only a long ownership history asks for older ones, and it reads them each time.
    /// </summary>
    internal const int SharedQuarters = HolderMixReader.MaxPeriods + 4;

    public async Task<IReadOnlyDictionary<DateOnly, QuarterFilers>> Read(
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken = default
    )
    {
        var revision = await ReadRevision(cancellationToken);
        var filers = Shared(reportDates, revision);
        var read = await ReadMissing(reportDates, filers, cancellationToken);
        // A 13F that commits between the two statements can be in the rows but not in the revision. Under that revision
        // a reader of the older positions would find the filing without them and call the position sold.
        if (read.Count > 0 && revision != null && revision == await ReadRevision(cancellationToken))
            Share(read, revision);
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
        var revision = Revision(digests);
        var filers = Shared(reportDates, revision);
        var read = await ReadMissing(reportDates, filers, cancellationToken);
        if (revision != null)
            Share(read, revision);
        return filers;
    }

    private async Task<string> ReadRevision(CancellationToken cancellationToken) =>
        changeRepository == null || memoryCache == null || KeepNothingRead.Active
            ? null
            : Revision(
                await changeRepository.GetDigests([HolderListChangeKeys.Filings], cancellationToken)
            );

    private string Revision(IReadOnlyDictionary<string, long> digests)
    {
        if (memoryCache == null || KeepNothingRead.Active)
            return null;
        var filings = ChangeGatedMemo.Digest(digests, HolderListChangeKeys.Filings);
        var triggers = ChangeGatedMemo.TriggerGeneration(digests);
        return filings == null || triggers == null ? null : triggers + "/" + filings;
    }

    private Dictionary<DateOnly, QuarterFilers> Shared(
        IReadOnlyCollection<DateOnly> reportDates,
        string revision
    )
    {
        var filers = new Dictionary<DateOnly, QuarterFilers>();
        foreach (var date in reportDates)
        {
            if (ChangeGatedMemo.TryGet(memoryCache, Key(date), revision, out QuarterFilers shared))
                filers[date] = shared;
        }
        return filers;
    }

    // Reads the quarters not in filers yet, adds them to it and returns them.
    private async Task<Dictionary<DateOnly, QuarterFilers>> ReadMissing(
        IReadOnlyCollection<DateOnly> reportDates,
        Dictionary<DateOnly, QuarterFilers> filers,
        CancellationToken cancellationToken
    )
    {
        var missing = reportDates.Where(date => !filers.ContainsKey(date)).Distinct().ToArray();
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

    private void Share(Dictionary<DateOnly, QuarterFilers> read, string revision)
    {
        var today = DateOnly.FromDateTime(
            (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime
        );
        var oldest = today.AddMonths(-3 * SharedQuarters);
        foreach (var (date, quarter) in read.Where(entry => entry.Key >= oldest))
            ChangeGatedMemo.Set(memoryCache, Key(date), revision, quarter);
    }

    private static string Key(DateOnly date) =>
        "holdings:quarter-filers:" + date.ToString("O", CultureInfo.InvariantCulture);
}
