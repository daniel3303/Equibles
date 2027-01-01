using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Signals.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Signals;

/// <summary>
/// Reads a listing's holder signals from the holder-intelligence drain: the newest closed quarter
/// computed with signals, the one before for trends, its holder-overlap peers, and the 13F filers
/// holding it at the highest weight in their books. Every surface reads it, so they agree.
/// </summary>
[Service]
public class HolderSignalsReader
{
    public const int DefaultConvictionHolders = 10;
    public const int MaxConvictionHolders = 50;

    internal static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

    private readonly HolderSignalsRepository _signalsRepository;
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly IMemoryCache _memoryCache;
    private readonly RankedSecurityDirectory _rankedSecurities;

    public HolderSignalsReader(
        HolderSignalsRepository signalsRepository,
        InstitutionalHoldingRepository holdingRepository,
        InstitutionalHolderRepository holderRepository,
        EquityIssuerRepository issuerRepository,
        IMemoryCache memoryCache,
        RankedSecurityDirectory rankedSecurities = null
    )
    {
        _signalsRepository = signalsRepository;
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _issuerRepository = issuerRepository;
        _memoryCache = memoryCache;
        _rankedSecurities =
            rankedSecurities ?? new RankedSecurityDirectory(issuerRepository, holdingRepository);
    }

    /// <summary>The newest closed quarter computed with signals and when; null before the first.</summary>
    public async Task<(DateOnly ReportDate, DateTime ComputedAt)?> LatestQuarter(
        CancellationToken cancellationToken = default
    )
    {
        var state = await _signalsRepository
            .GetSignalQuarters(HolderCostBasisCalculator.FirstVersion)
            .AsNoTracking()
            .Select(state => new { state.ReportDate, state.ComputedAt })
            .FirstOrDefaultAsync(cancellationToken);
        return state == null ? null : (state.ReportDate, state.ComputedAt.GetValueOrDefault());
    }

    /// <summary>The closed quarters computed with signals, newest first.</summary>
    public Task<List<DateOnly>> Quarters(CancellationToken cancellationToken = default) =>
        _signalsRepository
            .GetSignalQuarters(HolderCostBasisCalculator.FirstVersion)
            .AsNoTracking()
            .Select(state => state.ReportDate)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The listing named by <paramref name="requestedTicker"/>: its primary listing reads the
    /// issuer's primary row, a sibling class or ETF series its own.
    /// </summary>
    public async Task<StockHolderSignalsView> Read(
        EquityIssuer stock,
        string requestedTicker,
        int convictionHolders = DefaultConvictionHolders,
        CancellationToken cancellationToken = default
    )
    {
        var listedTicker = SignalsListing(stock, requestedTicker);
        var latest = await LatestQuarter(cancellationToken);
        if (latest == null)
            return new StockHolderSignalsView
            {
                ListedTicker = listedTicker,
                Unavailable =
                    "Holder signals are not computed yet; the 13F holder-intelligence rebuild has not published a quarter with them.",
            };
        var take = Math.Clamp(convictionHolders, 0, MaxConvictionHolders);
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"holdings:holder-signals:{stock.Id}:{listedTicker}:{latest.Value.ReportDate:O}:{latest.Value.ComputedAt.Ticks}:{take}"
        );
        return await _memoryCache.GetOrCreateAsync(
            key,
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                return await Load(
                    stock,
                    listedTicker,
                    latest.Value.ReportDate,
                    take,
                    cancellationToken
                );
            }
        );
    }

    /// <summary>
    /// The primary listings of one closed quarter ranked by <paramref name="sort"/>: only listings
    /// enough filers hold rank, and crowding only those whose share count divides their holders.
    /// Conviction counts filers by the issuer among their ten largest, so it leaves out the trusts
    /// whose count is several funds'. Only what may rank on the market boards today ranks here.
    /// </summary>
    public async Task<List<StockSignalsRankingRow>> RankQuarter(
        DateOnly reportDate,
        StockSignalsSort sort,
        CancellationToken cancellationToken = default
    )
    {
        var ranked = await LoadRanking(reportDate, sort, cancellationToken);
        // Checked apart from the cached order, which a change of the directory does not move.
        var current = await _rankedSecurities.Current(
            ranked.Select(row => row.Security),
            cancellationToken
        );
        return ranked.Where(row => current.Contains(row.Security)).ToList();
    }

    private async Task<List<StockSignalsRankingRow>> LoadRanking(
        DateOnly reportDate,
        StockSignalsSort sort,
        CancellationToken cancellationToken
    )
    {
        var signalsComputedAt = await _signalsRepository
            .GetSignalQuarters(HolderCostBasisCalculator.FirstVersion)
            .AsNoTracking()
            .Where(state => state.ReportDate == reportDate)
            .Select(state => state.ComputedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (signalsComputedAt == null)
            return [];
        MarketRankingVersion rankingVersion = null;
        if (sort == StockSignalsSort.Conviction)
        {
            // This order also reads the quarter's ranking rows, which are rebuilt on their own.
            var ranking = await _holdingRepository.GetMarketRankingState(
                reportDate,
                previous: null,
                combined: false,
                cancellationToken
            );
            if (!ranking.CanCache)
                return await BuildRanking(reportDate, sort, cancellationToken);
            rankingVersion = ranking.Version;
        }
        return await _memoryCache.GetOrCreateAsync(
            (nameof(RankQuarter), reportDate, sort, signalsComputedAt, rankingVersion),
            entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                return BuildRanking(reportDate, sort, cancellationToken);
            }
        );
    }

    private async Task<List<StockSignalsRankingRow>> BuildRanking(
        DateOnly reportDate,
        StockSignalsSort sort,
        CancellationToken cancellationToken
    )
    {
        var rows = await _signalsRepository
            .GetPrimaryListings(reportDate)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var ranked = sort switch
        {
            StockSignalsSort.Crowding => rows.Where(row =>
                    StockHolderSignalsMath.RankedCrowding(row) != null
                )
                .OrderByDescending(row => StockHolderSignalsMath.RankedCrowding(row))
                .ThenByDescending(row => row.Value)
                .ThenBy(row => row.EquityIssuerId)
                .ToList(),
            _ => rows.Where(StockHolderSignalsCalculator.Ranks)
                .OrderByDescending(row => row.ConvictionHolders)
                .ThenByDescending(row => row.Value)
                .ThenBy(row => row.EquityIssuerId)
                .ToList(),
        };
        var names = await IssuerNames(
            ranked.Select(row => row.EquityIssuerId).ToList(),
            cancellationToken
        );
        var leftOut =
            sort == StockSignalsSort.Conviction
                ? await TrustsOfSeveralLines(reportDate, cancellationToken)
                : new HashSet<Guid>();
        return ranked
            .Where(row =>
                names.ContainsKey(row.EquityIssuerId) && !leftOut.Contains(row.EquityIssuerId)
            )
            .Select(row => new StockSignalsRankingRow(
                row,
                names[row.EquityIssuerId].Ticker,
                names[row.EquityIssuerId].Name,
                names[row.EquityIssuerId].ProductListingId
            ))
            .ToList();
    }

    // The fund issuers with more than one ranked line, whose conviction count belongs to none of
    // them. A company stays whatever its listed notes are worth: what it is decides, not the value.
    // The quarter's own rows count, ended funds included, since their holders are in the count; for
    // a quarter nobody ranked yet, the lines the issuer has ever listed do.
    private async Task<IReadOnlySet<Guid>> TrustsOfSeveralLines(
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var ranked = _holdingRepository
            .Get13FRankingRows(reportDate, combined: false)
            .Select(row => row.EquityIssuerId);
        var lines = await ranked.AnyAsync(cancellationToken)
            ? ranked
            : _issuerRepository
                .GetSecurities()
                .Where(security =>
                    security.Listings.Any(listing => listing.MarketCountryCode == "US")
                )
                .Select(security => security.EquityIssuerId);
        var severalLines = await lines
            .GroupBy(issuerId => issuerId)
            .Where(issuer => issuer.Count() > 1)
            .Select(issuer => issuer.Key)
            .ToListAsync(cancellationToken);
        return await _rankedSecurities.FundIssuers(severalLines, cancellationToken);
    }

    /// <summary>The signal row key of a requested ticker: null for the primary listing.</summary>
    public static string SignalsListing(EquityIssuer stock, string requestedTicker)
    {
        var listed = SecondaryTickerPolicy.ResolveListedTicker(stock, requestedTicker);
        return
            listed == null
            || string.Equals(
                listed,
                UsEquityDirectory.MainLine(stock)?.Ticker,
                StringComparison.Ordinal
            )
            ? null
            : listed;
    }

    private async Task<StockHolderSignalsView> Load(
        EquityIssuer stock,
        string listedTicker,
        DateOnly latest,
        int convictionHolders,
        CancellationToken cancellationToken
    )
    {
        var rows = await _signalsRepository
            .GetByListing(stock.Id, listedTicker)
            .AsNoTracking()
            .Where(row => row.ReportDate <= latest)
            .OrderByDescending(row => row.ReportDate)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0 || rows[0].ReportDate != latest)
            return new StockHolderSignalsView
            {
                ListedTicker = listedTicker,
                LatestQuarter = latest,
                Unavailable =
                    $"No 13F filer reported holding this listing for {latest:yyyy-MM-dd}, the newest quarter with holder signals.",
            };
        var current = rows[0];
        var previous =
            rows.Count > 1
            && rows[1].ReportDate == HoldingsCorpusCoverage.PreviousQuarterEnd(current.ReportDate)
                ? rows[1]
                : null;

        // Peers are measured per company, so every class of an operating company shares them; an
        // exchange-traded listing is a fund and has none.
        DateOnly? peersAsOf = null;
        List<StockQuarterlyHolderOverlap> peerRows = [];
        if (
            listedTicker == null
            || !SecondaryTickerPolicy.IsExchangeTradedListing(stock, listedTicker)
        )
        {
            peersAsOf = await _signalsRepository
                .GetOverlap(stock.Id, null)
                .AsNoTracking()
                .Where(row => row.ReportDate <= latest)
                .MaxAsync(row => (DateOnly?)row.ReportDate, cancellationToken);
            if (peersAsOf is { } overlapDate)
            {
                peerRows = await _signalsRepository
                    .GetOverlap(stock.Id, null)
                    .AsNoTracking()
                    .Where(row => row.ReportDate == overlapDate)
                    .OrderBy(row => row.Rank)
                    .ToListAsync(cancellationToken);
            }
        }
        var names = await IssuerNames(
            peerRows.Select(row => row.PeerEquityIssuerId).Distinct().ToList(),
            cancellationToken
        );
        var peers = peerRows
            .Where(row => names.ContainsKey(row.PeerEquityIssuerId))
            .Select(row => new StockOverlapPeer(
                row.Rank,
                row.PeerEquityIssuerId,
                names[row.PeerEquityIssuerId].Ticker,
                names[row.PeerEquityIssuerId].Name,
                row.SharedHolders,
                row.Similarity
            ))
            .ToList();

        var countsOnce = await _signalsRepository
            .GetSignalQuarters(StockHolderSignalsCalculator.OneHoldingVersion)
            .AnyAsync(state => state.ReportDate == latest, cancellationToken);

        return new StockHolderSignalsView
        {
            ListedTicker = listedTicker,
            LatestQuarter = latest,
            Current = current,
            Previous = previous,
            CountsInsiderHoldingsOnce = countsOnce,
            PeersAsOf = peersAsOf,
            Peers = peers,
            ConvictionHolders =
                convictionHolders > 0
                    ? await ConvictionHolders(
                        stock,
                        listedTicker,
                        current.ReportDate,
                        convictionHolders,
                        cancellationToken
                    )
                    : [],
        };
    }

    // The listing's 13F filers by the listing's weight in their valued books that quarter.
    private async Task<List<StockConvictionHolder>> ConvictionHolders(
        EquityIssuer stock,
        string listedTicker,
        DateOnly reportDate,
        int take,
        CancellationToken cancellationToken
    )
    {
        var positions = await _holdingRepository
            .Get13FListingValuesAt([stock.Id], reportDate)
            .AsNoTracking()
            .Where(row =>
                listedTicker == null ? row.ListedTicker == null : row.ListedTicker == listedTicker
            )
            .ToListAsync(cancellationToken);
        if (positions.Count == 0)
            return [];
        var holderIds = positions.Select(row => row.InstitutionalHolderId).Distinct().ToList();
        var books = await HolderQuarterlyMetricsCache.LoadQuarter(
            _holderRepository,
            _memoryCache,
            holderIds,
            reportDate,
            cancellationToken
        );
        // A book smaller than one of its own positions is incomplete, and a weight above 100% would
        // rank first; such a holder has no weight to rank by.
        var ranked = positions
            .Where(row =>
                row.Value > 0
                && books.TryGetValue(row.InstitutionalHolderId, out var book)
                && book.EquityAum > 0
                && row.Value <= book.EquityAum
            )
            .Select(row =>
                (Row: row, Weight: (decimal)row.Value / books[row.InstitutionalHolderId].EquityAum)
            )
            .OrderByDescending(pair => pair.Weight)
            .ThenByDescending(pair => pair.Row.Value)
            .ThenBy(pair => pair.Row.InstitutionalHolderId)
            .Take(take)
            .ToList();
        var rankedIds = ranked.Select(pair => pair.Row.InstitutionalHolderId).ToList();
        var holders = await _holderRepository
            .GetAll()
            .AsNoTracking()
            .Where(holder => rankedIds.Contains(holder.Id))
            .Select(holder => new
            {
                holder.Id,
                holder.Cik,
                holder.Name,
            })
            .ToDictionaryAsync(holder => holder.Id, cancellationToken);
        var types = await _holderRepository.GetEntityTypes(rankedIds, cancellationToken);
        return ranked
            .Where(pair => holders.ContainsKey(pair.Row.InstitutionalHolderId))
            .Select(pair =>
            {
                var holder = holders[pair.Row.InstitutionalHolderId];
                var book = books[pair.Row.InstitutionalHolderId];
                return new StockConvictionHolder
                {
                    HolderId = holder.Id,
                    Cik = holder.Cik,
                    Name = holder.Name,
                    Shares = pair.Row.Shares,
                    Value = pair.Row.Value,
                    Weight = pair.Weight,
                    EquityAum = book.EquityAum,
                    StyleBand = book.StyleBand,
                    EntityType = types.TryGetValue(holder.Id, out var type) ? type : null,
                };
            })
            .ToList();
    }

    // ProductListingId is the main line where that is an exchange-traded product.
    internal async Task<
        Dictionary<Guid, (string Ticker, string Name, Guid? SectorId, Guid? ProductListingId)>
    > IssuerNames(IReadOnlyCollection<Guid> issuerIds, CancellationToken cancellationToken)
    {
        var names = new Dictionary<Guid, (string, string, Guid?, Guid?)>();
        foreach (var chunk in issuerIds.Chunk(5_000))
        {
            var rows = await _issuerRepository
                .GetAll()
                .AsNoTracking()
                .Where(issuer => chunk.Contains(issuer.Id))
                .Select(issuer => new NamedIssuer
                {
                    Id = issuer.Id,
                    Name = issuer.Name,
                    Ticker = UsEquityDirectory.MainLine(issuer).Ticker,
                    SectorId = issuer.Industry.SectorId,
                    MainLineId = UsEquityDirectory.MainLine(issuer).Id,
                    IsProduct =
                        UsEquityDirectory.MainLine(issuer).IsReferenceListed
                        || UsEquityDirectory.MainLine(issuer).WasReferenceListed,
                })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
                names[row.Id] = (
                    row.Ticker,
                    row.Name,
                    row.SectorId,
                    row.IsProduct ? row.MainLineId : null
                );
        }
        return names;
    }

    private sealed class NamedIssuer
    {
        public Guid Id { get; init; }
        public string Name { get; init; }
        public string Ticker { get; init; }
        public Guid? SectorId { get; init; }
        public Guid? MainLineId { get; init; }
        public bool IsProduct { get; init; }
    }
}
