using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.Web.Services;

// The quarter-over-quarter read behind the market-wide 13F boards and their CSV: each
// exchange-traded product on its own, a company's lines together, current listings only. Share
// counts are restated one listed series at a time, so a split between the two quarters is not a
// trade.
[Service]
public class MarketActivityLoader
{
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly RankedSecurityDirectory _rankedSecurities;
    private readonly MarketActivityShareRestater _shareRestater;

    public MarketActivityLoader(
        InstitutionalHoldingRepository holdingRepository,
        RankedSecurityDirectory rankedSecurities,
        MarketActivityShareRestater shareRestater
    )
    {
        _holdingRepository = holdingRepository;
        _rankedSecurities = rankedSecurities;
        _shareRestater = shareRestater;
    }

    /// <param name="previousDate">Null for the first quarter on record.</param>
    public async Task<MarketRanking> Load(
        DateOnly selectedDate,
        DateOnly? previousDate,
        bool combined
    )
    {
        var ranking = await _rankedSecurities.Current(
            await _holdingRepository.GetMarketRanking(selectedDate, previousDate, combined)
        );
        await _shareRestater.RestateMarketActivity(
            ranking.Activity,
            selectedDate,
            previousDate ?? selectedDate
        );
        return ranking;
    }

    public Task<IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel>> Label(
        IEnumerable<RankedSecurity> securities
    ) => _rankedSecurities.Label(securities);
}
