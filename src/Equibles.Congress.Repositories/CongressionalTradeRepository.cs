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
        // Trades are stored without class separators: BRK-B is filed as BRKB.
        var filedTicker = TickerNormalizer.NormalizeIdentity(listedTicker);
        return GetAll()
            .Where(t =>
                t.EquityIssuerId == stock.Id
                && (t.FiledTicker == filedTicker || (isPrimary && t.FiledTicker == ""))
            );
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
        var filedTicker = TickerNormalizer.NormalizeIdentity(line.Ticker);
        return days.OwnAlone(
            trades.Where(t =>
                t.EquityIssuerId == stock.Id
                && (t.FiledTicker == filedTicker || (isMain && t.FiledTicker == ""))
            ),
            t => t.TransactionDate
        );
    }

    public IQueryable<CongressionalTrade> GetByMember(CongressMember member)
    {
        return GetAll().Where(t => t.CongressMemberId == member.Id);
    }
}
