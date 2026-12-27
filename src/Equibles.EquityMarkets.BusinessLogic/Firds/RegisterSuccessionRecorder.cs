using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.BusinessLogic.Firds;

/// <summary>
/// Reads, from the lines a market's directory withdrew and the market's register, which of them trade on under a new ISIN
/// and another symbol, and records each so the old symbol keeps answering. The register never says how many new shares one
/// old share became, so no split may be stored for the change and the stored closes have to run on
/// (<see cref="SuccessionPriceEvidence"/>). It changes no line, and a line an exchange notice speaks of is the notice's to
/// say (<see cref="EquityListingSuccessionManager"/>).
/// </summary>
[Service]
public class RegisterSuccessionRecorder(
    EquityListingRepository listings,
    FirdsInstrumentRecordRepository register,
    FirdsImportRunRepository imports,
    EquityDailyStockPriceRepository prices,
    StockSplitRepository splits,
    EquityListingSuccessionManager successions
)
{
    public virtual async Task<int> Record(
        EquityMarket market,
        DateTime now,
        CancellationToken cancellationToken = default
    )
    {
        // Without the whole register, a second line of the company could be missing from it rather than absent.
        if (
            market.FirdsAuthority == null
            || !await imports.HasFullImport(
                market.FirdsAuthority,
                cancellationToken: cancellationToken
            )
        )
            return 0;
        var pairs = await Pairs(market, cancellationToken);
        var rows = pairs.Count == 0 ? [] : await Rows(market, pairs, cancellationToken);
        var proven = pairs
            .Select(pair => new
            {
                pair.Replaced,
                pair.Successor,
                Proof = RegisterSuccessionEvidence.Prove(
                    market,
                    pair.Replaced.Isin,
                    pair.Successor.Isin,
                    rows,
                    now
                ),
            })
            .Where(pair => pair.Proof != null)
            .ToList();
        var successors = new List<EquityListingSuccessionInput>();
        var untold = new List<EquityListingSuccessionInput>();
        foreach (var pair in proven)
        {
            // One line continues one line: a second candidate on either side leaves both unproven.
            var rivals = proven.Count(other =>
                other.Replaced.Mic == pair.Replaced.Mic
                && (
                    other.Replaced.Isin == pair.Replaced.Isin
                    || other.Successor.Isin == pair.Successor.Isin
                )
            );
            if (rivals > 1 || pair.Replaced.Ticker == pair.Successor.Ticker)
                continue;
            var (effectiveOn, venue) = pair.Proof.Value;
            var runsOn = await RunsOn(
                pair.Replaced,
                pair.Successor,
                effectiveOn,
                DateOnly.FromDateTime(now),
                cancellationToken
            );
            if (runsOn == false)
                continue;
            (runsOn == true ? successors : untold).Add(
                new EquityListingSuccessionInput
                {
                    MarketIdentifierCode = pair.Replaced.Mic,
                    ReplacedIsin = pair.Replaced.Isin,
                    SuccessorIsin = pair.Successor.Isin,
                    StatedTicker = pair.Replaced.Ticker,
                    Evidence = EquityListingSuccessionEvidence.InstrumentRegister,
                    EvidenceSource =
                        $"firds:{market.FirdsAuthority}:{venue}:{pair.Replaced.Isin}:{pair.Successor.Isin}",
                    EffectiveOn = effectiveOn,
                }
            );
        }
        // The register is corrected, and lines, splits and prices change, after a claim is written, so every pass proves
        // each one again.
        await successions.RetractRegister(
            market.MarketIdentifierCodes,
            [.. successors, .. untold],
            cancellationToken
        );
        var recorded = 0;
        foreach (var successor in successors)
        {
            if (await successions.Record(successor, cancellationToken))
                recorded++;
        }
        return recorded;
    }

    // Whether the closes run on from one line to the other with no split stored for the company in between. Null once the
    // company split after that: its closes since are restated and the ended line's may not be, so they no longer tell, and
    // a claim they proved before stands.
    private async Task<bool?> RunsOn(
        Line replaced,
        Line successor,
        DateOnly effectiveOn,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        var from = effectiveOn.AddDays(-SuccessionPriceEvidence.Reach);
        var to = effectiveOn.AddDays(SuccessionPriceEvidence.Reach);
        var lines = new[] { replaced.Id, successor.Id };
        var bars = await prices
            .GetAllSeries()
            .AsNoTracking()
            .Where(bar => lines.Contains(bar.EquityListingId) && bar.Date >= from && bar.Date <= to)
            .ToListAsync(cancellationToken);
        var closes = SuccessionPriceEvidence.Read(Of(replaced), Of(successor), effectiveOn);
        if (closes == null)
            return false;
        var stored = await splits
            .GetByStock(replaced.IssuerId)
            .Where(split => split.EffectiveDate >= closes.From && split.EffectiveDate <= today)
            .Select(split => split.EffectiveDate)
            .ToListAsync(cancellationToken);
        if (stored.Any(day => day <= closes.To))
            return false;
        return stored.Count > 0 ? null : closes.RunsOn();

        IEnumerable<EquityDailyStockPrice> Of(Line line) =>
            bars.Where(bar => bar.EquityListingId == line.Id);
    }

    // Every withdrawn share line beside the only other share its company lists on the market now, in the same unit. A
    // company with two listed shares there is left out, whatever the register calls them, and so is a second line on
    // either side: the company never asked for it, and its home line is the one that says what became of the share.
    private async Task<List<(Line Replaced, Line Successor)>> Pairs(
        EquityMarket market,
        CancellationToken cancellationToken
    )
    {
        var codes = market.MarketIdentifierCodes.ToArray();
        var shares = listings
            .GetAll()
            .Where(line =>
                codes.Contains(line.MarketIdentifierCode)
                && line.Security.Isin != null
                && line.Security.SecurityType != EquitySecurityKind.ExchangeTradedFund
                && line.Security.SecurityType != EquitySecurityKind.ExchangeTradedNote
            );
        var lines = await shares
            .Where(line =>
                shares.Any(other =>
                    !other.Active && other.Security.EquityIssuerId == line.Security.EquityIssuerId
                )
                && shares.Any(other =>
                    other.Active && other.Security.EquityIssuerId == line.Security.EquityIssuerId
                )
            )
            .Select(line => new Line(
                line.Id,
                line.Security.EquityIssuerId,
                line.Security.Isin,
                line.MarketIdentifierCode,
                line.Ticker,
                line.TradingCurrency,
                line.QuoteUnitMultiplier,
                line.Active,
                line.IdentityState == EquityIdentityState.Verified,
                line.IsSecondLine
            ))
            .ToListAsync(cancellationToken);
        return
        [
            .. from company in lines.GroupBy(line => line.IssuerId)
            where
                company.Where(line => line.Active).Select(line => line.Isin).Distinct().Count() == 1
            from successor in company
            where successor.Active && successor.Verified && !successor.SecondLine
            from replaced in company
            where
                !replaced.Active
                && replaced.Verified
                && !replaced.SecondLine
                && replaced.Isin != successor.Isin
                && replaced.Mic == successor.Mic
                && replaced.Currency == successor.Currency
                && replaced.Unit == successor.Unit
            select (replaced, successor),
        ];
    }

    private async Task<List<FirdsInstrumentRecord>> Rows(
        EquityMarket market,
        IReadOnlyCollection<(Line Replaced, Line Successor)> pairs,
        CancellationToken cancellationToken
    )
    {
        var isins = pairs
            .SelectMany(pair => new[] { pair.Replaced.Isin, pair.Successor.Isin })
            .Distinct()
            .ToArray();
        var named = await register
            .GetAll()
            .AsNoTracking()
            .Where(row => isins.Contains(row.Isin))
            .ToListAsync(cancellationToken);
        var issuers = named.Select(row => row.Lei).Where(lei => lei != null).Distinct().ToArray();
        var venues = market.FirdsVenueCodes.ToArray();
        var beside = await register
            .GetAll()
            .AsNoTracking()
            .Where(row =>
                issuers.Contains(row.Lei)
                && row.Authority == market.FirdsAuthority
                && venues.Contains(row.Mic)
                && !isins.Contains(row.Isin)
            )
            .ToListAsync(cancellationToken);
        return [.. named, .. beside];
    }

    private sealed record Line(
        Guid Id,
        Guid IssuerId,
        string Isin,
        string Mic,
        string Ticker,
        string Currency,
        decimal? Unit,
        bool Active,
        bool Verified,
        bool SecondLine
    );
}
