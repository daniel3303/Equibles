using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// What a listing's own traded closes say of a payment. An amount not below the last close before its ex-date cannot be
/// an ordinary cash payment of that share: it is on another split basis, in another currency or unit, or of another
/// company. A quote nobody traded on proves nothing, since a rarely traded share can pay more than its stale quote.
/// </summary>
internal sealed class CashDividendPriceWitness
{
    // A closing line pays out about what the share is worth, which can lie somewhat above a discounted last close; the
    // line then stops trading or loses most of its price.
    private const decimal ClosingPaymentCeiling = 1.5m;
    private const decimal ClosingPaymentRemainder = 0.5m;

    private readonly string _currency;
    private readonly IReadOnlyList<(DateOnly Date, decimal Close)> _closes;

    private CashDividendPriceWitness(
        string currency,
        IReadOnlyList<(DateOnly Date, decimal Close)> closes
    ) => (_currency, _closes) = (currency, closes);

    public static async Task<CashDividendPriceWitness> Read(
        CashDividendRepository repository,
        EquityListing listing,
        IReadOnlyCollection<DateOnly> exDates,
        CancellationToken cancellationToken
    )
    {
        if (exDates.Count == 0)
            return new CashDividendPriceWitness(listing.TradingCurrency, []);
        const int window = CashDividendRepository.PriceWitnessWindowDays;
        var rows = await repository
            .GetTradedPrices(
                listing.Id,
                exDates.Min().AddDays(-window),
                exDates.Max().AddDays(window)
            )
            .OrderBy(price => price.Date)
            .Select(price => new { price.Date, price.Close })
            .ToListAsync(cancellationToken);
        // Dividends are stored in major units and closes in the unit the line is quoted in.
        var unit = listing.QuoteUnitMultiplier ?? 1m;
        return new CashDividendPriceWitness(
            listing.TradingCurrency,
            rows.Select(row => (row.Date, row.Close * unit)).ToList()
        );
    }

    /// <summary>Only a price feed or an external reference is judged: an operator's row stands, and an Equibles
    /// account judged its own.</summary>
    public static bool IsJudged(CashDividendSource source) =>
        source is CashDividendSource.ChartFeed or CashDividendSource.External;

    /// <summary>The close that rules the payment out; null where the prices allow it, do not reach it, or are in another
    /// currency than the payment, which makes the two numbers incomparable.</summary>
    public (DateOnly Date, decimal Close)? Contradiction(
        DateOnly exDate,
        decimal amount,
        string currency
    )
    {
        if (currency != _currency)
            return null;
        const int window = CashDividendRepository.PriceWitnessWindowDays;
        var next = FirstFrom(exDate);
        if (next == 0 || _closes[next - 1].Date < exDate.AddDays(-window))
            return null;
        var before = _closes[next - 1];
        if (amount < before.Close)
            return null;
        var tradedAfter = next < _closes.Count && _closes[next].Date <= exDate.AddDays(window);
        var closesTheLine =
            amount <= before.Close * ClosingPaymentCeiling
            && (!tradedAfter || _closes[next].Close <= before.Close * ClosingPaymentRemainder);
        return closesTheLine ? null : before;
    }

    private int FirstFrom(DateOnly date)
    {
        var (low, high) = (0, _closes.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_closes[middle].Date < date)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
