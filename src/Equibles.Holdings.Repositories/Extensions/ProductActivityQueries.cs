using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories.Extensions;

public static class ProductActivityQueries
{
    /// <summary>
    /// Quarter-over-quarter 13F value and filer counts of every ranked security of the issuers
    /// that have an exchange-traded product; an issuer without one ranks by its issuer row. The
    /// figures follow the issuer aggregates of the same lane (GetQuarterlyActivity and
    /// GetQuarterlyActivityCombined, with their churn), one security at a time.
    /// </summary>
    public static async Task<ProductActivitySet> LoadProductActivity(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        bool combined,
        CancellationToken cancellationToken
    )
    {
        var listings = await dbContext.LoadProductListings(cancellationToken);
        var issuerIds = listings.Select(listing => listing.EquityIssuerId).ToHashSet();
        var symbols = listings
            .Select(listing => (listing.EquityIssuerId, listing.Ticker))
            .ToHashSet();
        if (listings.Count == 0)
            return new([], issuerIds, symbols, new Dictionary<(Guid, string), int>());

        // The listing that names a product, one per security and symbol: a security that moved
        // between exchanges is still one fund.
        var products = listings
            .GroupBy(listing => (listing.EquityIssuerId, listing.Ticker, listing.EquitySecurityId))
            .ToDictionary(
                product => product.Key,
                product =>
                    product
                        .OrderByDescending(listing => listing.Active)
                        .ThenBy(listing => listing.Id)
                        .First()
                        .Id
            );
        var reused = await ReusedListingSymbols.Load(dbContext, issuerIds, cancellationToken);
        var reusedSymbols = symbols
            .Where(symbol => reused.Contains(symbol.EquityIssuerId, symbol.Ticker))
            .ToHashSet();
        var ordinary = products
            .Where(product =>
                !reusedSymbols.Contains((product.Key.EquityIssuerId, product.Key.Ticker))
            )
            .ToDictionary(
                product => (product.Key.EquityIssuerId, product.Key.Ticker),
                product => product.Value
            );
        // The issuers whose other lines hold a reused symbol too, so only the positions tell which.
        var mixedIssuerIds = reusedSymbols
            .Where(symbol =>
                reused
                    .SecurityIds(symbol.EquityIssuerId, symbol.Ticker)
                    .Any(security =>
                        !products.ContainsKey((symbol.EquityIssuerId, symbol.Ticker, security))
                    )
            )
            .Select(symbol => symbol.EquityIssuerId)
            .ToHashSet();

        var rows = await dbContext
            .GetProductActivity(
                current,
                previous,
                combined,
                issuerIds.ToArray(),
                Keys(ordinary.Keys),
                Keys(reusedSymbols)
            )
            .ToListAsync(cancellationToken);
        rows.RemoveAll(row =>
            row.ProductTicker == null && mixedIssuerIds.Contains(row.EquityIssuerId)
        );
        foreach (var security in rows.Where(row => row.ProductTicker != null))
            security.EquityListingId = ordinary[(security.EquityIssuerId, security.ProductTicker)];

        var unresolved = new Dictionary<(Guid, string), int>();
        if (reusedSymbols.Count > 0)
        {
            var positions = await dbContext.LoadReusedSymbolPositions(
                current,
                previous,
                reusedSymbols,
                mixedIssuerIds,
                ordinary.Keys.Where(symbol => mixedIssuerIds.Contains(symbol.EquityIssuerId)),
                cancellationToken
            );
            var splits = combined
                ? (
                    await StockSplitQueries
                        .ForIssuers(
                            dbContext,
                            reusedSymbols.Select(symbol => symbol.EquityIssuerId).Distinct()
                        )
                        .AsNoTracking()
                        .ToListAsync(cancellationToken)
                ).ToLookup(split => split.EquityIssuerId)
                : null;
            rows.AddRange(
                RankReusedSymbols(
                    positions,
                    reused,
                    products,
                    splits,
                    current,
                    previous,
                    combined,
                    unresolved
                )
            );
        }
        return new(rows, issuerIds, symbols, unresolved);
    }

    /// <summary>
    /// The US listings that rank on their own: every line the reference directory has listed as an
    /// exchange-traded product, retired ones included, and every line of an issuer whose main US
    /// line is one, since a fund trust has no company stock for a closed fund to rank with.
    /// </summary>
    public static IQueryable<EquityListing> ProductListings(this DbContext dbContext) =>
        from listing in dbContext.Set<EquityListing>()
        join security in dbContext.Set<EquitySecurity>()
            on listing.EquitySecurityId equals security.Id
        where
            listing.MarketCountryCode == "US"
            && (
                listing.IsReferenceListed
                || listing.WasReferenceListed
                || UsEquityDirectory.MainLine(security.Issuer).IsReferenceListed
                || UsEquityDirectory.MainLine(security.Issuer).WasReferenceListed
            )
        select listing;

    private static Task<List<ProductListing>> LoadProductListings(
        this DbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        dbContext
            .ProductListings()
            .Select(listing => new ProductListing(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.EquitySecurityId,
                listing.Ticker,
                listing.Active
            ))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The product symbols as <see cref="ProductActivitySet.Symbols"/> states them.
    /// </summary>
    internal static async Task<HashSet<(Guid EquityIssuerId, string Ticker)>> LoadProductSymbols(
        this DbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        (
            await dbContext
                .ProductListings()
                .Select(listing => new { listing.Security.EquityIssuerId, listing.Ticker })
                .ToListAsync(cancellationToken)
        )
            .Select(symbol => (symbol.EquityIssuerId, symbol.Ticker))
            .ToHashSet();

    private static string[] Keys(IEnumerable<(Guid EquityIssuerId, string Ticker)> symbols) =>
        symbols.Select(symbol => symbol.EquityIssuerId + symbol.Ticker).ToArray();

    private static IQueryable<InstitutionalHolding> RankedPositions(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        Guid[] issuerIds
    ) =>
        dbContext
            .Set<InstitutionalHolding>()
            .TagWithCallSite()
            .Where(holding =>
                (holding.ReportDate == current || holding.ReportDate == previous)
                && holding.FilingType == FilingType.Form13F
                && EF.Parameter(issuerIds).Contains(holding.EquityIssuerId)
                && UsEquityDirectory.MainLine(holding.Issuer).Active
            );

    // The rows collapse to one per filer and security first, so every count is a plain count and
    // the filer sets are probed once per filer, not once per position. A product symbol is probed
    // as one value, issuer and ticker together: joined on the pair, the planner merged on the
    // issuer alone and compared every position of a fund trust with each of its hundreds of funds.
    // The symbols are a subquery, which PostgreSQL hashes; as an array parameter it walked the
    // thousands of symbols for every position. A reused symbol names no one security, so its
    // positions are left to RankReusedSymbols.
    private static IQueryable<ProductActivity> GetProductActivity(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        bool combined,
        Guid[] issuerIds,
        string[] productSymbols,
        string[] reusedSymbols
    )
    {
        var symbols = dbContext.Database.SqlQuery<string>(
            $"""SELECT unnest({productSymbols}) AS "Value" """
        );
        var filedCurrent = dbContext.Filed13FHolderIds(current);
        var filedPrevious = dbContext.Filed13FHolderIds(previous);
        var comparedCurrent = dbContext.Compared13FHolderIds(current, previous);
        var comparedPrevious = dbContext.Compared13FHolderIds(previous, current);
        var movedPredecessors = dbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);

        var legs =
            from holding in dbContext.RankedPositions(current, previous, issuerIds).AsActivityLegs()
            join issuer in dbContext.Set<EquityIssuer>() on holding.EquityIssuerId equals issuer.Id
            select new
            {
                Holding = holding,
                Ticker = holding.ListedTicker ?? UsEquityDirectory.MainLine(issuer).Ticker,
            };
        if (reusedSymbols.Length > 0)
            legs = legs.Where(leg =>
                !reusedSymbols.Contains(leg.Holding.EquityIssuerId.ToString() + leg.Ticker)
            );

        var positions =
            from leg in legs
            group leg.Holding by new
            {
                leg.Holding.EquityIssuerId,
                ProductTicker = symbols.Contains(leg.Holding.EquityIssuerId.ToString() + leg.Ticker)
                    ? leg.Ticker
                    : null,
                leg.Holding.InstitutionalHolderId,
            } into filer
            select new
            {
                filer.Key.EquityIssuerId,
                filer.Key.ProductTicker,
                filer.Key.InstitutionalHolderId,
                CurrentValue = filer.Sum(leg => leg.ReportDate == current ? leg.Value : 0L),
                PreviousValue = filer.Sum(leg => leg.ReportDate == previous ? leg.Value : 0L),
                HasCurrent = filer.Max(leg => leg.ReportDate == current ? 1 : 0),
                HasPrevious = filer.Max(leg => leg.ReportDate == previous ? 1 : 0),
            };

        return positions
            .Select(position => new FilerPosition
            {
                EquityIssuerId = position.EquityIssuerId,
                ProductTicker = position.ProductTicker,
                CurrentValue = position.CurrentValue,
                PreviousValue = position.PreviousValue,
                HasCurrent = position.HasCurrent == 1,
                HasPrevious = position.HasPrevious == 1,
                FiledCurrent = filedCurrent.Contains(position.InstitutionalHolderId),
                FiledPrevious = filedPrevious.Contains(position.InstitutionalHolderId),
                ComparedCurrent = comparedCurrent.Contains(position.InstitutionalHolderId),
                ComparedPrevious = comparedPrevious.Contains(position.InstitutionalHolderId),
                MovedPredecessor = movedPredecessors.Contains(position.InstitutionalHolderId),
                UnresolvedCurrent = false,
                UnresolvedPrevious = false,
            })
            .SumSecurities(combined);
    }

    // One rule for every ranked security, run by the database over the ordinary symbols and in
    // memory over the reused ones. A filer whose position in the other quarter nothing settles is
    // compared with nothing: it may have held this very security, so it neither entered nor left.
    private static IQueryable<ProductActivity> SumSecurities(
        this IQueryable<FilerPosition> positions,
        bool combined
    ) =>
        positions
            .GroupBy(position => new { position.EquityIssuerId, position.ProductTicker })
            .Select(security => new ProductActivity
            {
                EquityIssuerId = security.Key.EquityIssuerId,
                ProductTicker = security.Key.ProductTicker,
                // The open window carries a filer that has not filed yet at its prior position.
                CurrentValue = security.Sum(p =>
                    p.CurrentValue + (combined && !p.FiledCurrent ? p.PreviousValue : 0L)
                ),
                PreviousValue = security.Sum(p => p.PreviousValue),
                UnmatchedCurrentValue = security.Sum(p =>
                    (p.ComparedCurrent && !p.UnresolvedPrevious ? 0L : p.CurrentValue)
                    + (combined && !p.FiledCurrent && p.MovedPredecessor ? p.PreviousValue : 0L)
                ),
                UnmatchedPreviousValue = security.Sum(p =>
                    (combined || p.ComparedPrevious) && !p.UnresolvedCurrent ? 0L : p.PreviousValue
                ),
                CurrentFilerCount = security.Count(p =>
                    p.HasCurrent || (combined && p.HasPrevious && !p.FiledCurrent)
                ),
                PreviousFilerCount = security.Count(p => p.HasPrevious),
                NewFilerCount = security.Count(p =>
                    p.HasCurrent && !p.HasPrevious && p.FiledPrevious && !p.UnresolvedPrevious
                ),
                SoldOutFilerCount = security.Count(p =>
                    p.HasPrevious && !p.HasCurrent && p.FiledCurrent && !p.UnresolvedCurrent
                ),
            });

    // The positions under reused symbols, and the other lines of the issuers where such a symbol
    // was also a line that is no product: few, so they are read one by one.
    private static Task<List<ReusedSymbolPosition>> LoadReusedSymbolPositions(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        IReadOnlyCollection<(Guid EquityIssuerId, string Ticker)> reusedSymbols,
        IReadOnlyCollection<Guid> mixedIssuerIds,
        IEnumerable<(Guid EquityIssuerId, string Ticker)> mixedIssuerProducts,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = reusedSymbols.Select(symbol => symbol.EquityIssuerId).Distinct().ToArray();
        var reusedKeys = Keys(reusedSymbols);
        var productKeys = Keys(mixedIssuerProducts);
        var filedCurrent = dbContext.Filed13FHolderIds(current);
        var filedPrevious = dbContext.Filed13FHolderIds(previous);
        var comparedCurrent = dbContext.Compared13FHolderIds(current, previous);
        var comparedPrevious = dbContext.Compared13FHolderIds(previous, current);
        var movedPredecessors = dbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);
        return (
            from holding in dbContext.RankedPositions(current, previous, issuerIds).AsActivityLegs()
            join issuer in dbContext.Set<EquityIssuer>() on holding.EquityIssuerId equals issuer.Id
            let ticker = holding.ListedTicker ?? UsEquityDirectory.MainLine(issuer).Ticker
            let key = holding.EquityIssuerId.ToString() + ticker
            where
                reusedKeys.Contains(key)
                || (mixedIssuerIds.Contains(holding.EquityIssuerId) && !productKeys.Contains(key))
            select new ReusedSymbolPosition
            {
                EquityIssuerId = holding.EquityIssuerId,
                InstitutionalHolderId = holding.InstitutionalHolderId,
                PrimaryTicker = UsEquityDirectory.MainLine(issuer).Ticker,
                Ticker = ticker,
                Cusip = holding.Cusip,
                IsCurrent = holding.ReportDate == current,
                Shares = holding.Shares,
                Value = holding.Value,
                FiledCurrent = filedCurrent.Contains(holding.InstitutionalHolderId),
                FiledPrevious = filedPrevious.Contains(holding.InstitutionalHolderId),
                ComparedCurrent = comparedCurrent.Contains(holding.InstitutionalHolderId),
                ComparedPrevious = comparedPrevious.Contains(holding.InstitutionalHolderId),
                MovedPredecessor = movedPredecessors.Contains(holding.InstitutionalHolderId),
            }
        ).ToListAsync(cancellationToken);
    }

    private static List<ProductActivity> RankReusedSymbols(
        List<ReusedSymbolPosition> positions,
        ReusedListingSymbols reused,
        IReadOnlyDictionary<(Guid, string, Guid), Guid> products,
        ILookup<Guid, StockSplit> splits,
        DateOnly current,
        DateOnly previous,
        bool combined,
        Dictionary<(Guid, string), int> unresolved
    )
    {
        // A null listing is one of the issuer's other lines.
        Guid? ListingOf(Guid issuerId, string ticker, Guid securityId) =>
            products.TryGetValue((issuerId, ticker, securityId), out var listingId)
                ? listingId
                : null;

        var settled =
            new List<(ReusedSymbolPosition Position, Guid? SecurityId, Guid? ListingId)>();
        // Every security that may have been behind an unsettled position, by its filer and quarter.
        var mayHaveHeld =
            new HashSet<(Guid IssuerId, Guid? ListingId, Guid HolderId, bool IsCurrent)>();
        foreach (var position in positions)
        {
            var (issuerId, ticker) = (position.EquityIssuerId, position.Ticker);
            if (!reused.Contains(issuerId, ticker))
            {
                settled.Add((position, null, null));
                continue;
            }
            var securityId = reused.SecurityOf(
                issuerId,
                ticker,
                position.Cusip,
                position.IsCurrent ? current : previous
            );
            if (securityId is { } known)
            {
                settled.Add((position, known, ListingOf(issuerId, ticker, known)));
                continue;
            }
            unresolved[(issuerId, ticker)] = unresolved.GetValueOrDefault((issuerId, ticker)) + 1;
            foreach (var security in reused.SecurityIds(issuerId, ticker))
                mayHaveHeld.Add(
                    (
                        issuerId,
                        ListingOf(issuerId, ticker, security),
                        position.InstitutionalHolderId,
                        position.IsCurrent
                    )
                );
        }

        var rows = new List<ProductActivity>();
        foreach (
            var security in settled.GroupBy(row => (row.Position.EquityIssuerId, row.ListingId))
        )
        {
            var (issuerId, listingId) = security.Key;
            var productTicker = listingId == null ? null : security.First().Position.Ticker;
            bool Unresolved(ReusedSymbolPosition position, bool isCurrent) =>
                mayHaveHeld.Contains(
                    (issuerId, listingId, position.InstitutionalHolderId, isCurrent)
                );

            var row = security
                .GroupBy(entry => entry.Position.InstitutionalHolderId)
                .Select(filer =>
                {
                    var any = filer.First().Position;
                    return new FilerPosition
                    {
                        EquityIssuerId = issuerId,
                        ProductTicker = productTicker,
                        CurrentValue = filer
                            .Where(entry => entry.Position.IsCurrent)
                            .Sum(entry => entry.Position.Value),
                        PreviousValue = filer
                            .Where(entry => !entry.Position.IsCurrent)
                            .Sum(entry => entry.Position.Value),
                        HasCurrent = filer.Any(entry => entry.Position.IsCurrent),
                        HasPrevious = filer.Any(entry => !entry.Position.IsCurrent),
                        FiledCurrent = any.FiledCurrent,
                        FiledPrevious = any.FiledPrevious,
                        ComparedCurrent = any.ComparedCurrent,
                        ComparedPrevious = any.ComparedPrevious,
                        MovedPredecessor = any.MovedPredecessor,
                        UnresolvedCurrent = Unresolved(any, isCurrent: true),
                        UnresolvedPrevious = Unresolved(any, isCurrent: false),
                    };
                })
                .AsQueryable()
                .SumSecurities(combined)
                .Single();
            row.EquityListingId = listingId;

            var filed = security
                .Select(entry => entry.Position)
                .Where(position => position.IsCurrent)
                .ToList();
            var before = security
                .Select(entry => entry.Position)
                .Where(position => !position.IsCurrent)
                .ToList();
            // Restated one security and symbol at a time, as the listing rows restate them.
            var carried = combined
                ? security
                    .Where(entry => !entry.Position.IsCurrent && !entry.Position.FiledCurrent)
                    .GroupBy(entry =>
                        (entry.SecurityId, entry.Position.Ticker, entry.Position.PrimaryTicker)
                    )
                    .Select(line =>
                    {
                        var scoped = reused.ShareCountSplits(
                            splits[issuerId].ToList(),
                            issuerId,
                            line.Key.PrimaryTicker,
                            line.Key.Ticker,
                            line.Key.SecurityId
                        );
                        long Restate(IEnumerable<ReusedSymbolPosition> held) =>
                            InstitutionalHoldingRepository.RestateShareCountBetween(
                                held.Sum(position => position.Shares),
                                previous,
                                current,
                                scoped
                            );
                        var held = line.Select(entry => entry.Position).ToList();
                        return (
                            Shares: Restate(held),
                            Unmatched: Restate(held.Where(position => position.MovedPredecessor))
                        );
                    })
                    .ToList()
                : [];
            row.Shares = new ProductShares(
                Current: filed.Sum(position => position.Shares) + carried.Sum(line => line.Shares),
                Previous: before.Sum(position => position.Shares),
                UnmatchedCurrent: filed
                    .Where(position =>
                        !position.ComparedCurrent || Unresolved(position, isCurrent: false)
                    )
                    .Sum(position => position.Shares) + carried.Sum(line => line.Unmatched),
                UnmatchedPrevious: before
                    .Where(position =>
                        (!combined && !position.ComparedPrevious)
                        || Unresolved(position, isCurrent: true)
                    )
                    .Sum(position => position.Shares)
            );
            rows.Add(row);
        }
        return rows;
    }

    private record ProductListing(
        Guid Id,
        Guid EquityIssuerId,
        Guid EquitySecurityId,
        string Ticker,
        bool Active
    );

    // One filer's positions in one ranked security over the two quarters.
    private class FilerPosition
    {
        public Guid EquityIssuerId { get; set; }
        public string ProductTicker { get; set; }
        public long CurrentValue { get; set; }
        public long PreviousValue { get; set; }
        public bool HasCurrent { get; set; }
        public bool HasPrevious { get; set; }
        public bool FiledCurrent { get; set; }
        public bool FiledPrevious { get; set; }
        public bool ComparedCurrent { get; set; }
        public bool ComparedPrevious { get; set; }
        public bool MovedPredecessor { get; set; }

        // The filer has a position that quarter that may be in this security, and nothing says so.
        public bool UnresolvedCurrent { get; set; }
        public bool UnresolvedPrevious { get; set; }
    }

    private class ReusedSymbolPosition
    {
        public Guid EquityIssuerId { get; set; }
        public Guid InstitutionalHolderId { get; set; }
        public string PrimaryTicker { get; set; }
        public string Ticker { get; set; }
        public string Cusip { get; set; }
        public bool IsCurrent { get; set; }
        public long Shares { get; set; }
        public long Value { get; set; }
        public bool FiledCurrent { get; set; }
        public bool FiledPrevious { get; set; }
        public bool ComparedCurrent { get; set; }
        public bool ComparedPrevious { get; set; }
        public bool MovedPredecessor { get; set; }
    }
}
