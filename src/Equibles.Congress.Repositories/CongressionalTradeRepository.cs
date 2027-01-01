using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Congress.Data.Models;
using Equibles.Data;

namespace Equibles.Congress.Repositories;

public class CongressionalTradeRepository : BaseRepository<CongressionalTrade>
{
    public CongressionalTradeRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CongressionalTrade> GetByStock(EquityIssuer stock)
    {
        return GetAll().Where(t => t.EquityIssuerId == stock.Id);
    }

    public IQueryable<CongressionalTrade> GetByListing(EquityIssuer stock, string listedTicker)
    {
        var isPrimary = string.Equals(
            listedTicker,
            UsEquityDirectory.MainLine(stock).Ticker,
            StringComparison.OrdinalIgnoreCase
        );
        return FiledUnder(GetAll(), stock, listedTicker, isPrimary);
    }

    public IQueryable<CongressionalTrade> GetByStock(EquityIssuer stock, DateOnly from, DateOnly to)
    {
        return GetAll()
            .Where(t =>
                t.EquityIssuerId == stock.Id && t.TransactionDate >= from && t.TransactionDate <= to
            );
    }

    public IQueryable<CongressionalTrade> GetByListing(
        EquityIssuer stock,
        string listedTicker,
        DateOnly from,
        DateOnly to
    ) =>
        GetByListing(stock, listedTicker)
            .Where(t => t.TransactionDate >= from && t.TransactionDate <= to);

    /// <summary>
    /// The trades of one exact US line. A trade states its company, the filed ticker and the day, never the line, so it is
    /// the line's only on a day the line alone held the ticker: one made in a gap between two listings is neither's. A
    /// blank filed ticker is the company's main line, as in <see cref="GetByListing(EquityIssuer, string)"/>.
    /// </summary>
    public static IQueryable<CongressionalTrade> OfLine(
        IQueryable<CongressionalTrade> trades,
        EquityIssuer stock,
        EquityListing line,
        UsListingDays days
    )
    {
        var isMain = UsEquityDirectory.MainLine(stock)?.Id == line.Id;
        return days.OwnAlone(
            FiledUnder(trades, stock, line.Ticker, isMain),
            t => t.TransactionDate
        );
    }

    // Trades are stored without class separators, so BRK-B is on record as BRKB. That form names the line unless another
    // US line of the company that trades is spelled differently and shares it; the exact spelling decides then. An ended
    // duplicate never counts: BRKB stands ended beside BRK-B. The database reads the company's lines, because the caller's
    // issuer may not have them loaded. Its Replace chain is TickerNormalizer.NormalizeIdentity for a listed symbol.
    private static IQueryable<CongressionalTrade> FiledUnder(
        IQueryable<CongressionalTrade> trades,
        EquityIssuer stock,
        string ticker,
        bool isMain
    )
    {
        var spelling = ticker?.ToUpperInvariant();
        var identity = TickerNormalizer.NormalizeIdentity(ticker);
        return trades.Where(t =>
            t.EquityIssuerId == stock.Id
            && (
                t.FiledTicker == ticker
                || (isMain && t.FiledTicker == "")
                || (
                    t.FiledTicker == identity
                    && !t
                        .Issuer.Securities.SelectMany(security => security.Listings)
                        .Any(line =>
                            line.Active
                            && line.MarketCountryCode == "US"
                            && line.Ticker.ToUpper() != spelling
                            && line.Ticker.ToUpper().Replace(".", "").Replace("-", "") == identity
                        )
                )
            )
        );
    }

    public IQueryable<CongressionalTrade> GetByMember(CongressMember member)
    {
        return GetAll().Where(t => t.CongressMemberId == member.Id);
    }
}
