using Equibles.Integrations.EquiblesApi.Models;

namespace Equibles.Integrations.EquiblesApi.Contracts;

public interface IEquiblesApiClient
{
    // The daily counter as the last answered call reported it; null before the first call.
    EquiblesApiQuota LastQuota { get; }

    // Requests this client has spent, a market call counting each 1,000 rows it answered.
    int RequestsSpent { get; }

    // One page of a ticker's daily bars inside [startDate, endDate], newest first, at most PageSize long. Page further
    // back by asking again with endDate set before the oldest bar returned.
    Task<IReadOnlyList<EquiblesDailyBar>> GetDailyBars(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    );

    // One page of a ticker's daily bars with the account's notice of what became of it, for a listing that no longer
    // trades: the notice tells the retired listing's own history from that of a company trading the ticker today.
    Task<EquiblesPriceHistory> GetPriceHistory(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<EquiblesDividend>> GetDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<EquiblesSplit>> GetSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    // A retired ticker's dividends and splits, or null when a page of the answer carries no listing notice, so is not
    // the retired listing's own.
    Task<IReadOnlyList<EquiblesDividend>> GetRetiredDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<EquiblesSplit>> GetRetiredSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    Task<EquiblesStockProfile> GetStockProfile(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    Task<EquiblesValuation> GetValuation(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    );

    // Every listing's bar of one session in one market (an ISO country code); needs the Pro plan and costs one request
    // for each 1,000 rows. A listing outside the US is named MIC:TICKER, in major units with its currency.
    Task<EquiblesBulkDay> GetBulkPrices(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    );

    // The stocks of one market whose daily prices the account adjusted for a split or dividend on one past UTC day;
    // needs the Pro plan, and answers a day from 01:00 UTC the next day.
    Task<EquiblesPriceAdjustments> GetPriceAdjustments(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    );
}
