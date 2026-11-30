using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;

namespace Equibles.IntegrationTests.EquiblesApi;

// Serves per-ticker series the way the REST routes do: bars newest first inside the asked window, one page at a time,
// each call spending one request of a daily counter that answers 429 once it is used up.
internal sealed class FakeEquiblesApi : IEquiblesApiClient
{
    public Dictionary<string, List<EquiblesDailyBar>> Bars { get; } = [];
    public Dictionary<string, List<EquiblesDividend>> Dividends { get; } = [];
    public Dictionary<string, List<EquiblesSplit>> Splits { get; } = [];
    public HashSet<string> Failing { get; } = [];
    public List<string> Requested { get; } = [];
    public int Remaining { get; set; } = 1_000;
    public int Calls { get; private set; }

    public Dictionary<string, EquiblesStockProfile> Profiles { get; } = [];

    // A ticker without one answers 404, as the account does for a stock it holds no figure for.
    public Dictionary<string, EquiblesValuation> Valuations { get; } = [];

    // The price adjustments the account lists per day; the market file is built from Bars.
    public Dictionary<DateOnly, List<EquiblesPriceAdjustment>> Adjustments { get; } = [];

    // Refuses the market file and the price adjustments, as the account does below the Pro plan.
    public bool MarketRefused { get; set; }

    // Listings outside the US by MIC:TICKER symbol: the market whose file lists them, and the currency their row states.
    public Dictionary<string, (string Market, string Currency)> Venues { get; } = [];

    // Markets the account answers 400 for.
    public HashSet<string> UnservedMarkets { get; } = [];

    // What became of a ticker that no longer trades, sent with its price history.
    public Dictionary<string, EquiblesListingNotice> Notices { get; } = [];

    // Runs after each price history answer, to change the account between two pages of one read.
    public Action<string> AfterPriceHistory { get; set; }

    private string MarketOf(string symbol) =>
        symbol.Contains(':') ? Venues.GetValueOrDefault(symbol).Market : "US";

    private static string MarketRequest(string kind, string market, DateOnly date) =>
        market == "US" ? $"{kind}:{date:yyyy-MM-dd}" : $"{kind}:{market}:{date:yyyy-MM-dd}";

    // What one market file costs; a US session costs about 14.
    public int MarketFileCost { get; set; } = 1;

    public EquiblesApiQuota LastQuota { get; private set; }

    public int RequestsSpent { get; private set; }

    public Task<EquiblesStockProfile> GetStockProfile(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        Spend($"profile:{ticker}");
        return Task.FromResult(
            Profiles.GetValueOrDefault(ticker) ?? new EquiblesStockProfile { Ticker = ticker }
        );
    }

    public Task<EquiblesValuation> GetValuation(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        Spend($"valuation:{ticker}");
        return Valuations.TryGetValue(ticker, out var valuation)
            ? Task.FromResult(valuation)
            : throw new EquiblesApiException(404, "No valuation figures.");
    }

    public Task<EquiblesBulkDay> GetBulkPrices(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    )
    {
        Spend(MarketRequest("bulk", market, date));
        if (MarketRefused)
            throw new EquiblesApiException(403, "Bulk data needs the Pro plan.");
        if (UnservedMarkets.Contains(market))
            throw new EquiblesApiException(
                400,
                "market is one ISO country code, such as US, DE or IN."
            );
        RequestsSpent += MarketFileCost - 1;
        var rows = Bars.Where(series =>
                MarketOf(series.Key) == market && series.Value.Any(bar => bar.Date == date)
            )
            .OrderBy(series => series.Key, StringComparer.Ordinal)
            .Select(series =>
            {
                var bar = series.Value.First(candidate => candidate.Date == date);
                return new EquiblesBulkBar
                {
                    Ticker = series.Key,
                    Currency = market == "US" ? "USD" : Venues[series.Key].Currency,
                    Date = date,
                    Open = bar.Open,
                    High = bar.High,
                    Low = bar.Low,
                    Close = bar.Close,
                    AdjustedClose = bar.AdjustedClose,
                    Volume = bar.Volume,
                };
            })
            .ToList();
        return Task.FromResult(
            new EquiblesBulkDay
            {
                Date = date,
                Count = rows.Count,
                Data = rows,
            }
        );
    }

    public Task<EquiblesPriceAdjustments> GetPriceAdjustments(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    )
    {
        Spend(MarketRequest("adjustments", market, date));
        if (MarketRefused)
            throw new EquiblesApiException(403, "Bulk data needs the Pro plan.");
        if (UnservedMarkets.Contains(market))
            throw new EquiblesApiException(
                400,
                "market is one ISO country code, such as US, DE or IN."
            );
        var rows = Adjustments
            .GetValueOrDefault(date, [])
            .Where(row => row.Ticker == null || MarketOf(row.Ticker) == market)
            .ToList();
        return Task.FromResult(
            new EquiblesPriceAdjustments
            {
                Date = date,
                Count = rows.Count,
                Data = rows,
            }
        );
    }

    public Task<IReadOnlyList<EquiblesDailyBar>> GetDailyBars(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        Spend(ticker);
        IReadOnlyList<EquiblesDailyBar> page = Bars.GetValueOrDefault(ticker, [])
            .Where(bar => bar.Date >= startDate && bar.Date <= endDate)
            .OrderByDescending(bar => bar.Date)
            .Take(EquiblesApiClient.PageSize)
            .ToList();
        return Task.FromResult(page);
    }

    public async Task<EquiblesPriceHistory> GetPriceHistory(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        var history = new EquiblesPriceHistory
        {
            Data =
            [
                .. await GetDailyBars(credential, ticker, startDate, endDate, cancellationToken),
            ],
            ListingNotice = Notices.GetValueOrDefault(ticker),
        };
        AfterPriceHistory?.Invoke(ticker);
        return history;
    }

    public async Task<IReadOnlyList<EquiblesDividend>> GetRetiredDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        var dividends = await GetDividends(credential, ticker, cancellationToken);
        return Notices.ContainsKey(ticker) ? dividends : null;
    }

    public async Task<IReadOnlyList<EquiblesSplit>> GetRetiredSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        var splits = await GetSplits(credential, ticker, cancellationToken);
        return Notices.ContainsKey(ticker) ? splits : null;
    }

    public Task<IReadOnlyList<EquiblesDividend>> GetDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        Spend(ticker);
        return Task.FromResult<IReadOnlyList<EquiblesDividend>>(
            Dividends.GetValueOrDefault(ticker, [])
        );
    }

    public Task<IReadOnlyList<EquiblesSplit>> GetSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    )
    {
        Spend(ticker);
        return Task.FromResult<IReadOnlyList<EquiblesSplit>>(Splits.GetValueOrDefault(ticker, []));
    }

    private void Spend(string ticker)
    {
        Calls++;
        RequestsSpent++;
        Requested.Add(ticker);
        if (Remaining <= 0)
            throw new EquiblesApiException(
                429,
                "Daily limit reached.",
                DateTime.UtcNow.Date.AddDays(1)
            );
        if (Failing.Contains(ticker))
            throw new HttpRequestException("Equibles answered 503.");
        Remaining--;
        LastQuota = new EquiblesApiQuota(1_000, Remaining, DateTime.UtcNow.Date.AddDays(1));
    }

    // Weekday bars from startDate through endDate, rising a cent a session.
    public static List<EquiblesDailyBar> Weekdays(DateOnly startDate, DateOnly endDate)
    {
        var bars = new List<EquiblesDailyBar>();
        var close = 100m;
        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            close += 0.01m;
            bars.Add(Bar(date, close));
        }
        return bars;
    }

    public static EquiblesDailyBar Bar(DateOnly date, decimal close) =>
        new()
        {
            Date = date,
            Open = close,
            High = close + 1,
            Low = close - 1,
            Close = close,
            AdjustedClose = close,
            Volume = 1_000_000,
        };
}
