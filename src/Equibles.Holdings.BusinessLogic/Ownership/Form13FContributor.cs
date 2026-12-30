using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// The 13F lane: each filer's common shares in the listing for the presented quarter (the open
/// window's combined view on a primary stock, as filed otherwise), compared with the filer's own
/// 13F for the quarter before the row's report date. Principal amounts and option legs are left out.
/// </summary>
public class Form13FContributor : IVersionedHolderSourceContributor
{
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly HoldingsCorpusCoverage _corpusCoverage;
    private readonly IMemoryCache _memoryCache;
    private readonly HolderListChangeRepository _changeRepository;
    private readonly Stock13FQuarterSummaryRepository _quarterSummaries;
    private readonly QuarterFilersReader _quarterFilers;

    public Form13FContributor(
        InstitutionalHoldingRepository holdingRepository,
        InstitutionalHolderRepository holderRepository,
        HoldingsCorpusCoverage corpusCoverage = null,
        IMemoryCache memoryCache = null,
        HolderListChangeRepository changeRepository = null,
        Stock13FQuarterSummaryRepository quarterSummaries = null
    )
    {
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _corpusCoverage = corpusCoverage ?? HoldingsCorpusCoverage.Default;
        _memoryCache = memoryCache;
        _changeRepository = changeRepository;
        _quarterSummaries = quarterSummaries;
        _quarterFilers = new QuarterFilersReader(holdingRepository, changeRepository, memoryCache);
    }

    public IEnumerable<string> ChangeKeys(StockOwnershipScope scope) =>
        new[] { HolderListChangeKeys.Filings }
            .Concat(QuarterFilingKeys(scope))
            .Concat(PositionKeys(scope));

    private static IEnumerable<string> QuarterFilingKeys(StockOwnershipScope scope)
    {
        if (scope.Anchor is not { } anchor)
            return [];
        return FingerprintDates(anchor)
            .Select(HolderListChangeKeys.QuarterFilings)
            .Prepend(HolderListChangeKeys.FilingsTruncated);
    }

    // The lane's rows at every quarter it reads: one listing's stored labels when it reads only
    // those, else the whole issuer's, so a fund trust's series keeps its key through its siblings'.
    private static IEnumerable<string> PositionKeys(StockOwnershipScope scope)
    {
        if (scope.Anchor is not { } anchor)
            return [];
        var issuer = scope.Stock.Id;
        var dates = FingerprintDates(anchor);
        var keys = ListingLabels(scope, anchor) is { } labels
            ? dates.SelectMany(date =>
                labels.Select(label => HolderListChangeKeys.ListingPositionsAt(issuer, date, label))
            )
            : dates.Select(date => HolderListChangeKeys.PositionsAt(issuer, date));
        return keys.Prepend(HolderListChangeKeys.Positions);
    }

    // The stored labels of one listing's rows, as the repository scopes them (an unlabelled row is
    // the primary listing's), or null when the lane reads the whole issuer.
    private static string[] ListingLabels(StockOwnershipScope scope, StockQuarterAnchor anchor)
    {
        if (!scope.ExactListing || anchor.IsCombined)
            return null;
        var presentation = UsEquityDirectory.MainLine(scope.Stock).Ticker;
        return string.Equals(scope.ListedTicker, presentation, StringComparison.OrdinalIgnoreCase)
            ? ["", presentation]
            : [scope.ListedTicker];
    }

    /// <summary>
    /// What the lane reads in the 13F tables: the change digests of its rows in every quarter it
    /// compares, which the triggers on InstitutionalHolding move with every committed write that
    /// changes them, so the version reads none of them; a content hash of every withheld report
    /// and of every filer's 13F report in those quarters. The filings' hash is the same for every
    /// stock, so it is reused while the filings table's digest stands still. Holder names, books
    /// and successions are versioned by the reader.
    /// </summary>
    public async Task<string> ReadVersion(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    )
    {
        if (scope.Anchor is not { } anchor)
            return "none";
        var keys = PositionKeys(scope).ToList();
        // The reader reads the digests with the others before any lane; a direct call reads its own.
        var digests =
            scope.ChangeDigests
            ?? (
                _changeRepository == null
                    ? null
                    : await _changeRepository.GetDigests(
                        ChangeKeys(scope).ToList(),
                        cancellationToken
                    )
            );
        if (digests == null)
            return null;

        var triggerGeneration = ChangeGatedMemo.TriggerGeneration(digests);
        if (
            triggerGeneration == null
            || !keys.Append(HolderListChangeKeys.Filings).All(digests.ContainsKey)
        )
            return null;
        var dates = FingerprintDates(anchor);
        var withheld = await _holdingRepository.GetWithheldBooksHash(dates, cancellationToken);
        var filings = await ChangeGatedMemo.Get(
            _memoryCache,
            "stock-ownership:filings:"
                + string.Join(
                    ",",
                    dates.Select(date => date.ToString("O", CultureInfo.InvariantCulture))
                ),
            QuarterFilingsDigest(digests, dates),
            () => _holdingRepository.GetQuarterFilingsHash(dates, cancellationToken)
        );
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{triggerGeneration}/{string.Join("|", keys.Select(key => digests[key]))}/{withheld}/{filings}"
        );
    }

    private static string QuarterFilingsDigest(
        IReadOnlyDictionary<string, long> digests,
        DateOnly[] dates
    )
    {
        var quarterTriggers = ChangeGatedMemo.TriggerGeneration(
            digests,
            HolderListChangeKeys.QuarterFilersTriggerGeneration
        );
        if (quarterTriggers != null)
        {
            var keys = new string[dates.Length + 1];
            keys[0] = HolderListChangeKeys.FilingsTruncated;
            for (var i = 0; i < dates.Length; i++)
                keys[i + 1] = HolderListChangeKeys.QuarterFilings(dates[i]);
            var perQuarter = ChangeGatedMemo.Digest(digests, keys);
            if (perQuarter != null)
                return quarterTriggers + "/" + perQuarter;
        }

        return ChangeGatedMemo.Digest(digests, HolderListChangeKeys.Filings);
    }

    // Every quarter the lane reads: the presented ones (the carried quarter too in the combined
    // view) and the quarter before each, whose filings decide which filers compare.
    internal static DateOnly[] FingerprintDates(StockQuarterAnchor anchor) =>
        new[] { anchor.ReportDate }
            .Concat(anchor.IsCombined ? [anchor.PreviousReportDate!.Value] : [])
            .SelectMany(date => new[] { date, HoldingsCorpusCoverage.PreviousQuarterEnd(date) })
            .Distinct()
            .Order()
            .ToArray();

    public async Task<IReadOnlyList<StockHolderRow>> Read(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    )
    {
        if (scope.Anchor is not { } anchor)
            return [];
        var summary = await ReadSummary(scope, anchor, cancellationToken);
        var (positions, compared, dates) =
            summary
            ?? (
                scope.ExactListing && !anchor.IsCombined
                    ? await ReadListing(scope, anchor.ReportDate, cancellationToken)
                    : await ReadIssuer(scope, anchor, cancellationToken)
            );
        if (positions.Count == 0)
            return [];
        var restatedAt = compared
            .GroupBy(row => (row.ReportDate, row.InstitutionalHolderId))
            .ToDictionary(
                group => group.Key,
                group =>
                    group.Sum(row => scope.Restate(row.Shares, row.ReportDate, row.ListedTicker))
            );
        var comparisons = await HoldingsComparisonCoverage.CompareQuarters(
            _holdingRepository,
            dates,
            compared
                .GroupBy(row => row.ReportDate)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(row => row.InstitutionalHolderId).ToHashSet()
                ),
            cancellationToken,
            (filingDates, token) =>
                _quarterFilers.ReadInSnapshot(scope.ChangeDigests, filingDates, token)
        );

        var priorShares = PriorShares(comparisons, restatedAt);

        var books = summary.HasValue
            ? null
            : await _holderRepository
                .GetQuarterlyMetrics(
                    positions
                        .Select(position => position.InstitutionalHolderId)
                        .Distinct()
                        .ToList(),
                    positions.Select(position => position.ReportDate).Distinct().ToList()
                )
                .AsNoTracking()
                .Select(metrics => new
                {
                    metrics.InstitutionalHolderId,
                    metrics.ReportDate,
                    metrics.EquityAum,
                })
                .ToDictionaryAsync(
                    metrics => (metrics.InstitutionalHolderId, metrics.ReportDate),
                    metrics => metrics.EquityAum,
                    cancellationToken
                );

        var rows = new List<StockHolderRow>();
        foreach (var holder in positions.GroupBy(p => p.InstitutionalHolderId))
        {
            var first = holder.First();
            var date = first.ReportDate;
            var shares = holder.Sum(p => scope.Restate(p.Shares, p.ReportDate, p.ListedTicker));
            var value = holder.All(p => p.Unvalued) ? (long?)null : holder.Sum(p => p.Value);
            // Only a filer with an observed 13F in both quarters is compared, so a missing
            // prior position is a new one and a filer that did not file reads no change.
            var status = comparisons.GetValueOrDefault(date);
            var comparable = status != null && status.CanCompareHolder(holder.Key);
            long? change = comparable
                ? shares - priorShares[date].GetValueOrDefault(holder.Key)
                : null;
            DateOnly? priorAsOf = comparable ? status.PreviousReportDate : null;
            var book =
                books == null ? first.EquityAum : books.GetValueOrDefault((holder.Key, date));
            var cik = CikNormalizer.Canonicalize(first.HolderCik);
            rows.Add(
                new StockHolderRow
                {
                    HolderKey = new StockHolderKey(
                        cik == null ? StockHolderKeyKind.Opaque : StockHolderKeyKind.Cik,
                        cik ?? holder.Key.ToString()
                    ),
                    Source = StockHolderSource.Form13F,
                    Name = first.HolderName,
                    Cik = cik,
                    StoredHolderCik = first.HolderCik,
                    InstitutionalHolderId = holder.Key,
                    Detail = ClassesHeld(holder.Select(p => p.ListedTicker), scope),
                    Shares = shares,
                    FiledShares = holder.Sum(p => p.Shares),
                    Value = value,
                    ChangeShares = change,
                    PriorAsOf = priorAsOf,
                    PortfolioWeight =
                        value is { } v && book > 0 ? Math.Round(100m * v / book, 4) : null,
                    AsOf = date,
                    FilingDate = holder.Max(p => p.FilingDate),
                    // The accession breaks a same-day tie, so the row names one filing
                    // whatever order the rows were read in.
                    Accession = holder
                        .OrderByDescending(p => p.FilingDate)
                        .ThenByDescending(p => p.AccessionNumber, StringComparer.Ordinal)
                        .Select(p => p.AccessionNumber)
                        .FirstOrDefault(),
                    Carried = anchor.IsCombined && date != anchor.ReportDate,
                    Country = first.HolderStateOrCountry,
                    Flags = holder.Any(p => scope.SplitUnresolved(p.ReportDate, p.ListedTicker))
                        ? StockHolderRowFlags.SplitUnresolved
                        : StockHolderRowFlags.None,
                }
            );
        }
        return rows;
    }

    private async Task<(
        List<ListingSharePosition> Positions,
        List<ComparedShares> Compared,
        DateOnly[] Dates
    )?> ReadSummary(
        StockOwnershipScope scope,
        StockQuarterAnchor anchor,
        CancellationToken cancellationToken
    )
    {
        // Exact listings already have a series index. An issuer book may include every sibling.
        if (_quarterSummaries == null || scope.ExactListing)
            return null;

        var presented = anchor.IsCombined
            ? new[] { anchor.ReportDate, anchor.PreviousReportDate!.Value }
            : [anchor.ReportDate];
        var needed = ComparedDates(presented).Concat(presented).Distinct().ToArray();
        var summaries = await _quarterSummaries.ReadCurrent(
            scope.Stock.Id,
            needed,
            cancellationToken,
            presented
        );
        if (summaries.Count != needed.Length)
            return null;

        static IEnumerable<int> Lines(Stock13FQuarterSummary summary) =>
            Enumerable.Range(0, summary.Holders.Length);

        var current = summaries.Single(summary => summary.ReportDate == anchor.ReportDate);
        var lines = Lines(current).Select(index => (Book: current, Index: index)).ToList();
        if (anchor.IsCombined)
        {
            var previous = summaries.Single(summary =>
                summary.ReportDate == anchor.PreviousReportDate
            );
            // Carry uses any 13F in the new quarter, including options at other issuers and a
            // verified zero restatement. The compact common-share books cannot prove absence.
            var filed = (
                await _holdingRepository
                    .GetFiledHolderIdsAmong(
                        anchor.ReportDate,
                        previous.Holders.Distinct().ToArray()
                    )
                    .ToListAsync(cancellationToken)
            ).ToHashSet();
            lines.AddRange(
                Lines(previous)
                    .Where(index => !filed.Contains(previous.Holders[index]))
                    .Select(index => (previous, index))
            );
        }
        if (lines.Count == 0)
            return ([], [], []);
        var dates = ComparedDates(lines.Select(line => line.Book.ReportDate));

        // Ticker labels normally use a canonical spelling. Where old data has different casing
        // for the same holder, leave its existing detail and ordering to the live reader.
        if (
            lines
                .GroupBy(line => line.Book.Holders[line.Index])
                .Any(holder =>
                    holder
                        .Select(line => line.Book.ListedTickers[line.Index] ?? scope.PrimaryTicker)
                        .GroupBy(label => label, StringComparer.OrdinalIgnoreCase)
                        .Any(labels => labels.Distinct(StringComparer.Ordinal).Skip(1).Any())
                )
        )
            return null;

        var holderIds = lines.Select(line => line.Book.Holders[line.Index]).Distinct().ToArray();
        // A left join keeps holders with no book. Identity and AUM come from the reader's
        // snapshot in one round trip, so a holder move or metrics refresh takes effect at once.
        var identities = await _holderRepository
            .GetAll()
            .Where(holder => holderIds.Contains(holder.Id))
            .LeftJoin(
                _holderRepository.GetQuarterlyMetrics(holderIds, presented),
                holder => holder.Id,
                metric => metric.InstitutionalHolderId,
                (holder, metric) =>
                    new
                    {
                        holder.Id,
                        holder.Cik,
                        holder.Name,
                        holder.StateOrCountry,
                        Date = metric == null ? default(DateOnly?) : metric.ReportDate,
                        Amount = metric == null ? default(long?) : metric.EquityAum,
                    }
            )
            .ToListAsync(cancellationToken);
        var holders = identities.ToLookup(holder => holder.Id);
        if (holderIds.Any(id => !holders.Contains(id)))
            return null;
        var positions = lines
            .Select(line =>
            {
                var (book, index) = line;
                var id = book.Holders[index];
                var identity = holders[id];
                var holder = identity.First();
                return new ListingSharePosition
                {
                    InstitutionalHolderId = id,
                    ReportDate = book.ReportDate,
                    ListedTicker = book.ListedTickers[index],
                    Shares = book.Shares[index],
                    Value = book.Values[index],
                    Unvalued = book.Unvalued[index],
                    FilingDate = book.FilingDates[index],
                    AccessionNumber = book.Accessions[index],
                    HolderCik = holder.Cik,
                    HolderName = holder.Name,
                    HolderStateOrCountry = holder.StateOrCountry,
                    EquityAum =
                        identity.SingleOrDefault(entry => entry.Date == book.ReportDate)?.Amount
                        ?? 0,
                };
            })
            .ToList();
        var compared = summaries
            .Where(summary => dates.Contains(summary.ReportDate))
            .SelectMany(summary =>
                Lines(summary)
                    .GroupBy(index =>
                        (HolderId: summary.Holders[index], Ticker: summary.ListedTickers[index])
                    )
                    .Select(group => new ComparedShares
                    {
                        ReportDate = summary.ReportDate,
                        InstitutionalHolderId = group.Key.HolderId,
                        ListedTicker = group.Key.Ticker,
                        Shares = group.Sum(index => summary.Shares[index]),
                    })
            )
            .ToList();
        return (positions, compared, dates);
    }

    // One exact listing as filed: the presented quarter and the one before it come back in a
    // single read of the listing index, and the compared shares are summed from those rows.
    private async Task<(
        List<ListingSharePosition> Positions,
        List<ComparedShares> Compared,
        DateOnly[] Dates
    )> ReadListing(
        StockOwnershipScope scope,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var dates = ComparedDates([reportDate]);
        var rows = await _holdingRepository
            .Get13FSharePositionsByListing(
                scope.Stock,
                scope.ListedTicker,
                dates.Append(reportDate).Distinct().ToArray()
            )
            .ToListAsync(cancellationToken);
        var positions = rows.Where(row => row.ReportDate == reportDate).ToList();
        var compared = rows.Where(row => dates.Contains(row.ReportDate))
            .GroupBy(row => (row.ReportDate, row.InstitutionalHolderId, row.ListedTicker))
            .Select(group => new ComparedShares
            {
                ReportDate = group.Key.ReportDate,
                InstitutionalHolderId = group.Key.InstitutionalHolderId,
                ListedTicker = group.Key.ListedTicker,
                Shares = group.Sum(row => row.Shares),
            })
            .ToList();
        return (positions, compared, dates);
    }

    // The whole issuer, or the open window's combined view: the presented rows, then every
    // compared quarter's shares summed in the database.
    private async Task<(
        List<ListingSharePosition> Positions,
        List<ComparedShares> Compared,
        DateOnly[] Dates
    )> ReadIssuer(
        StockOwnershipScope scope,
        StockQuarterAnchor anchor,
        CancellationToken cancellationToken
    )
    {
        var stock = scope.Stock;
        var presented = anchor.IsCombined
            ? _holdingRepository.GetCombinedQuarterByStock(
                stock,
                anchor.ReportDate,
                anchor.PreviousReportDate!.Value
            )
            : _holdingRepository.Get13FByStock(stock, anchor.ReportDate);
        var positions = await presented
            .Where(h => h.ShareType == ShareType.Shares && h.OptionType == null)
            .AsNoTracking()
            .Select(h => new ListingSharePosition
            {
                InstitutionalHolderId = h.InstitutionalHolderId,
                ReportDate = h.ReportDate,
                ListedTicker = h.ListedTicker,
                Shares = h.Shares,
                Value = h.Value,
                Unvalued = h.ValuePending || h.ValueUnavailable,
                FilingDate = h.FilingDate,
                AccessionNumber = h.AccessionNumber,
                HolderCik = h.InstitutionalHolder.Cik,
                HolderName = h.InstitutionalHolder.Name,
                HolderStateOrCountry = h.InstitutionalHolder.StateOrCountry,
            })
            .ToListAsync(cancellationToken);
        if (positions.Count == 0)
            return (positions, [], []);

        var dates = ComparedDates(positions.Select(p => p.ReportDate));
        var history = scope.ExactListing
            ? _holdingRepository.Get13FHistoryByListing(stock, scope.ListedTicker)
            : _holdingRepository.Get13FHistoryByStock(stock);
        var compared = await history
            .Where(h =>
                dates.Contains(h.ReportDate)
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
            )
            .GroupBy(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.ListedTicker,
            })
            .Select(g => new ComparedShares
            {
                ReportDate = g.Key.ReportDate,
                InstitutionalHolderId = g.Key.InstitutionalHolderId,
                ListedTicker = g.Key.ListedTicker,
                Shares = g.Sum(h => h.Shares),
            })
            .ToListAsync(cancellationToken);
        return (positions, compared, dates);
    }

    // Each presented report date and the quarter before it, for the filer's own previous 13F.
    private DateOnly[] ComparedDates(IEnumerable<DateOnly> reportDates) =>
        reportDates
            .Distinct()
            .SelectMany(date => new[] { date, HoldingsCorpusCoverage.PreviousQuarterEnd(date) })
            .Where(date => date >= _corpusCoverage.CoverageStartDate)
            .Distinct()
            .Order()
            .ToArray();

    // A filer holding more than one class of the issuer has its classes summed as filed, the way
    // the entity-wide shares outstanding sums them; the row names them.
    private static string ClassesHeld(IEnumerable<string> listedTickers, StockOwnershipScope scope)
    {
        var classes = listedTickers
            .Select(ticker => ticker ?? scope.PrimaryTicker)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToList();
        return classes.Count > 1 ? $"Classes {string.Join(", ", classes)}" : null;
    }

    // Each filer's restated shares the quarter before a compared quarter, keyed by the holder it is
    // compared under: the successor that alone continues a predecessor, or the filer itself.
    private static Dictionary<DateOnly, Dictionary<Guid, long>> PriorShares(
        IReadOnlyDictionary<DateOnly, HoldingsComparisonStatus> comparisons,
        IReadOnlyDictionary<(DateOnly, Guid), long> restatedAt
    )
    {
        var byDate = new Dictionary<DateOnly, Dictionary<Guid, long>>();
        foreach (var (date, status) in comparisons)
        {
            var prior = new Dictionary<Guid, long>();
            foreach (var ((reportDate, holderId), shares) in restatedAt)
            {
                if (reportDate != status.PreviousReportDate)
                    continue;
                var key = status.ComparisonKey(holderId);
                prior[key] = prior.GetValueOrDefault(key) + shares;
            }
            byDate[date] = prior;
        }
        return byDate;
    }

    private sealed class ComparedShares
    {
        public DateOnly ReportDate { get; init; }
        public Guid InstitutionalHolderId { get; init; }
        public string ListedTicker { get; init; }
        public long Shares { get; init; }
    }
}
