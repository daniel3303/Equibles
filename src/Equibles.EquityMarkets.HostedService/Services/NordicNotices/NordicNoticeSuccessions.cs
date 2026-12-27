using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.BusinessLogic.Directory;
using Equibles.Integrations.NasdaqNordic;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// Records, from the notices that change a share's ISIN, which line answers for the one it replaced. The write that swaps
// the lines records its own; this covers the swaps something else already stored, such as the exchange's list, so it runs
// whether or not that list answers.
public class NordicNoticeSuccessions(
    IServiceScopeFactory scopeFactory,
    NordicNoticeArchive archive,
    TimeProvider clock
)
{
    // As far back as the notices followed for the lines themselves are read.
    private static readonly TimeSpan NoticeLead = TimeSpan.FromDays(365);

    public async Task<int> Record(NasdaqNordicMarket nasdaq, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var notices = await archive.Read(now - NoticeLead, cancellationToken);
        var changes = NordicNoticeTimeline
            .Standing(NordicNoticeApplier.Market(nasdaq), nasdaq, notices, DateTime.MinValue)
            .Where(claim =>
                claim.Step == NordicNoticeStep.IsinChange
                && claim.Held == null
                && claim.EffectiveAt <= now
            );
        var recorded = 0;
        foreach (var claim in changes)
        {
            if (await Record(nasdaq, claim, cancellationToken))
                recorded++;
        }
        return recorded;
    }

    // Nothing is stored until the new line stands and the old one has ended.
    public async Task<bool> Record(
        NasdaqNordicMarket nasdaq,
        NordicNoticeClaim claim,
        CancellationToken cancellationToken
    )
    {
        var stated = claim.Event;
        if (stated.FirstTradingDay is not { } firstDay)
            return false;
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<EquityListingSuccessionManager>()
            .Record(
                new EquityListingSuccessionInput
                {
                    MarketIdentifierCode = nasdaq.MarketIdentifierCode(claim.Board),
                    ReplacedIsin = stated.FormerIsin,
                    SuccessorIsin = stated.Isin,
                    StatedTicker =
                        stated.FormerSymbol == null
                            ? null
                            : EquityMarketDirectorySymbol.Normalize(stated.FormerSymbol),
                    Evidence = EquityListingSuccessionEvidence.ExchangeNotice,
                    EvidenceSource = claim.Notice.Address.ToString(),
                    EffectiveOn = firstDay,
                },
                cancellationToken
            );
    }
}
