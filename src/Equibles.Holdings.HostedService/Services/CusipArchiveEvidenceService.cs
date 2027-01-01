using System.Data;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Stores the 13F filings of the quarterly archives that name a candidate number or another watched one,
/// and those that name the numbers after it at the quarter-ends around the change and at the later ones
/// that still have the number. It stores evidence only: no position, no rescan request and no recovery row.
/// </summary>
[Service]
public class CusipArchiveEvidenceService(
    CusipHandoverCandidateRepository candidates,
    CusipHandoverVerdictRepository verdicts,
    LateCusipSeriesRepository series,
    CusipArchiveReadRepository reads,
    CusipArchiveFilingRepository filings,
    ProcessedDataSetRepository processed,
    HoldingsDataSetClient dataSets,
    ErrorReporter errorReporter,
    ILogger<CusipArchiveEvidenceService> logger
)
{
    public const int ArchivesPerPass = 8;

    private const int FilingsPerInsert = 5000;
    private const int LongestTitle = 150;

    /// <summary>
    /// Reads the next archives, oldest first. Returns null when there is no candidate yet, else
    /// whether archives are left.
    /// </summary>
    public async Task<bool?> Read(DateTime oldestArchive, CancellationToken cancellationToken)
    {
        var wanted = await LoadWanted(cancellationToken);
        if (wanted.Count == 0)
            return null;
        var archives = await ReadableArchives(oldestArchive, cancellationToken);
        var stored = await LoadReads(cancellationToken);
        var minReportDate = DateOnly.FromDateTime(oldestArchive);

        bool Needs((string Cusip, DateOnly? ReportDate) key, DateOnly end) =>
            // An archive that ends before a quarter does holds no report for it.
            (key.ReportDate == null || end >= key.ReportDate)
            && (!stored.TryGetValue(key, out var read) || read.ReadThrough < end);
        var due = archives.Where(archive => wanted.Any(key => Needs(key, archive.End))).ToList();

        // A number's progress is one day, so after an archive that could not be read only those read past
        // it before go on. One needed for a late quarter-end alone then never holds back a window.
        DateOnly? failed = null;
        bool GoesOn((string Cusip, DateOnly? ReportDate) key) =>
            failed == null || (stored.TryGetValue(key, out var read) && read.ReadThrough >= failed);

        var (tried, done, added) = (0, 0, 0);
        foreach (var archive in due)
        {
            if (tried == ArchivesPerPass)
                break;
            var batch = wanted.Where(key => Needs(key, archive.End) && GoesOn(key)).ToList();
            if (batch.Count == 0)
                continue;
            tried++;
            try
            {
                var named = await ReadArchive(
                    archive.Name,
                    batch,
                    minReportDate,
                    cancellationToken
                );
                added += await Store(named, batch, stored, archive.End, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The rollback leaves the progress tracked, and any later save would store it without
                // the filings.
                reads.ClearChangeTracker();
                logger.LogError(
                    exception,
                    "CUSIP archive evidence: {Archive} could not be read, only the numbers read past it go on",
                    archive.Name
                );
                await errorReporter.Report(
                    ErrorSource.HoldingsScraper,
                    "CusipArchiveEvidenceService.Read",
                    exception,
                    archive.Name
                );
                failed = archive.End;
                stored = await LoadReads(cancellationToken);
                continue;
            }
            done++;
            // A pass takes many minutes, and a restart can end it before its own line.
            logger.LogInformation(
                "CUSIP archive evidence: read {Archive} for {Numbers} numbers, {Stored} filings stored so far",
                archive.Name,
                batch.Count,
                added
            );
        }

        logger.LogInformation(
            "CUSIP archive evidence: {Archives} archives read, {Stored} filings stored, {Left} archives left",
            done,
            added,
            due.Count - done
        );
        return done > 0 && due.Count > done;
    }

    private Task<Dictionary<(string Cusip, DateOnly? ReportDate), CusipArchiveRead>> LoadReads(
        CancellationToken cancellationToken
    ) => reads.GetAll().ToDictionaryAsync(row => (row.Cusip, row.ReportDate), cancellationToken);

    /// <summary>
    /// The last day of the newest archive there is to read; null before the import has read any.
    /// </summary>
    public async Task<DateOnly?> NewestArchive(
        DateTime oldestArchive,
        CancellationToken cancellationToken
    ) =>
        (await ReadableArchives(oldestArchive, cancellationToken))
            .Select(archive => (DateOnly?)archive.End)
            .LastOrDefault();

    // Every report that names a candidate, and for the numbers it is compared with the quarters around the
    // change, then those at which a filer still reports shares under the candidate after another number
    // took over, for the number in use there too. The later ones come from the filings stored so far, so a
    // pass can add some for the next. A documented alias keeps the last part after its candidate closes.
    private async Task<HashSet<(string Cusip, DateOnly? ReportDate)>> LoadWanted(
        CancellationToken cancellationToken
    )
    {
        var evidenced = candidates
            .GetAll()
            .AsNoTracking()
            .Where(row => row.ClosedOn == null && !row.IsNotCommon);
        var open = await evidenced
            .Select(row => new
            {
                row.Id,
                row.EquityIssuerId,
                row.Cusip,
                MainCusip = UsEquityDirectory.MainLine(row.Issuer).Security.Cusip,
                row.ComparedCusips,
                row.RuleVersion,
                row.ChainCusips,
                row.ChainStartsOn,
                row.QuarterBefore,
                row.LastSettledOn,
                row.QuarterAfter,
            })
            .ToListAsync(cancellationToken);
        var late = (
            await evidenced
                .Where(row => row.NextCusip != null)
                .Join(
                    filings.GetAll().Where(filing => filing.PositionsRead && filing.Shares != null),
                    row => row.Cusip,
                    filing => filing.Cusip,
                    (row, filing) =>
                        new
                        {
                            row.Id,
                            row.LastSettledOn,
                            filing.ReportDate,
                        }
                )
                .Where(row => row.ReportDate > row.LastSettledOn)
                .Select(row => new { row.Id, row.ReportDate })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Id, row => row.ReportDate);
        // A candidate can be downgraded before this pass. Its current row alone can supply a
        // chain. Only a converted alias has a watch independent of the candidate.
        var converted = series
            .GetAll()
            .AsNoTracking()
            .Where(row =>
                row.IsActive
                && row.IsConverted
                && (
                    UsEquityDirectory.MainLine(row.Issuer).Security.Cusip == null
                    || UsEquityDirectory.MainLine(row.Issuer).Security.Cusip.ToUpper() != row.Cusip
                )
            );
        var watched = await converted
            .Select(row => new
            {
                row.Id,
                row.EquityIssuerId,
                row.Cusip,
                MainCusip = UsEquityDirectory.MainLine(row.Issuer).Security.Cusip,
                row.ChainCusips,
                row.ChainStartsOn,
            })
            .ToListAsync(cancellationToken);
        var aliases = watched.Select(row => (row.EquityIssuerId, row.Cusip)).ToHashSet();
        // Proof can disappear before the next judgement. Keep reading the old number itself.
        var documented = verdicts.GetDocumentedHandovers();
        var lateWatched = (
            await converted
                .Where(row =>
                    row.ChainStatus == LateCusipChainStatus.Complete
                    && documented.Any(proof =>
                        proof.EquityIssuerId == row.EquityIssuerId && proof.Cusip == row.Cusip
                    )
                )
                .Join(
                    filings.GetAll().Where(filing => filing.PositionsRead && filing.Shares != null),
                    row => row.Cusip,
                    filing => filing.Cusip,
                    (row, filing) =>
                        new
                        {
                            row.Id,
                            row.LastSettledOn,
                            filing.ReportDate,
                        }
                )
                .Where(row => row.ReportDate > row.LastSettledOn)
                .Select(row => new { row.Id, row.ReportDate })
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.Id, row => row.ReportDate);
        var whole = open.Select(row => row.Cusip)
            .Concat(watched.Select(row => row.Cusip))
            .ToHashSet(StringComparer.Ordinal);
        return open.SelectMany(row =>
            {
                var window = UnrecordedCusipRule.ComparedQuarters(
                    row.QuarterBefore,
                    row.LastSettledOn,
                    row.QuarterAfter
                );
                var quarters = window
                    .Concat(late[row.Id].Where(quarter => quarter > window[^1]))
                    .ToList();
                // Older writers update the ordinary comparisons but can leave a stale chain behind.
                // Only a current chain can add a live number beyond those comparisons.
                var chain =
                    row.RuleVersion == UnrecordedCusipRule.Version
                    && !string.Equals(row.Cusip, row.MainCusip, StringComparison.OrdinalIgnoreCase)
                    && !aliases.Contains((row.EquityIssuerId, row.Cusip))
                        ? ChainedCusip.Read(row.ChainCusips, row.ChainStartsOn)
                        : [];
                return row
                    .ComparedCusips.SelectMany(cusip =>
                        quarters.Select(quarter => (Cusip: cusip, Quarter: (DateOnly?)quarter))
                    )
                    .Concat(
                        late[row.Id]
                            .Select(quarter =>
                                (
                                    Cusip: ChainedCusip.AliveAt(chain, quarter),
                                    Quarter: (DateOnly?)quarter
                                )
                            )
                            .Where(key => key.Cusip != null)
                    )
                    .Where(key => !whole.Contains(key.Cusip));
            })
            .Concat(
                watched.SelectMany(row =>
                {
                    var chain = ChainedCusip.Read(row.ChainCusips, row.ChainStartsOn);
                    if (
                        chain.Count == 0
                        || !string.Equals(
                            chain[^1].Cusip,
                            row.MainCusip,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        return Enumerable.Empty<(string Cusip, DateOnly? Quarter)>();
                    return lateWatched[row.Id]
                        .Select(quarter =>
                            (
                                Cusip: ChainedCusip.AliveAt(chain, quarter),
                                Quarter: (DateOnly?)quarter
                            )
                        )
                        .Where(key => key.Cusip != null && !whole.Contains(key.Cusip));
                })
            )
            .Concat(whole.Select<string, (string, DateOnly?)>(cusip => (cusip, null)))
            .ToHashSet();
    }

    // Up to the newest archive the import has read, so none is asked for before SEC publishes it.
    // The names come from the calendar: a queued replay empties the import's ledger, and a gap in
    // it would be passed over for good.
    private async Task<List<(string Name, DateOnly End)>> ReadableArchives(
        DateTime oldestArchive,
        CancellationToken cancellationToken
    )
    {
        var imported = await processed
            .GetAll()
            .Select(row => row.FileName)
            .ToListAsync(cancellationToken);
        var newest = imported.Max(Holdings13FRealtimeWorker.ParseDataSetEndDate);
        return HoldingsDataSetClient
            .GetDataSetFileNames(oldestArchive)
            .Select(name => (Name: name, End: Holdings13FRealtimeWorker.ParseDataSetEndDate(name)))
            .Where(archive => archive.End <= newest)
            .Select(archive => (archive.Name, archive.End.Value))
            .OrderBy(archive => archive.Value)
            .ToList();
    }

    private async Task<List<CusipArchiveFiling>> ReadArchive(
        string name,
        IReadOnlyCollection<(string Cusip, DateOnly? ReportDate)> batch,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var quarters = batch.ToLookup(
            key => key.Cusip,
            key => key.ReportDate,
            StringComparer.OrdinalIgnoreCase
        );
        using var archive = await dataSets.DownloadDataSet(name, cancellationToken);
        var affected = await HoldingsCusipArchiveScanner.FindAffectedFilings(
            archive,
            quarters.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase),
            minReportDate,
            cancellationToken
        );
        return affected
            .SelectMany(filing =>
                filing
                    .Positions.GroupBy(
                        position => position.Key.Cusip.ToUpperInvariant(),
                        StringComparer.Ordinal
                    )
                    .Where(number =>
                        quarters[number.Key]
                            .Any(quarter => quarter == null || quarter == filing.ReportDate)
                    )
                    .Select(number => Describe(filing, number.Key, number))
            )
            .ToList();
    }

    private static CusipArchiveFiling Describe(
        HoldingsCusipArchiveScanner.Filing filing,
        string cusip,
        IEnumerable<KeyValuePair<HoldingsCusipArchiveScanner.Position, long>> positions
    )
    {
        var outright = positions
            .Where(position => position.Key is { ShareType: ShareType.Shares, OptionType: null })
            .Select(position => (Shares: position.Value, Value: filing.FiledValues[position.Key]))
            .ToList();
        var title = filing.ClassTitles.GetValueOrDefault(cusip);
        return new CusipArchiveFiling
        {
            Cusip = cusip,
            AccessionNumber = filing.AccessionNumber,
            FilerCik = filing.Cik,
            ReportDate = filing.ReportDate,
            FilingDate = filing.FilingDate,
            IsAmendment = filing.IsAmendment,
            IsRestated = filing.Restated,
            PositionsRead = !filing.UnreadCusips.Contains(cusip),
            Shares = outright.Count == 0 ? null : outright.Sum(row => row.Shares),
            FiledValue = outright.Count == 0 ? null : outright.Sum(row => row.Value),
            TitleOfClass = title?.Length > LongestTitle ? title[..LongestTitle] : title,
        };
    }

    private async Task<int> Store(
        IReadOnlyCollection<CusipArchiveFiling> named,
        IReadOnlyCollection<(string Cusip, DateOnly? ReportDate)> batch,
        Dictionary<(string Cusip, DateOnly? ReportDate), CusipArchiveRead> stored,
        DateOnly end,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await filings.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var added = 0;
        foreach (var chunk in named.Chunk(FilingsPerInsert))
            added += await filings.Record(chunk, cancellationToken);
        foreach (var key in batch)
        {
            if (!stored.TryGetValue(key, out var read))
                stored[key] = read = reads.Add(
                    new CusipArchiveRead { Cusip = key.Cusip, ReportDate = key.ReportDate }
                );
            read.ReadThrough = end;
        }
        await reads.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return added;
    }
}
