using Equibles.Integrations.Finra.Models;

namespace Equibles.Integrations.Finra.Contracts;

public interface IFinraClient
{
    bool IsConfigured { get; }
    Task<List<ShortVolumeRecord>> GetDailyShortVolume(
        DateOnly date,
        CancellationToken cancellationToken = default
    );
    Task<FinraDailyListPage> GetOtcDailyListPage(
        int offset,
        int limit,
        CancellationToken cancellationToken = default
    );
    Task<List<ShortInterestRecord>> GetShortInterest(DateOnly settlementDate);
    Task<List<ShortInterestRecord>> GetShortInterest(
        DateOnly settlementDate,
        IReadOnlyList<string> symbols
    );
    Task<List<DateOnly>> GetShortInterestSettlementDates();
    Task<List<DateOnly>> GetShortInterestSettlementDatesAfter(DateOnly afterDate);
    Task<List<DateOnly>> GetShortInterestSettlementDatesBetween(
        DateOnly startDate,
        DateOnly endDate
    );
    Task<List<OffExchangeWeeklyRecord>> GetWeeklyOffExchangeVolume(DateOnly weekStartDate);
}
