using System.Globalization;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// The fund lane: registered funds holding the listing on each series' latest Form NPORT-P, read
/// through the fund directory's <c>LatestNportFilingId</c> and the listing's CUSIP and ISIN
/// identity (<see cref="NportListingIdentity"/>). A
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
    private readonly HolderSourceRowsMemo _rowMemo;

    public FundContributor(
        NportFilingRepository nportRepository,
        FundSeriesRepository fundSeriesRepository,
        IHolderRollupReader rollupReader,
        HolderListChangeRepository changeRepository = null,
        HolderSourceRowsMemo rowMemo = null
    )
    {
        _changeRepository = changeRepository;
        _rowMemo = rowMemo;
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
        var identity = await _nportRepository.ResolveListingIdentity(
            scope.Stock,
            scope.ListedTicker,
            cancellationToken
        );
        if (identity.IsEmpty)
            return ("none", []);

        // Header, holding and latest-series writes can overlap. Use their shared digest only
        // to decide when to recheck this listing, so an unrelated filing cannot evict its list.
        var gate = VersionHash.Of([
            digest,
            scope.Today.ToString("O", CultureInfo.InvariantCulture),
            scope.ListingId(scope.ListedTicker)?.ToString(),
            VersionHash.OfScalars(scope.SplitsFor(scope.ListedTicker)),
            .. identity.Cusips,
            identity.Isin ?? "",
        ]);
        // A widely held stock's rows can outgrow the shared row limit; its version still answers a
        // repeat under the same gate, and the reader reads the rows only if it rebuilds the list.
        var memo = await HolderSourceRowsMemo.ReadVersion(
            _rowMemo,
            $"stock-ownership:funds:{scope.Stock.Id:N}:{scope.ListedTicker}",
            gate,
            () => ReadRows(scope, identity, cancellationToken)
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
        var identity = await _nportRepository.ResolveListingIdentity(
            scope.Stock,
            scope.ListedTicker,
            cancellationToken
        );
        return identity.IsEmpty ? [] : await ReadRows(scope, identity, cancellationToken);
    }

    private async Task<IReadOnlyList<StockHolderRow>> ReadRows(
        StockOwnershipScope scope,
        NportListingIdentity identity,
        CancellationToken cancellationToken
    )
    {
        var floor = scope.Today.AddDays(-CurrentReportDays);
        // Each identity leg reads on its own, so the CUSIP leg keeps its index-only plan; the ISIN
        // leg takes only lines with no real CUSIP when the listing has one, so none counts twice.
        var lines = new List<CurrentLine>();
        if (identity.Cusips.Count > 0)
            lines.AddRange(
                await CurrentLines(
                    _nportRepository.GetHoldingsByCusips(identity.Cusips),
                    floor,
                    cancellationToken
                )
            );
        if (identity.Isin != null)
            lines.AddRange(await CurrentLines(IsinLeg(identity), floor, cancellationToken));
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
        var priors = await PriorBalances(identity, latestPeriods, cancellationToken);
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

    // The ISIN leg: every line carrying the ISIN for a security with no CUSIP, else only the lines
    // whose filer states no real CUSIP, which the CUSIP leg never sees.
    private IQueryable<NportHolding> IsinLeg(NportListingIdentity identity) =>
        identity.Cusips.Count > 0
            ? _nportRepository.GetHoldingsByIsinWithoutFiledCusip(identity.Isin)
            : _nportRepository.GetHoldingsByIsin(identity.Isin);

    private Task<List<CurrentLine>> CurrentLines(
        IQueryable<NportHolding> holdings,
        DateOnly floor,
        CancellationToken cancellationToken
    ) =>
        holdings
            .Where(h => h.Units == SharesUnit && h.PayoffProfile != "Short")
            .Join(
                _fundSeriesRepository
                    .GetAll()
                    .Where(series => series.LatestReportPeriodDate >= floor),
                h => h.NportFilingId,
                series => series.LatestNportFilingId,
                (h, series) =>
                    new CurrentLine
                    {
                        IdentityKey = series.IdentityKey,
                        SeriesId = series.SeriesId,
                        SeriesName = series.SeriesName,
                        RegistrantName = series.RegistrantName,
                        LatestReportPeriodDate = series.LatestReportPeriodDate,
                        LatestFilingDate = series.LatestFilingDate,
                        AccessionNumber = h.NportFiling.AccessionNumber,
                        Balance = h.Balance,
                        ValueUsd = h.ValueUsd,
                        PercentValue = h.PercentValue,
                    }
            )
            .AsNoTracking()
            .ToListAsync(cancellationToken);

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
        NportListingIdentity identity,
        IReadOnlyDictionary<string, DateOnly> latestPeriods,
        CancellationToken cancellationToken
    )
    {
        if (latestPeriods.Count == 0)
            return [];
        var seriesIds = latestPeriods.Keys.ToList();
        var floor = latestPeriods.Values.Min().AddDays(-PriorReportDays);
        var ceiling = latestPeriods.Values.Max();
        var lines = new List<PriorLine>();
        if (identity.Cusips.Count > 0)
            lines.AddRange(
                await PriorLines(
                    _nportRepository.GetHoldingsByCusips(identity.Cusips),
                    seriesIds,
                    floor,
                    ceiling,
                    cancellationToken
                )
            );
        if (identity.Isin != null)
            lines.AddRange(
                await PriorLines(IsinLeg(identity), seriesIds, floor, ceiling, cancellationToken)
            );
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

    private Task<List<PriorLine>> PriorLines(
        IQueryable<NportHolding> holdings,
        List<string> seriesIds,
        DateOnly floor,
        DateOnly ceiling,
        CancellationToken cancellationToken
    ) =>
        holdings
            .Where(h =>
                h.Units == SharesUnit
                && h.PayoffProfile != "Short"
                && h.NportFiling.SeriesId != null
                && seriesIds.Contains(h.NportFiling.SeriesId)
                && h.NportFiling.ReportPeriodDate >= floor
                && h.NportFiling.ReportPeriodDate < ceiling
            )
            .AsNoTracking()
            .Select(h => new PriorLine
            {
                SeriesId = h.NportFiling.SeriesId,
                NportFilingId = h.NportFilingId,
                ReportPeriodDate = h.NportFiling.ReportPeriodDate,
                FilingDate = h.NportFiling.FilingDate,
                AccessionNumber = h.NportFiling.AccessionNumber,
                Balance = h.Balance,
            })
            .ToListAsync(cancellationToken);

    private sealed class CurrentLine
    {
        public string IdentityKey { get; init; }
        public string SeriesId { get; init; }
        public string SeriesName { get; init; }
        public string RegistrantName { get; init; }
        public DateOnly LatestReportPeriodDate { get; init; }
        public DateOnly LatestFilingDate { get; init; }
        public string AccessionNumber { get; init; }
        public decimal Balance { get; init; }
        public decimal ValueUsd { get; init; }
        public decimal PercentValue { get; init; }
    }

    private sealed class PriorLine
    {
        public string SeriesId { get; init; }
        public Guid NportFilingId { get; init; }
        public DateOnly ReportPeriodDate { get; init; }
        public DateOnly FilingDate { get; init; }
        public string AccessionNumber { get; init; }
        public decimal Balance { get; init; }
    }
}
