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

    public EquiblesApiQuota LastQuota { get; private set; }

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
