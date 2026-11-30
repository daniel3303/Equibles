using Equibles.Integrations.EquiblesApi.Models;

namespace Equibles.Integrations.EquiblesApi.Contracts;

public interface IEquiblesApiClient
{
    // The daily counter as the last answered call reported it; null before the first call.
    EquiblesApiQuota LastQuota { get; }

    // One page of a ticker's daily bars inside [startDate, endDate], newest first, at most PageSize long. Page further
    // back by asking again with endDate set before the oldest bar returned.
    Task<IReadOnlyList<EquiblesDailyBar>> GetDailyBars(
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
}
