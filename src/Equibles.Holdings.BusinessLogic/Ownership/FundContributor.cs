using System.Globalization;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// The fund lane: registered funds holding the listing on each series' latest Form NPORT-P, read
/// through the fund directory's <c>LatestNportFilingId</c> and the listing's CUSIP identity. A
/// series nests under the 13F filer its sole adviser reports through (<c>FundSeriesHolderLink</c>);
/// its shares sit inside that filer's 13F report, so funds are never summed.
/// </summary>
public class FundContributor : IVersionedHolderSourceContributor, IHolderSourceVersionWithRows
{
    /// <summary>The N-PORT unit code for a balance stated in shares.</summary>
    public const string SharesUnit = "NS";

    // A series whose newest report is older than this stopped filing (liquidated or merged); the
    // form is due 60 days after each fiscal quarter, so 18 months spans staggered calendars.
    private const int CurrentReportDays = 548;

    // How far before a series' latest report its previous public report can sit.
    private const int PriorReportDays = 215;

    private readonly NportFilingRepository _nportRepository;
    private readonly FundSeriesRepository _fundSeriesRepository;
    private readonly IHolderRollupReader _rollupReader;
    private readonly HolderListChangeRepository _changeRepository;
    private readonly IMemoryCache _memoryCache;

    public FundContributor(
        NportFilingRepository nportRepository,
        FundSeriesRepository fundSeriesRepository,
        IHolderRollupReader rollupReader,
        HolderListChangeRepository changeRepository = null,
        IMemoryCache memoryCache = null
    )
    {
        _changeRepository = changeRepository;
        _memoryCache = memoryCache;
        _nportRepository = nportRepository;
        _fundSeriesRepository = fundSeriesRepository;
        _rollupReader = rollupReader;
    }

    public IEnumerable<string> ChangeKeys(StockOwnershipScope scope) =>
        [HolderListChangeKeys.Nport, HolderListChangeKeys.Links];

    /// <summary>
    /// The listing's actual fund rows, hashed only after an input changes.
    /// </summary>
    public async Task<string> ReadVersion(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    ) => (await ReadVersionWithRows(scope, cancellationToken)).Version;

    Task<(
        string Version,
        IReadOnlyList<StockHolderRow> Rows
    )> IHolderSourceVersionWithRows.ReadVersionWithRows(
        StockOwnershipScope scope,
        CancellationToken cancellationToken
    ) => ReadVersionWithRows(scope, cancellationToken);

    private async Task<(string Version, IReadOnlyList<StockHolderRow> Rows)> ReadVersionWithRows(
        StockOwnershipScope scope,
        CancellationToken cancellationToken
    )
    {
        // The reader reads the digest with the others before any lane; a direct call reads its own.
        var digests =
            scope.ChangeDigests
            ?? (
                _changeRepository == null
                    ? null
                    : await _changeRepository.GetDigests(
                        ChangeKeys(scope).ToArray(),
                        cancellationToken
                    )
            );
        var digest = ChangeGatedMemo.Digest(
            digests,
            HolderListChangeKeys.Nport,
            HolderListChangeKeys.Links
        );
        if (digest == null)
            return (null, null);
        var cusips = await _nportRepository
            .GetCusipIdentity(scope.Stock, scope.ListedTicker)
            .OrderBy(cusip => cusip)
            .ToListAsync(cancellationToken);
        if (cusips.Count == 0)
            return ("none", []);

        // Header, holding and latest-series writes can overlap. Use their shared digest only
        // to decide when to recheck this listing, so an unrelated filing cannot evict its list.
        var gate = VersionHash.Of([
            digest,
            scope.Today.ToString("O", CultureInfo.InvariantCulture),
            scope.ListingId(scope.ListedTicker)?.ToString(),
            VersionHash.OfScalars(scope.SplitsFor(scope.ListedTicker)),
            .. cusips,
        ]);
        var memo = await ChangeGatedMemo.Get(
            _memoryCache,
            $"stock-ownership:funds:{scope.Stock.Id:N}:{scope.ListedTicker}",
            gate,
            async () =>
            {
                var rows = await ReadRows(scope, cusips, cancellationToken);
                return (Rows: rows, Version: VersionHash.OfRows(rows));
            }
        );
        // A 13F or insider revision can rebuild the list while this fund book is unchanged.
        // ReadComplete makes a private copy before decorating these rows.
        return (memo.Version, memo.Rows);
    }

    public async Task<IReadOnlyList<StockHolderRow>> Read(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    )
    {
        var cusips = await _nportRepository
            .GetCusipIdentity(scope.Stock, scope.ListedTicker)
            .ToListAsync(cancellationToken);
        return cusips.Count == 0 ? [] : await ReadRows(scope, cusips, cancellationToken);
    }

    private async Task<IReadOnlyList<StockHolderRow>> ReadRows(
        StockOwnershipScope scope,
        IReadOnlyCollection<string> cusips,
        CancellationToken cancellationToken
    )
    {
        var floor = scope.Today.AddDays(-CurrentReportDays);
        var lines = await _nportRepository
            .GetHoldingsByCusips(cusips)
            .Where(h => h.Units == SharesUnit && h.PayoffProfile != "Short")
            .Join(
                _fundSeriesRepository
                    .GetAll()
                    .Where(series => series.LatestReportPeriodDate >= floor),
                h => h.NportFilingId,
                series => series.LatestNportFilingId,
                (h, series) =>
                    new
                    {
                        series.IdentityKey,
                        series.SeriesId,
                        series.SeriesName,
                        series.RegistrantName,
                        series.LatestReportPeriodDate,
                        series.LatestFilingDate,
                        h.NportFiling.AccessionNumber,
                        h.Balance,
                        h.ValueUsd,
                        h.PercentValue,
                    }
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (lines.Count == 0)
            return [];

        var splits = scope.SplitsFor(scope.ListedTicker);
        var seriesIds = lines
            .Select(line => line.SeriesId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList();
        var latestPeriods = lines
            .Where(line => !string.IsNullOrEmpty(line.SeriesId))
            .GroupBy(line => line.SeriesId)
            .ToDictionary(
                group => group.Key,
                group => group.Max(line => line.LatestReportPeriodDate)
            );
        var priors = await PriorBalances(cusips, latestPeriods, cancellationToken);
        var links = await _rollupReader.GetFundSeriesLinks(seriesIds, cancellationToken);

        return lines
            .GroupBy(line => line.IdentityKey)
            .Select(series =>
            {
                var first = series.First();
                var balance = series.Sum(line => line.Balance);
                var shares = RestateBalance(balance, first.LatestReportPeriodDate, splits);
                // An id-less fund carries an empty SeriesId, as the filters above expect; keying it
                // as a series would merge every id-less fund into one holder.
                var hasSeriesId = !string.IsNullOrEmpty(first.SeriesId);
                (decimal Balance, DateOnly ReportPeriodDate)? prior =
                    hasSeriesId && priors.TryGetValue(first.SeriesId, out var found) ? found : null;
                long? priorShares = prior is { } p
                    ? RestateBalance(p.Balance, p.ReportPeriodDate, splits)
                    : null;
                return new StockHolderRow
                {
                    HolderKey = hasSeriesId
                        ? new StockHolderKey(StockHolderKeyKind.SeriesId, first.SeriesId)
                        : new StockHolderKey(StockHolderKeyKind.Opaque, series.Key),
                    Source = StockHolderSource.Fund,
                    Name = first.SeriesName ?? first.RegistrantName,
                    SeriesId = first.SeriesId,
                    Detail = first.RegistrantName,
                    AdviserHolderId =
                        hasSeriesId && links.TryGetValue(first.SeriesId, out var link)
                            ? link.InstitutionalHolderId
                            : null,
                    Shares = shares,
                    FiledShares = balance,
                    Value = (long)Math.Round(series.Sum(line => line.ValueUsd)),
                    ChangeShares = priorShares is { } before ? shares - before : null,
                    PriorAsOf = prior?.ReportPeriodDate,
                    PortfolioWeight = series.Sum(line => line.PercentValue),
                    AsOf = first.LatestReportPeriodDate,
                    FilingDate = first.LatestFilingDate,
                    Accession = first.AccessionNumber,
                    EntityType = HolderEntityType.RegisteredFund,
                    Flags =
                        StockHolderRowFlags.NotSummed
                        | (
                            scope.SplitUnresolved(first.LatestReportPeriodDate, scope.ListedTicker)
                                ? StockHolderRowFlags.SplitUnresolved
                                : StockHolderRowFlags.None
                        ),
                };
            })
            .ToList();
    }

    /// <summary>
    /// A fund's share balance as of its report period, restated onto today's split basis: a split
    /// effective after the period multiplies the count it reported.
    /// </summary>
    public static long RestateBalance(
        decimal balance,
        DateOnly reportPeriodDate,
        IReadOnlyCollection<StockSplit> splits
    ) =>
        (long)
            Math.Round(
                SplitAdjustment.AdjustShareCount(
                    balance,
                    SplitAdjustment.ShareCountFactor(reportPeriodDate, splits)
                ),
                MidpointRounding.AwayFromZero
            );

    // Each series' previous report that held the listing: its latest report period before the
    // series' latest one, the newest filing of that period winning. A series whose previous report
    // did not hold it has none, so its change is unknown rather than a new position.
    private async Task<
        Dictionary<string, (decimal Balance, DateOnly ReportPeriodDate)>
    > PriorBalances(
        IReadOnlyCollection<string> cusips,
        IReadOnlyDictionary<string, DateOnly> latestPeriods,
        CancellationToken cancellationToken
    )
    {
        if (latestPeriods.Count == 0)
            return [];
        var seriesIds = latestPeriods.Keys.ToList();
        var floor = latestPeriods.Values.Min().AddDays(-PriorReportDays);
        var ceiling = latestPeriods.Values.Max();
        var lines = await _nportRepository
            .GetHoldingsByCusips(cusips)
            .Where(h =>
                h.Units == SharesUnit
                && h.PayoffProfile != "Short"
                && h.NportFiling.SeriesId != null
                && seriesIds.Contains(h.NportFiling.SeriesId)
                && h.NportFiling.ReportPeriodDate >= floor
                && h.NportFiling.ReportPeriodDate < ceiling
            )
            .AsNoTracking()
            .Select(h => new
            {
                h.NportFiling.SeriesId,
                h.NportFilingId,
                h.NportFiling.ReportPeriodDate,
                h.NportFiling.FilingDate,
                h.NportFiling.AccessionNumber,
                h.Balance,
            })
            .ToListAsync(cancellationToken);
        return lines
            .Where(line =>
                line.ReportPeriodDate < latestPeriods[line.SeriesId]
                && line.ReportPeriodDate >= latestPeriods[line.SeriesId].AddDays(-PriorReportDays)
            )
            .GroupBy(line => line.SeriesId)
            .ToDictionary(
                series => series.Key,
                series =>
                {
                    var filing = series
                        .GroupBy(line => line.NportFilingId)
                        .OrderByDescending(group => group.First().ReportPeriodDate)
                        .ThenByDescending(group => group.First().FilingDate)
                        .ThenByDescending(
                            group => group.First().AccessionNumber,
                            StringComparer.Ordinal
                        )
                        .First();
                    return (filing.Sum(line => line.Balance), filing.First().ReportPeriodDate);
                }
            );
    }
}
