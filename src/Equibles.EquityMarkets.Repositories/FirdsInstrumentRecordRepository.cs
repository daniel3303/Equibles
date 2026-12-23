using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.Repositories;

public class FirdsInstrumentRecordRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<FirdsInstrumentRecord>(dbContext)
{
    public IQueryable<FirdsInstrumentRecord> GetLive(DateTime asOf) =>
        GetAll()
            .Where(row =>
                row.RemovedAt == null && (row.TerminationDate == null || row.TerminationDate > asOf)
            );

    // "authority|venue|relevant venue|class" for every other equity class a market names as its companies' own listed
    // equity (EquityMarket.OtherEquityClasses): a line of the market's own register, on one of its FIRDS venues, that
    // FIRDS homes on the market. No other market can then count the line or home it. A market may name a class another
    // market names too: the venue and its relevant venue still belong to one market.
    private static readonly List<string> OtherEquityLines =
    [
        .. EquityMarketCatalog
            .All.Where(market => market.FirdsAuthority != null)
            .SelectMany(market =>
                from equityClass in market.OtherEquityClasses
                from venue in market.FirdsVenueCodes
                from home in market.HomeVenueCodes
                select $"{market.FirdsAuthority}|{venue}|{home}|{equityClass}"
            ),
    ];

    // Ordinary and preference shares, and a class a market names as its own listed equity where FIRDS homes the line on
    // that market and no register lists a share of the line's issuer under another ISIN; any other receipt,
    // convertible, unit or structured product is not a stock. A line that names no issuer cannot show it is the
    // issuer's only one, and a share row of the line's own ISIN (registers can class one ISIN differently) is no
    // second line.
    public IQueryable<FirdsInstrumentRecord> GetLiveShares(DateTime asOf)
    {
        var live = GetLive(asOf);
        // A local, so the list travels as one array parameter; read from the field it is written into every query that
        // composes this filter, once per use, and planning each of them reads it again.
        var otherEquityLines = OtherEquityLines;
        return live.Where(row =>
            row.Cfi.StartsWith("ES")
            || row.Cfi.StartsWith("EP")
            || otherEquityLines.Contains(
                row.Authority
                    + "|"
                    + row.Mic
                    + "|"
                    + row.RelevantTradingVenue
                    + "|"
                    + row.Cfi.Substring(0, 2)
            )
                && row.Lei != null
                && !live.Any(share =>
                    share.Lei == row.Lei
                    && share.Isin != row.Isin
                    && (share.Cfi.StartsWith("ES") || share.Cfi.StartsWith("EP"))
                )
        );
    }

    // The universe check a directory row must pass: a live share line the market's authority records on one of
    // its venues, the line filed on the relevant venue itself first when there is one.
    public Task<FirdsInstrumentRecord> GetLiveShare(
        string isin,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLiveShares(asOf)
            .Where(row =>
                row.Authority == authority && row.Isin == isin && venueCodes.Contains(row.Mic)
            )
            .OrderBy(row => row.Mic == row.RelevantTradingVenue ? 0 : 1)
            .ThenBy(row => row.Mic)
            .FirstOrDefaultAsync(cancellationToken);

    // The product check a directory row must pass: a live exchange-traded fund (CFI CE) or commodity/note (CFI EY) line
    // the market's authority records on one of its venues. A live debt line (CFI D) answers only when asked for, after any
    // product line, for a row its exchange lists as a commodity or note.
    public Task<FirdsInstrumentRecord> GetLiveProduct(
        string isin,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        bool orDebt = false,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row =>
                (
                    row.Cfi.StartsWith("CE")
                    || row.Cfi.StartsWith("EY")
                    || orDebt && row.Cfi.StartsWith("D")
                )
                && row.Authority == authority
                && row.Isin == isin
                && venueCodes.Contains(row.Mic)
            )
            .OrderBy(row => row.Cfi.StartsWith("D") ? 1 : 0)
            .ThenBy(row => row.Mic)
            .FirstOrDefaultAsync(cancellationToken);

    // The ISINs the register holds on the market's venues without one live line there: terminated, or gone from its
    // newest full set. An ISIN it never recorded is not among them.
    public async Task<HashSet<string>> GetEndedIsins(
        IReadOnlyCollection<string> isins,
        string authority,
        IReadOnlyList<string> venueCodes,
        DateTime asOf,
        CancellationToken cancellationToken = default
    )
    {
        var live = GetLive(asOf)
            .Where(row => row.Authority == authority && venueCodes.Contains(row.Mic));
        return (
            await GetAll()
                .Where(row =>
                    row.Authority == authority
                    && isins.Contains(row.Isin)
                    && venueCodes.Contains(row.Mic)
                    && !live.Any(line => line.Isin == row.Isin)
                )
                .Select(row => row.Isin)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);
    }

    // Every live share line FIRDS holds for one ISIN, across registers, for home decisions that weigh its other venues.
    public Task<List<FirdsInstrumentRecord>> GetLiveShareLines(
        string isin,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) => GetLiveShares(asOf).Where(row => row.Isin == isin).ToListAsync(cancellationToken);

    // The line each of the ISINs' own relevant venue files in one register. That row states the issuer the venue
    // admitted; a row another venue files names whoever reported it, at times the reporting firm itself.
    public Task<List<FirdsInstrumentRecord>> GetRelevantVenueLines(
        string authority,
        IReadOnlyCollection<string> isins,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row =>
                row.Authority == authority
                && isins.Contains(row.Isin)
                && row.Mic == row.RelevantTradingVenue
            )
            .ToListAsync(cancellationToken);

    // The depositary receipts any register names the issuer for.
    public Task<List<string>> GetReceiptIsins(
        string lei,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) =>
        GetLive(asOf)
            .Where(row => row.Lei == lei && row.Cfi.StartsWith("ED"))
            .Select(row => row.Isin)
            .Distinct()
            .ToListAsync(cancellationToken);

    // Live shares homed on the market: by relevant venue, or by the issuer's own request where FIRDS names a relevant
    // venue the issuer never sought (EquityMarketDirectoryGate.IsHomedByIssuerRequest, by the same conditions). It
    // never counts a requested line of a share homed nowhere (EquityMarketDirectoryGate.IsUnhomedRequestedLine), so a
    // market's stored share listings may exceed it by those lines.
    public Task<int> CountHomeShares(
        EquityMarket market,
        DateTime asOf,
        CancellationToken cancellationToken = default
    ) => GetHomeShareIsins(market, asOf).CountAsync(cancellationToken);

    public IQueryable<string> GetHomeShareIsins(EquityMarket market, DateTime asOf)
    {
        var homeVenues = market.HomeVenueCodes;
        var firdsVenues = market.FirdsVenueCodes;
        var outsideFirds = EquityMarketCatalog.IssuingCountriesHomedOutsideFirds;
        var live = GetLiveShares(asOf).Where(row => row.Authority == market.FirdsAuthority);
        var requested = live.Where(row =>
            firdsVenues.Contains(row.Mic)
            && !outsideFirds.Contains(row.Isin.Substring(0, 2))
            && !homeVenues.Contains(row.RelevantTradingVenue)
            && live.Any(line =>
                line.Isin == row.Isin
                && firdsVenues.Contains(line.Mic)
                && line.IssuerRequested == true
            )
            && live.Any(line => line.Isin == row.Isin && line.Mic == row.RelevantTradingVenue)
            && !live.Any(line =>
                line.Isin == row.Isin
                && line.Mic == row.RelevantTradingVenue
                && line.IssuerRequested != false
            )
            && !live.Any(line =>
                line.Isin == row.Isin
                && line.IssuerRequested != false
                && !firdsVenues.Contains(line.Mic)
                && !homeVenues.Contains(line.Mic)
            )
        );
        // Correlated by ISIN, so only the few candidates probe the ISIN index instead of hashing every home set.
        foreach (
            var homedThere in EquityMarketCatalog
                .All.Where(other =>
                    other.Code != market.Code && !other.AwaitsPrices && other.FirdsAuthority != null
                )
                .Select(other => HomeLinesByRelevantVenue(other, asOf))
        )
            requested = requested.Where(row => !homedThere.Any(line => line.Isin == row.Isin));
        return HomeLinesByRelevantVenue(market, asOf)
            .Select(row => row.Isin)
            .Union(requested.Select(row => row.Isin));
    }

    // Live shares whose relevant venue is a home venue. Where the market requires it, the issuer must also have sought
    // (or not denied) a home admission, since venues elsewhere misreport the flag on their own listings.
    private IQueryable<FirdsInstrumentRecord> HomeLinesByRelevantVenue(
        EquityMarket market,
        DateTime asOf
    )
    {
        var authority = market.FirdsAuthority;
        var homeVenues = market.HomeVenueCodes;
        var live = GetLiveShares(asOf).Where(row => row.Authority == authority);
        var home = live.Where(row => homeVenues.Contains(row.RelevantTradingVenue));
        if (market.HomeRequiresIssuerRequest)
            home = home.Where(row =>
                live.Any(line =>
                    line.Isin == row.Isin
                    && homeVenues.Contains(line.Mic)
                    && line.IssuerRequested != false
                )
            );
        return home;
    }

    // The venues holding a row of one product group (CFI CE funds, EY commodities and notes), live or retired.
    public async Task<HashSet<string>> GetProductVenues(
        string authority,
        string cfiGroup,
        CancellationToken cancellationToken = default
    ) =>
        (
            await GetAll()
                .Where(row => row.Authority == authority && row.Cfi.StartsWith(cfiGroup))
                .Select(row => row.Mic)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.Ordinal);

    public Task UpsertRange(
        IEnumerable<FirdsInstrumentRecord> rows,
        CancellationToken cancellationToken = default
    ) =>
        GetDbSet()
            .UpsertRange(rows)
            .On(row => new
            {
                row.Authority,
                row.Isin,
                row.Mic,
            })
            .WhenMatched(
                (existing, fresh) =>
                    new FirdsInstrumentRecord
                    {
                        IssuerRequested = fresh.IssuerRequested,
                        Lei = fresh.Lei,
                        Cfi = fresh.Cfi,
                        Currency = fresh.Currency,
                        FullName = fresh.FullName,
                        ShortName = fresh.ShortName,
                        FirstTradeDate = fresh.FirstTradeDate,
                        TerminationDate = fresh.TerminationDate,
                        RelevantCompetentAuthority = fresh.RelevantCompetentAuthority,
                        RelevantTradingVenue = fresh.RelevantTradingVenue,
                        ObservedAt = fresh.ObservedAt,
                        RemovedAt = fresh.RemovedAt,
                    }
            )
            .RunAsync(cancellationToken);

    // After a complete full set of one CFI category: every row of that category the set did not restate is gone.
    // Another category's rows come from its own full set, so they are never swept here.
    public Task<int> MarkRemovedBefore(
        string authority,
        char category,
        DateTime observedBefore,
        DateTime removedAt,
        CancellationToken cancellationToken = default
    )
    {
        var prefix = category.ToString();
        return GetAll()
            .Where(row =>
                row.Authority == authority
                && row.Cfi.StartsWith(prefix)
                && row.RemovedAt == null
                && row.ObservedAt < observedBefore
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.RemovedAt, removedAt),
                cancellationToken
            );
    }
}
