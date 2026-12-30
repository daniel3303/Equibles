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
        return GetAll()
            .Where(t =>
                t.EquityIssuerId == stock.Id
                && (t.FiledTicker == listedTicker || (isPrimary && t.FiledTicker == ""))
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
    /// The trades of one exact US line. A trade states its company, the filed ticker and the day, never the line, so when
    /// the company listed the same ticker more than once the day decides: a line has the trades after the one before it
    /// ended and up to its own end. A blank filed ticker is the company's main line, as in
    /// <see cref="GetByListing(EquityIssuer, string)"/>. Nothing is attributed where the recorded ends cannot tell the
    /// lines apart, because any of the trades could be another line's.
    /// </summary>
    public static IQueryable<CongressionalTrade> OfLine(
        IQueryable<CongressionalTrade> trades,
        EquityIssuer stock,
        EquityListing line
    )
    {
        var isMain = UsEquityDirectory.MainLine(stock)?.Id == line.Id;
        var ticker = line.Ticker;
        var filed = trades.Where(t =>
            t.EquityIssuerId == stock.Id
            && (t.FiledTicker == ticker || (isMain && t.FiledTicker == ""))
        );
        var others = stock
            .Securities.SelectMany(security => security.Listings)
            .Where(other =>
                other.Id != line.Id
                && other.MarketCountryCode == "US"
                && string.Equals(other.Ticker, ticker, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (others.Count == 0)
            return filed;
        var end = line.Active ? null : line.DelistedOn;
        if (
            !line.Active && end == null
            || others.Any(other =>
                other.Active ? line.Active : other.DelistedOn == null || other.DelistedOn == end
            )
        )
            return filed.Where(t => false);

        var previousEnd = others
            .Where(other => !other.Active && (end == null || other.DelistedOn < end))
            .Max(other => other.DelistedOn);
        return filed.Where(t =>
            (end == null || t.TransactionDate <= end)
            && (previousEnd == null || t.TransactionDate > previousEnd)
        );
    }

    public IQueryable<CongressionalTrade> GetByMember(CongressMember member)
    {
        return GetAll().Where(t => t.CongressMemberId == member.Id);
    }
}
